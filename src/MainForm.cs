using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DesktopLayoutKeeper;

/// <summary>
/// 主窗口。设计取向：这是一个「极低频交互」的后台工具，
/// 所以界面按「体检报告 + 两个动作」来组织，而不是监控面板。
/// 第一眼要回答的是「我现在安全吗」，其次是「两个动作」，日志默认收起。
/// </summary>
public sealed class MainForm : Form
{
    private readonly LayoutController _controller;
    private readonly AppSettings _settings;

    // 顶部状态条
    private readonly Panel _banner = new();
    private readonly Panel _accent = new();
    private readonly Label _lblStatus = new();
    private readonly Label _lblSub = new();

    // 主操作
    private readonly Button _btnSave = new();
    private readonly Button _btnRestoreManual = new();
    private readonly Button _btnRestoreAuto = new();

    // 两份备份各自的摘要（贴在对应恢复按钮正下方）
    private readonly Label _lblManualInfo = new();
    private readonly Label _lblAutoInfo = new();

    // 自动行为
    private readonly CheckBox _chkAuto = new();
    private readonly CheckBox _chkAutoSave = new();
    private readonly FlatNumberBox _numAutoSaveMinutes = new();
    private readonly CheckBox _chkStartup = new();

    // 底部
    private readonly Button _btnToggleLog = new();
    private readonly Button _btnOpenFolder = new();
    private readonly Label _lblPath = new();
    private readonly TextBox _txtLog = new();

    private static readonly Font FontPrimary = new("Microsoft YaHei UI", 10F, FontStyle.Bold);
    private static readonly Font FontNormal = new("Microsoft YaHei UI", 10F, FontStyle.Regular);

    // 操作反馈只显示 10 秒；没有它的话，被遮挡的界面不会自己重绘，反馈会一直挂着
    private readonly System.Windows.Forms.Timer _echoTimer = new() { Interval = 10500 };

    private readonly NotifyIcon _tray = new();
    private readonly ToolTip _tips = new();
    private readonly ToolStripMenuItem _menuAuto = new("显示变化时自动恢复");
    private readonly ToolStripMenuItem _menuAutoSave = new();
    private readonly ToolStripMenuItem _menuSave = new("保存当前布局");
    private readonly ToolStripMenuItem _menuRestoreManual = new("恢复上次手动备份");
    private readonly ToolStripMenuItem _menuRestoreAuto = new("恢复上次自动备份");
    private readonly ToolStripMenuItem _menuStartup = new("开机时自动启动");

    private const int CollapsedHeight = 362;
    private const int LogHeight = 300;
    private const int ExpandedHeight = CollapsedHeight + LogHeight + 10;

    private bool _exiting;
    private bool _logVisible;
    private bool _suppressCheckEvents;
    private bool _suppressIntervalEvents;
    private string _lastAction = "";
    private DateTime _lastActionAt = DateTime.MinValue;

    private static readonly Color Ink = Color.FromArgb(32, 32, 36);
    private static readonly Color Muted = Color.FromArgb(108, 108, 116);
    private static readonly Color Faint = Color.FromArgb(150, 150, 158);
    private static readonly Color Line = Color.FromArgb(228, 229, 234);

    private static readonly Color ReadyBg = Color.FromArgb(238, 247, 240);
    private static readonly Color ReadyInk = Color.FromArgb(24, 122, 60);
    private static readonly Color WarnBg = Color.FromArgb(255, 247, 231);
    private static readonly Color WarnInk = Color.FromArgb(154, 91, 0);
    private static readonly Color BadBg = Color.FromArgb(253, 240, 239);
    private static readonly Color BadInk = Color.FromArgb(179, 38, 30);
    private static readonly Color InfoBg = Color.FromArgb(240, 244, 250);
    private static readonly Color InfoInk = Color.FromArgb(47, 93, 158);

    public MainForm(LayoutController controller, AppSettings settings, bool startHidden)
    {
        _controller = controller;
        _settings = settings;

        BuildUi();
        WireEvents();

        var history = Logger.Snapshot();
        if (history.Length > 0) _txtLog.Text = string.Join(Environment.NewLine, history) + Environment.NewLine;
        _txtLog.SelectionStart = _txtLog.TextLength;
        _txtLog.ScrollToCaret();

        if (startHidden)
        {
            ShowInTaskbar = false;
            WindowState = FormWindowState.Minimized;
            Shown += (_, _) => Hide();
        }
        UpdateUi();
    }

    private void BuildUi()
    {
        Text = "桌面图标布局守护";
        Icon = AppIcon.ForWindow();
        ClientSize = new Size(620, CollapsedHeight);
        MinimumSize = new Size(600, 400);
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(250, 250, 252);
        Font = new Font("Microsoft YaHei UI", 9F);

        // ---------- 顶部状态条 ----------
        _banner.SetBounds(0, 0, 620, 88);
        _banner.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _banner.BackColor = InfoBg;

        _accent.SetBounds(0, 0, 4, 88);
        _accent.BackColor = InfoInk;

        _lblStatus.SetBounds(20, 14, 580, 30);
        _lblStatus.Font = new Font("Microsoft YaHei UI", 15F, FontStyle.Bold);
        _lblStatus.ForeColor = InfoInk;
        _lblStatus.AutoSize = false;

        _lblSub.SetBounds(20, 50, 580, 24);
        _lblSub.Font = new Font("Microsoft YaHei UI", 9F);
        _lblSub.ForeColor = Muted;
        _lblSub.AutoSize = false;
        _lblSub.AutoEllipsis = true;

        _banner.Controls.Add(_accent);
        _banner.Controls.Add(_lblStatus);
        _banner.Controls.Add(_lblSub);

        // ---------- 主操作：保存 + 两个恢复（两个数据源：手动备份 / 自动备份） ----------
        StyleButton(_btnSave, "保存当前布局", 18, 102, 184, 42, primary: true);
        StyleButton(_btnRestoreManual, "恢复上次手动备份", 210, 102, 192, 42, primary: false);
        StyleButton(_btnRestoreAuto, "恢复上次自动备份", 410, 102, 192, 42, primary: false);
        _btnRestoreManual.Font = new Font("Microsoft YaHei UI", 9.5F);
        _btnRestoreAuto.Font = new Font("Microsoft YaHei UI", 9.5F);

        // ---------- 摘要：两个恢复按钮正下方各显示它对应那份备份的概况 ----------
        StyleInfo(_lblManualInfo, 210, 150, 192);
        StyleInfo(_lblAutoInfo, 410, 150, 192);

        // ---------- 自动行为 ----------
        var lblSection = new Label
        {
            Text = "自动行为",
            Bounds = new Rectangle(18, 206, 150, 18),
            Font = new Font("Microsoft YaHei UI", 8.5F, FontStyle.Bold),
            ForeColor = Faint,
            AutoSize = false,
        };

        StyleCheck(_chkAuto, "显示变化时自动恢复", 18, 228);

        StyleCheck(_chkAutoSave, "定时自动备份", 18, 254);
        _chkAutoSave.SetBounds(18, 254, 124, 22);          // 文本 6 个字 + 勾选框，96 宽会被截成“定时自动备”
        // 与复选框同一行垂直居中：checkbox(254..276, 中心 265)，数字框 253..277 中心 265
        _numAutoSaveMinutes.SetBounds(144, 253, 64, 24);
        _numAutoSaveMinutes.Minimum = LayoutController.MinAutoSaveMinutes;
        _numAutoSaveMinutes.Maximum = LayoutController.MaxAutoSaveMinutes;
        _numAutoSaveMinutes.Increment = 5;
        var lblMinutes = new Label
        {
            Text = "分钟",
            Bounds = new Rectangle(214, 257, 40, 18),
            Font = new Font("Microsoft YaHei UI", 8.5F),
            ForeColor = Muted,
            AutoSize = false,
        };

        StyleCheck(_chkStartup, "开机时自动启动", 18, 280);

        // ---------- 底部分隔与操作 ----------
        var line1 = MakeSeparator(18, 196, 584);
        var line2 = MakeSeparator(18, 306, 584);

        StyleLink(_btnToggleLog, "查看日志", 18, 318, 110);
        StyleLink(_btnOpenFolder, "打开数据目录", 136, 318, 120);

        _lblPath.SetBounds(268, 324, 334, 18);
        _lblPath.Font = new Font("Microsoft YaHei UI", 8F);
        _lblPath.ForeColor = Faint;
        _lblPath.AutoEllipsis = true;

        // ---------- 日志（默认收起） ----------
        _txtLog.SetBounds(18, 358, 584, LogHeight);
        _txtLog.Multiline = true;
        _txtLog.ReadOnly = true;
        _txtLog.ScrollBars = ScrollBars.Vertical;
        _txtLog.WordWrap = false;
        _txtLog.BorderStyle = BorderStyle.FixedSingle;
        _txtLog.BackColor = Color.White;
        _txtLog.Font = new Font("Consolas", 8.5F);
        _txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
        _txtLog.Visible = false;

        Controls.AddRange(new Control[]
        {
            _banner, _btnSave, _btnRestoreManual, _btnRestoreAuto,
            _lblManualInfo, _lblAutoInfo,
            lblSection, _chkAuto, _chkAutoSave, _numAutoSaveMinutes, lblMinutes,
            _chkStartup,
            line1, line2, _btnToggleLog, _btnOpenFolder, _lblPath, _txtLog,
        });

        // 点击标签、空白等不可聚焦的位置时主动收走焦点：
        // 否则焦点会一直留在数字框内部的编辑框里，插入光标持续闪烁。
        Click += (_, _) => ActiveControl = null;
        foreach (Control c in Descendants(this))
        {
            if (c is Label or Panel)
                c.Click += (_, _) => ActiveControl = null;
        }

        BuildTray();
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control c in root.Controls)
        {
            yield return c;
            foreach (Control d in Descendants(c)) yield return d;
        }
    }

    private static void StyleInfo(Label l, int x, int y, int w)
    {
        l.SetBounds(x, y, w, 18);
        l.Font = new Font("Microsoft YaHei UI", 8F);
        l.ForeColor = Faint;
        l.AutoEllipsis = true;
        l.TextAlign = ContentAlignment.MiddleCenter;
        l.AutoSize = false;
    }

    private static void StyleButton(Button b, string text, int x, int y, int w, int h, bool primary)
    {
        b.SetBounds(x, y, w, h);
        b.Text = text;
        b.FlatStyle = FlatStyle.System;
        b.Font = new Font("Microsoft YaHei UI", 10F, primary ? FontStyle.Bold : FontStyle.Regular);
        b.UseVisualStyleBackColor = true;
    }

    private static void StyleCheck(CheckBox c, string text, int x, int y)
    {
        c.SetBounds(x, y, 176, 22);
        c.Text = text;
        c.AutoSize = false;
        c.FlatStyle = FlatStyle.System;
        c.ForeColor = Ink;
    }

    private static void StyleLink(Button b, string text, int x, int y, int w)
    {
        b.SetBounds(x, y, w, 28);
        b.Text = text;
        b.FlatStyle = FlatStyle.System;
        b.Font = new Font("Microsoft YaHei UI", 9F);
        b.UseVisualStyleBackColor = true;
    }

    private static Panel MakeSeparator(int x, int y, int w) => new()
    {
        Bounds = new Rectangle(x, y, w, 1),
        BackColor = Line,
        Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
    };

    private void BuildTray()
    {
        _tray.Icon = AppIcon.ForTray();
        _tray.Text = "桌面图标布局守护";
        _tray.Visible = true;

        var menu = new ContextMenuStrip
        {
            Renderer = new TrayMenuRenderer(),
            ShowCheckMargin = true,
            ShowImageMargin = false,   // 同时留图像列+勾选列会把文字挤到很右，对勾远远落在左边
            BackColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 9F),
            Padding = new Padding(4),
        };
        var menuShow = new ToolStripMenuItem("显示主窗口");
        menuShow.Click += (_, _) => ShowMainWindow();
        menu.Items.Add(menuShow);
        menu.Items.Add(new ToolStripSeparator());

        _menuSave.Click += (_, _) => SaveLayout();
        _menuRestoreManual.Click += async (_, _) => await RestoreBackupAsync(SaveKind.Manual);
        _menuRestoreAuto.Click += async (_, _) => await RestoreBackupAsync(SaveKind.Auto);
        _menuAuto.CheckOnClick = true;
        _menuAuto.Click += (_, _) => SetAutoRestore(_menuAuto.Checked);
        _menuAutoSave.CheckOnClick = true;
        _menuAutoSave.Click += (_, _) => SetAutoSave(_menuAutoSave.Checked);
        _menuStartup.CheckOnClick = true;
        _menuStartup.Click += (_, _) => SetStartup(_menuStartup.Checked);

        menu.Items.Add(_menuSave);
        menu.Items.Add(_menuRestoreManual);
        menu.Items.Add(_menuRestoreAuto);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_menuAuto);
        menu.Items.Add(_menuAutoSave);
        menu.Items.Add(_menuStartup);
        menu.Items.Add(new ToolStripSeparator());
        var menuExit = new ToolStripMenuItem("退出");
        menuExit.Click += (_, _) =>
        {
            Logger.Info("用户点击托盘菜单「退出」");
            _exiting = true;
            Close();
        };
        menu.Items.Add(menuExit);

        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowMainWindow();
    }

    private void WireEvents()
    {
        _btnSave.Click += (_, _) => SaveLayout();
        _btnRestoreManual.Click += async (_, _) => await RestoreBackupAsync(SaveKind.Manual);
        _btnRestoreAuto.Click += async (_, _) => await RestoreBackupAsync(SaveKind.Auto);
        _btnToggleLog.Click += (_, _) => ToggleLog();
        _btnOpenFolder.Click += (_, _) => OpenFolder();

        _chkAuto.CheckedChanged += (_, _) =>
        {
            if (_suppressCheckEvents) return;
            SetAutoRestore(_chkAuto.Checked);
        };
        _chkAutoSave.CheckedChanged += (_, _) =>
        {
            if (_suppressCheckEvents) return;
            SetAutoSave(_chkAutoSave.Checked);
        };
        _numAutoSaveMinutes.ValueChanged += (_, _) =>
        {
            if (_suppressIntervalEvents) return;
            SetAutoSaveMinutes(_numAutoSaveMinutes.Value);
        };
        _chkStartup.CheckedChanged += (_, _) =>
        {
            if (_suppressCheckEvents) return;
            SetStartup(_chkStartup.Checked);
        };

        _echoTimer.Tick += (_, _) => { _echoTimer.Stop(); UpdateUi(); };
        _controller.StatusChanged += OnStatusChanged;
        _controller.StateChanged += UpdateUi;
        Logger.MessageLogged += OnLogLine;
        FormClosing += OnFormClosing;
    }

    private void ToggleLog()
    {
        _logVisible = !_logVisible;
        _txtLog.Visible = _logVisible;
        _btnToggleLog.Text = _logVisible ? "隐藏日志" : "查看日志";
        ClientSize = new Size(ClientSize.Width, _logVisible ? ExpandedHeight : CollapsedHeight);
        if (_logVisible)
        {
            _txtLog.SelectionStart = _txtLog.TextLength;
            _txtLog.ScrollToCaret();
        }
    }

    private void SetAutoRestore(bool enabled)
    {
        _controller.AutoRestoreEnabled = enabled;
        _settings.AutoRestore = enabled;
        _settings.Save(_controller.Store.RootDirectory);
        Logger.Info(enabled ? "已开启自动恢复" : "已关闭自动恢复");
        UpdateUi();
    }

    private void SetAutoSave(bool enabled)
    {
        _controller.AutoSaveEnabled = enabled;
        _settings.AutoSave = enabled;
        _settings.Save(_controller.Store.RootDirectory);
        Logger.Info(enabled ? $"已开启自动备份（每 {_controller.AutoSaveMinutes} 分钟）" : "已关闭自动备份");
        UpdateUi();
    }

    private void SetAutoSaveMinutes(int minutes)
    {
        int clamped = Math.Clamp(minutes, LayoutController.MinAutoSaveMinutes, LayoutController.MaxAutoSaveMinutes);
        if (clamped == _controller.AutoSaveMinutes) return;
        _controller.AutoSaveMinutes = clamped;
        _settings.AutoSaveMinutes = clamped;
        _settings.Save(_controller.Store.RootDirectory);
        Logger.Info($"自动备份间隔已改为每 {clamped} 分钟");
        UpdateUi();
    }

    private void SetStartup(bool enabled)
    {
        bool ok = StartupRegistration.SetEnabled(enabled);
        if (!ok)
        {
            Logger.Warn("修改开机启动设置失败");
            UpdateUi(); // 两个入口（主窗口复选框、托盘菜单）的勾选状态一起回滚
            return;
        }
        _settings.StartWithWindows = enabled;
        _settings.Save(_controller.Store.RootDirectory);
        Logger.Info(enabled ? "已启用开机自动启动" : "已关闭开机自动启动");
        UpdateUi();
    }

    private void SyncAutoSaveIntervalUi()
    {
        _suppressIntervalEvents = true;
        _numAutoSaveMinutes.Value = _controller.AutoSaveMinutes;
        _suppressIntervalEvents = false;
        // 间隔可以随时改（关着自动备份时也能先设好），不必等勾上才让改
        _menuAutoSave.Text = $"每 {_controller.AutoSaveMinutes} 分钟自动备份";
    }

    private void OnStatusChanged(string status)
    {
        SafeInvoke(() =>
        {
            // 操作结果在状态条副行显示 10 秒，之后回到环境描述
            _lastAction = status;
            _lastActionAt = DateTime.UtcNow;
            _echoTimer.Stop();
            _echoTimer.Start();
            UpdateUi();
        });
    }

    private void OnLogLine(string line) => SafeInvoke(() =>
    {
        _txtLog.AppendText(line + Environment.NewLine);
        if (_txtLog.Lines.Length > 200)
        {
            var keep = _txtLog.Lines.Skip(_txtLog.Lines.Length - 150).ToArray();
            _txtLog.Lines = keep;
        }
    });

    private void SafeInvoke(Action action)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(action); } catch { } }
        else action();
    }

    // ------------------------------------------------------------------
    // 界面状态决策：这个函数就是「产品判断」，界面只是它的渲染
    // ------------------------------------------------------------------
    private void UpdateUi()
    {
        SafeInvoke(() =>
        {
            _suppressCheckEvents = true;
            _chkAuto.Checked = _controller.AutoRestoreEnabled;
            _chkAutoSave.Checked = _controller.AutoSaveEnabled;
            _chkStartup.Checked = StartupRegistration.IsEnabled();
            _suppressCheckEvents = false;

            SyncAutoSaveIntervalUi();

            _menuAuto.Checked = _controller.AutoRestoreEnabled;
            _menuAutoSave.Checked = _controller.AutoSaveEnabled;
            _menuStartup.Checked = _chkStartup.Checked;

            RefreshBackupButtons();

            var layout = _controller.Layout;
            var geom = _controller.CurrentGeometry;
            var flags = LayoutController.ReadViewFlags();

            RenderSnapshot(layout);
            EmphasizePrimaryAction(layout);
            DecideBanner(layout, geom, flags);

            _lblPath.Text = _controller.Store.LayoutPath;
            _tray.Text = $"桌面图标布局守护 — {_lblStatus.Text}";
        });
    }

    private void RenderSnapshot(LayoutDocument? layout)
    {
        // layout 参数保留用于签名兼容；两份备份摘要直接读各自文件
        _lblManualInfo.Text = BackupSummary(SaveKind.Manual, "尚无手动备份");
        _lblAutoInfo.Text = BackupSummary(SaveKind.Auto, "尚无自动备份");
    }

    private string BackupSummary(SaveKind kind, string noneText)
    {
        var doc = _controller.Store.LoadBackup(kind, out _);
        return doc == null ? noneText : Summary(doc);
    }

    private static string Summary(LayoutDocument doc)
    {
        int rows = doc.Items.Select(i => i.CellY).Distinct().Count();
        return $"{doc.Items.Count} 个图标 · {rows} 行 · {Relative(doc.SavedAt)}";
    }

    private static string Relative(DateTimeOffset t)
    {
        var span = DateTimeOffset.Now - t;
        if (span.TotalMinutes < 1) return "刚刚";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} 分钟前";
        if (span.TotalDays < 1) return $"{(int)span.TotalHours} 小时前";
        if (span.TotalDays < 30) return $"{(int)span.TotalDays} 天前";
        return t.ToString("yyyy-MM-dd");
    }

    /// <summary>
    /// 保存的布局在当前网格里是否放得下。
    /// 用真正的恢复规划器预演，而不是拿最大单元坐标做静态比较——
    /// 后者会把"贴右的图标靠边缘锚定平移即可还原"误判成放不下。
    /// 只有规划器确认有图标回不到原位/无法放到目标位置时才返回 false。
    /// </summary>
    private bool SavedLayoutFits() => !_controller.PreviewHasCapacityProblem();

    /// <summary>刚操作完的 10 秒内优先反馈结果，其余时间显示当前状态的说明。</summary>
    private string ActionEcho()
    {
        if (_lastAction.Length > 0 && (DateTime.UtcNow - _lastActionAt).TotalSeconds < 10)
            return _lastAction;
        return "";
    }

    /// <summary>两个备份恢复按钮：没有对应备份时禁用，并用提示显示该备份的保存时间。</summary>
    private void RefreshBackupButtons()
    {
        RefreshOne(_btnRestoreManual, _menuRestoreManual, SaveKind.Manual, "恢复上次手动保存时的布局");
        RefreshOne(_btnRestoreAuto, _menuRestoreAuto, SaveKind.Auto, "恢复上次自动保存时的布局");
    }

    private void RefreshOne(Button button, ToolStripMenuItem menuItem, SaveKind kind, string tip)
    {
        bool ok = _controller.HasBackup(kind);
        button.Enabled = ok;
        menuItem.Enabled = ok;
        if (!ok)
        {
            string none = kind == SaveKind.Manual ? "尚无手动备份：点一次「保存当前布局」后可用" : "尚无自动备份：等一次自动保存后可用";
            _tips.SetToolTip(button, none);
            return;
        }
        try
        {
            var t = File.GetLastWriteTime(_controller.Store.BackupPathFor(kind));
            _tips.SetToolTip(button, $"{tip}（{t:yyyy-MM-dd HH:mm:ss}）");
        }
        catch { _tips.SetToolTip(button, tip); }
    }

    /// <summary>保存按钮在还没保存过布局时加粗，引导先保存；两个备份恢复按钮按各自备份是否存在启用。</summary>
    private void EmphasizePrimaryAction(LayoutDocument? layout)
    {
        _btnSave.Font = layout == null ? FontPrimary : FontNormal;
    }

    private void DecideBanner(LayoutDocument? layout, DesktopGeometry? geom,
                              (bool autoArrange, bool snapToGrid) flags)
    {
        string echo = ActionEcho();
        string Sub(string fallback) => echo.Length > 0 ? echo : fallback;

        // 「自动排列图标」是唯一做什么都没用的状态，必须最先、最明确地告知
        if (flags.autoArrange)
        {
            ApplyBanner(BadBg, BadInk, "「自动排列图标」已开启",
                Sub("Windows 会覆盖手动位置。右键桌面 → 查看 → 取消勾选后重试"));
            return;
        }

        if (layout == null)
        {
            ApplyBanner(InfoBg, InfoInk, "尚未保存布局",
                Sub("摆好图标后点「保存当前布局」，之后显示变化会自动还原"));
            return;
        }

        if (geom == null)
        {
            ApplyBanner(WarnBg, WarnInk, "等待桌面就绪",
                Sub("未连接到桌面视图，资源管理器可能尚未启动"));
            return;
        }

        if (!_controller.AutoRestoreEnabled)
        {
            ApplyBanner(WarnBg, WarnInk, "自动恢复已关闭",
                Sub("显示变化后不会自动还原，需要手动恢复时点上方两个备份按钮"));
            return;
        }

        if (!SavedLayoutFits())
        {
            // 规划器预演确认有图标回不到原位，才提示——避免静态坐标比较的误报
            int needCols = layout.Items.Count > 0 ? layout.Items.Max(i => i.CellX) + 1 : 0;
            int needRows = layout.Items.Count > 0 ? layout.Items.Max(i => i.CellY) + 1 : 0;
            ApplyBanner(WarnBg, WarnInk, "当前屏幕放不下原布局",
                Sub($"原布局最多用到 {needCols} 列 × {needRows} 行，当前网格 {geom.Cols}×{geom.Rows}；" +
                    "部分图标回不到原位，恢复时会按分组顺序排到空位"));
            return;
        }

        ApplyBanner(ReadyBg, ReadyInk, "守护中",
            Sub(flags.snapToGrid
                ? "显示设置变化或资源管理器重启后，会自动还原这套排列"
                : "「将图标与网格对齐」已关闭，恢复精度可能下降"));
    }

    private void ApplyBanner(Color bg, Color ink, string title, string sub)
    {
        _banner.BackColor = bg;
        _accent.BackColor = ink;
        _lblStatus.Text = title;
        _lblStatus.ForeColor = ink;
        _lblSub.Text = sub;
        _lblSub.ForeColor = Color.FromArgb(96, 96, 104);
    }

    private void SaveLayout()
    {
        _btnSave.Enabled = false;
        try
        {
            bool ok = _controller.SaveLayout(out string message);
            UpdateUi();
            if (!ok) MessageBox.Show(message, "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _btnSave.Enabled = true; }
    }

    private async Task RestoreBackupAsync(SaveKind kind)
    {
        var button = kind == SaveKind.Manual ? _btnRestoreManual : _btnRestoreAuto;
        button.Enabled = false;
        try
        {
            var result = await _controller.RestoreBackupAsync(kind);
            UpdateUi();
            if (!result.Success) ShowRestoreFailure(result);
        }
        finally { UpdateUi(); }
    }

    private static void ShowRestoreFailure(RestoreResult result)
    {
        string text = result.Message;
        if (result.Details.Count > 0)
            text += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, result.Details.Take(10));
        MessageBox.Show(text, "恢复未完成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(_controller.Store.RootDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _controller.Store.RootDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) { Logger.Error("打开文件夹失败：" + ex.Message); }
    }

    private void ShowMainWindow()
    {
        Show();
        ShowInTaskbar = true;
        WindowState = FormWindowState.Normal;
        Activate();
        UpdateUi();
    }

    private static readonly uint WmTaskbarCreated = NativeMethods.RegisterWindowMessageW("TaskbarCreated");

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        // 资源管理器/任务栏重启后系统会广播 TaskbarCreated：立刻重连并判定，不必等 5 秒轮询
        if (m.Msg == (int)WmTaskbarCreated)
            _controller.NotifyExplorerRestarted();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        Logger.Info($"FormClosing：原因={e.CloseReason}，主动退出={_exiting}");
        // 只有托盘菜单「退出」才真正结束进程。其它任何来源的关闭请求——包括
        // 任务栏右键「关闭窗口」、任务管理器结束任务等会被 WinForms 标成
        // TaskManagerClosing 的外部 WM_CLOSE——一律取消并隐藏到托盘，避免“闪退”。
        if (!_exiting)
        {
            e.Cancel = true;
            Hide();
            ShowInTaskbar = false;
            _tray.ShowBalloonTip(1500, "仍在后台运行", "程序已最小化到托盘，继续守护桌面布局。", ToolTipIcon.Info);
            return;
        }
        _tray.Visible = false;
        _tray.Dispose();
    }

    /// <summary>
    /// 托盘菜单整块自绘：白底、1px 浅边框、圆角浅蓝悬停块、蓝色手绘对勾、细分隔线，
    /// 与主窗口的扁平风格一致（阴影与弹窗圆角由系统 DWM 负责）。
    /// </summary>
    private sealed class TrayMenuRenderer : ToolStripProfessionalRenderer
    {
        private static readonly Color MenuBg = Color.White;
        private static readonly Color BorderColor = Color.FromArgb(227, 231, 238);
        private static readonly Color ItemHot = Color.FromArgb(238, 244, 255);
        private static readonly Color Ink = Color.FromArgb(31, 41, 55);
        private static readonly Color DisabledInk = Color.FromArgb(156, 163, 175);
        private static readonly Color SeparatorInk = Color.FromArgb(232, 236, 242);
        private static readonly Color Accent = Color.FromArgb(37, 99, 235);

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(MenuBg);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            using var pen = new Pen(BorderColor, 1f);
            g.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        /// <summary>不再画默认的灰色勾选列背景（白底统一由 OnRenderToolStripBackground 画）。</summary>
        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            var rect = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            if (rect.Width <= 0 || rect.Height <= 0) return;
            var g = e.Graphics;
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = RoundRect(rect, 4);
            using var brush = new SolidBrush(ItemHot);
            g.FillPath(brush, path);
            g.SmoothingMode = old;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Text)) return;
            var color = e.Item.Enabled ? Ink : DisabledInk;
            var font = e.TextFont ?? e.Item.Font;
            TextRenderer.DrawText(e.Graphics, e.Text, font, e.TextRectangle, color,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(SeparatorInk, 1f);
            e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            var oldMode = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = e.ImageRectangle;
            if (r.Width <= 0 || r.Height <= 0) { g.SmoothingMode = oldMode; return; }
            using var pen = new Pen(Accent, 1.8f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            var pts = new[]
            {
                new PointF(r.Left + r.Width * 0.16f, r.Top + r.Height * 0.52f),
                new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.76f),
                new PointF(r.Left + r.Width * 0.86f, r.Top + r.Height * 0.26f),
            };
            g.DrawLines(pen, pts);
            g.SmoothingMode = oldMode;
        }

        private static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _echoTimer.Stop();
            _echoTimer.Dispose();
            _tips.Dispose();
            _tray.Dispose();
        }
        base.Dispose(disposing);
    }
}
