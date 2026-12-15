namespace DesktopLayoutKeeper;

/// <summary>
/// 图标稳定标识（Id）的归一化。
///
/// 背景：Windows 桌面同时呈现「当前用户桌面」与「公共桌面」两个目录的图标。
/// 一个快捷方式从公共桌面搬到用户桌面（或反之）后，文件系统绝对路径变了，
/// 但对用户而言仍是同一个桌面图标。若直接用绝对路径当 Id 匹配，会把同一次
/// 搬家误判成「删掉一个图标 + 新增一个图标」，进而污染基准布局。
///
/// 解决：匹配时把两个桌面根目录都折叠成统一的相对键，只比较文件名。
/// 虚拟项目（::{CLSID}）与其他位置的 Id 保持不变。
/// </summary>
public static class DesktopId
{
    private static readonly StringComparer KeyComparer = StringComparer.OrdinalIgnoreCase;

    // 两个桌面根目录的常见写法；尾部不带反斜杠，比较时忽略大小写。
    private static readonly string[] DesktopRoots = BuildDesktopRoots();

    private static string[] BuildDesktopRoots()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            string s = p.TrimEnd('\\', '/');
            if (s.Length > 0) set.Add(s);
        }
        Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        // 硬编码兜底：不同账户/OneDrive 重定向下，SpecialFolder 可能拿不到预期值。
        string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(user))
        {
            Add(user.TrimEnd('\\') + @"\Desktop");
            Add(@"C:\Users\Public\Desktop");
        }
        return set.ToArray();
    }

    /// <summary>是否已缓存的桌面根目录之一。</summary>
    private static bool IsDesktopRoot(string dir) => DesktopRoots.Any(r => KeyComparer.Equals(r, dir));

    /// <summary>
    /// 用于匹配的归一化键：桌面根目录下的文件折叠为文件名；其余原样。
    /// 大小写不敏感由调用方的字典/集合比较器保证。
    /// </summary>
    public static string MatchKey(string id)
    {
        if (string.IsNullOrEmpty(id)) return id;
        if (id.StartsWith("::{", StringComparison.Ordinal)) return id; // 虚拟项目

        int slash = id.LastIndexOf('\\');
        if (slash < 0) return id;
        string dir = id[..slash];
        string file = id[(slash + 1)..];
        return IsDesktopRoot(dir) ? file : id;
    }

    /// <summary>
    /// 保存时使用的规范 Id：把公共桌面路径改写成当前用户桌面路径，
    /// 使基准在图标搬家后能够「自愈」到真实位置，避免反复误判。
    /// 虚拟项目与其他位置不变。
    /// </summary>
    public static string Canonicalize(string id)
    {
        if (string.IsNullOrEmpty(id) || id.StartsWith("::{", StringComparison.Ordinal)) return id;
        int slash = id.LastIndexOf('\\');
        if (slash < 0) return id;
        string dir = id[..slash];
        if (!IsDesktopRoot(dir)) return id;

        string file = id[(slash + 1)..];
        string userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(userDesktop)) return id;
        return userDesktop.TrimEnd('\\') + "\\" + file;
    }
}
