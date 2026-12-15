using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DesktopLayoutKeeper;

internal static class Program
{
    private const string MutexName = @"Local\DesktopLayoutKeeper.SingleInstance";

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    [STAThread]
    private static void Main(string[] args)
    {
        // 必须在创建任何窗口之前设置，否则坐标会被系统按 DPI 虚拟化，
        // 读到的图标位置将不是物理像素，恢复时会整体偏移。
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        // 在 controller.Start() 之前装好 WinForms 同步上下文：
        // SystemEvents 在后台线程回调，必须 Post 回 UI 线程执行（STA + WinForms Timer 才能工作）。
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());

        string? cli = args.FirstOrDefault(a =>
            a.Equals("--save", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--restore", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--status", StringComparison.OrdinalIgnoreCase));

        if (cli != null)
        {
            Environment.ExitCode = RunCli(cli);
            return;
        }

        bool startHidden = args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));

        using var mutex = new Mutex(true, MutexName, out bool isFirst);
        if (!isFirst)
        {
            MessageBox.Show("桌面图标布局守护已在运行，请查看系统托盘。", "已在运行",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var store = new LayoutStore();
        Logger.Initialize(store.RootDirectory);

        // 诊断：记录所有异常与退出路径，便于定位“闪退”
        Application.ThreadException += (_, e) => Logger.Error("UI线程未捕获异常：" + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Logger.Error($"AppDomain未处理异常（IsTerminating={e.IsTerminating}）：{e.ExceptionObject}");
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            Logger.Info($"ProcessExit 事件触发（进程即将结束，ExitCode={Environment.ExitCode}）");
        var settings = AppSettings.Load(store.RootDirectory);

        var controller = new LayoutController
        {
            AutoRestoreEnabled = settings.AutoRestore,
            AutoSaveEnabled = settings.AutoSave,
            AutoSaveMinutes = settings.AutoSaveMinutes,
        };

        try
        {
            // 程序被移动过（例如换目录、改名）时，自启项会指向旧路径，这里自动修正
            if (StartupRegistration.RepairIfStale(out string stalePath))
                Logger.Info($"开机自启路径已失效（原为 {stalePath}），已更新为当前程序位置");

            controller.Start();
            Logger.Info("程序启动，自动恢复" + (settings.AutoRestore ? "已开启" : "已关闭")
                        + "，自动保存" + (settings.AutoSave ? "已开启" : "已关闭"));
            Application.Run(new MainForm(controller, settings, startHidden));
            Logger.Info("Application.Run 返回（消息循环正常结束）");
        }
        catch (Exception ex)
        {
            Logger.Error("未处理异常：" + ex);
            MessageBox.Show("程序发生异常：" + ex.Message + Environment.NewLine +
                            "详细日志：" + Logger.LogDirectory, "错误",
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            controller.Dispose();
        }
    }

    /// <summary>
    /// 命令行模式（便于脚本化与自动化验证）：
    ///   --save     保存当前布局
    ///   --restore  立即恢复一次
    ///   --status   输出当前几何与布局信息
    /// </summary>
    private static int RunCli(string command)
    {
        AttachConsole(-1);
        var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        Console.SetOut(stdout);

        var store = new LayoutStore();
        Logger.Initialize(store.RootDirectory);
        var controller = new LayoutController { AutoRestoreEnabled = false };
        try
        {
            switch (command.ToLowerInvariant())
            {
                case "--save":
                {
                    bool ok = controller.SaveLayout(out string message);
                    Console.WriteLine((ok ? "OK   " : "FAIL ") + message);
                    Console.WriteLine("布局文件：" + store.LayoutPath);
                    return ok ? 0 : 1;
                }

                case "--restore":
                {
                    var r = controller.RestoreCore("命令行");
                    Console.WriteLine((r.Success ? "OK   " : "FAIL ") + r.Message);
                    foreach (var d in r.Details) Console.WriteLine("  - " + d);
                    return r.Success ? 0 : 1;
                }

                default:
                {
                    controller.RefreshNow();
                    var g = controller.CurrentGeometry;
                    if (g == null) { Console.WriteLine("FAIL 无法连接桌面视图"); return 1; }
                    Console.WriteLine($"视图 {g.ViewWidth}×{g.ViewHeight}  DPI {g.Dpi}  缩放 {g.Dpi * 100 / 96}%");
                    Console.WriteLine($"网格 {g.Cols}×{g.Rows}  间距 {g.SpacingX}×{g.SpacingY}  原点 ({g.OriginX},{g.OriginY})" +
                                      (g.GridFromPositions ? "  [由位置实测]" : "  [来自 GetSpacing]"));
                    Console.WriteLine($"图标 {controller.CurrentIconCount} 个");
                    var layout = controller.Layout;
                    Console.WriteLine(layout == null
                        ? "尚未保存布局"
                        : $"已保存布局：{layout.Items.Count} 个图标，{layout.SavedAt:yyyy-MM-dd HH:mm:ss}");
                    return 0;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("异常：" + ex.Message);
            return 1;
        }
        finally
        {
            controller.Dispose();
        }
    }
}
