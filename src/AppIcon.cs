using System.Drawing;
using System.Reflection;

namespace DesktopLayoutKeeper;

/// <summary>
/// 统一的图标来源：从程序集内嵌的 app.ico 读取（同一份 ico 也作为 exe 图标），
/// 保证任务栏、标题栏、系统托盘、exe 文件图标四者完全一致。
/// </summary>
internal static class AppIcon
{
    private const string ResourceName = "DesktopLayoutKeeper.app.ico";

    public static Icon Get(int size)
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName);
            if (stream == null) return SystemIcons.Application;
            // ico 内含 16/20/24/32/40/48/64/256 多种尺寸，这里由系统挑最接近的一张
            return new Icon(stream, size, size);
        }
        catch
        {
            return SystemIcons.Application;
        }
    }

    /// <summary>窗口/任务栏用系统大图标尺寸（125% 缩放下是 40px）。</summary>
    public static Icon ForWindow() => Get(SystemInformation.IconSize.Width);

    /// <summary>托盘用系统小图标尺寸（125% 缩放下是 20px）。</summary>
    public static Icon ForTray() => Get(SystemInformation.SmallIconSize.Width);
}
