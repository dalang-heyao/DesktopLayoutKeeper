using System.Runtime.InteropServices;
using System.Text;

namespace DesktopLayoutKeeper;

/// <summary>桌面上的一个图标。Id 是稳定标识，Index 只是本会话内的临时序号。</summary>
public sealed class DesktopItem
{
    public required int Index { get; init; }
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required POINT Position { get; init; }
    public IntPtr Pidl { get; init; }
}

public sealed class DesktopGeometry
{
    public int ViewWidth { get; init; }
    public int ViewHeight { get; init; }
    /// <summary>实际生效的列间距（由图标位置实测推导，而非 GetSpacing）。</summary>
    public int SpacingX { get; init; }
    public int SpacingY { get; init; }
    public int Dpi { get; init; }
    public int OriginX { get; init; }
    public int OriginY { get; init; }
    /// <summary>GetSpacing 报告的值，仅用于诊断；它可能与位置坐标系不同源。</summary>
    public int DeclaredSpacingX { get; init; }
    public int DeclaredSpacingY { get; init; }
    public bool GridFromPositions { get; init; }
    public int Cols => GeometryMath.Cols(ViewWidth, SpacingX, OriginX);
    public int Rows => GeometryMath.Rows(ViewHeight, SpacingY, OriginY);
    public int Capacity => Cols * Rows;
}

/// <summary>
/// 轻量几何签名：只做少量跨进程调用，不解析任何图标名称。
/// 用于高频轮询判断"环境是否变化"，实测约 20 µs；而完整枚举（解析 40 个图标名）要约 5800 µs。
/// </summary>
public readonly record struct DesktopSignature(
    IntPtr DefView,
    int ViewWidth,
    int ViewHeight,
    uint Dpi,
    int SpacingX,
    int SpacingY,
    int ItemCount,
    string Monitors)
{
    /// <summary>
    /// 只比较影响布局的部分。图标数量的变化不应触发重排。
    /// </summary>
    public bool SameGeometryAs(DesktopSignature other) =>
        ViewWidth == other.ViewWidth &&
        ViewHeight == other.ViewHeight &&
        Dpi == other.Dpi &&
        SpacingX == other.SpacingX &&
        SpacingY == other.SpacingY &&
        Monitors == other.Monitors;

    /// <summary>
    /// 当前会话内是否仍是同一套显示环境。
    /// 注意包含了桌面窗口句柄：资源管理器重启后句柄必变，因此这里会被判为"变了"。
    /// 判断"显示几何有没有变"请用 <see cref="SameGeometryAs"/>。
    /// </summary>
    public bool GeometryEquals(DesktopSignature other) =>
        DefView == other.DefView && SameGeometryAs(other);
}

public static class GeometryMath
{    /// <summary>列数：(可用宽度 - 起始留白) / 列间距。1920/95/17 → 20，与实测一致。</summary>
    public static int Cols(int viewWidth, int spacingX, int originX)
    {
        if (spacingX <= 0) return 0;
        int usable = viewWidth - originX;
        return usable <= 0 ? 0 : Math.Max(1, usable / spacingX);
    }

    public static int Rows(int viewHeight, int spacingY, int originY)
    {
        if (spacingY <= 0) return 0;
        int usable = viewHeight - originY;
        return usable <= 0 ? 0 : Math.Max(1, usable / spacingY);
    }
}

/// <summary>
/// 桌面 Shell 视图的跨进程访问会话。
///
/// 实现要点（已在本机 Windows 11 build 26300 上实测确认）：
///  1. 桌面 SysListView32 带 LVS_OWNERDATA 风格，LVM_SETITEMPOSITION32 会被静默忽略，
///     因此不能用原始 ListView 消息读写位置。
///  2. 正确做法是拿到桌面视图的 IFolderView：
///     IShellWindows(SWC_DESKTOP) → IServiceProvider → IShellBrowser(ISID_STopLevelBrowser)
///     → QueryActiveShellView → QI IFolderView。全程由 COM 跨进程编组，无需注入、无需提权。
///  3. WM_GETISHELLBROWSER 在跨进程时返回 NULL（指针无法跨地址空间），不可用。
///  4. IFolderView::SelectAndPositionItems(SVSI_POSITIONITEM) 是唯一可靠的写入路径，
///     批量提交时位置精确生效（实测 40/40）。
/// </summary>
public sealed class DesktopSession : IDisposable
{
    private IFolderView? _view;
    private readonly List<IntPtr> _pidls = new();
    private object? _shellWindows;
    private object? _serviceProvider;
    private object? _shellBrowser;

    public IntPtr DefViewHandle { get; private set; }
    public IntPtr ListViewHandle { get; private set; }
    public uint ExplorerPid { get; private set; }
    public bool IsConnected => _view != null;

    public IReadOnlyList<DesktopItem> Items { get; private set; } = Array.Empty<DesktopItem>();
    public DesktopGeometry? Geometry { get; private set; }

    /// <summary>连接桌面视图并枚举全部图标。失败时返回 false 并给出原因。</summary>
    public bool Connect(out string error)
    {
        Dispose();
        error = "";

        DefViewHandle = NativeMethods.FindDesktopDefView();
        if (DefViewHandle == IntPtr.Zero || !NativeMethods.IsWindow(DefViewHandle))
        {
            error = "未找到桌面视图窗口（SHELLDLL_DefView），资源管理器可能尚未启动";
            return false;
        }
        ListViewHandle = NativeMethods.FindWindowEx(DefViewHandle, IntPtr.Zero, "SysListView32", null);
        NativeMethods.GetWindowThreadProcessId(DefViewHandle, out uint pid);
        ExplorerPid = pid;

        try
        {
            var clsidShellWindows = new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
            var iidShellWindows = new Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85");
            int hr = NativeMethods.CoCreateInstance(ref clsidShellWindows, IntPtr.Zero,
                        NativeMethods.CLSCTX_LOCAL_SERVER, ref iidShellWindows, out IntPtr pShellWindows);
            if (hr != 0 || pShellWindows == IntPtr.Zero)
            {
                error = $"创建 ShellWindows 失败 hr=0x{hr:X8}";
                return false;
            }
            var shellWindows = (IShellWindows)Marshal.GetObjectForIUnknown(pShellWindows);
            Marshal.Release(pShellWindows);
            _shellWindows = shellWindows;

            // pvarLoc / pvarLocRoot 必须是合法的 VT_EMPTY VARIANT，传 NULL 会被代理拒绝
            IntPtr vLoc = Marshal.AllocHGlobal(24);
            IntPtr vRoot = Marshal.AllocHGlobal(24);
            for (int i = 0; i < 24; i++) { Marshal.WriteByte(vLoc, i, 0); Marshal.WriteByte(vRoot, i, 0); }
            int hrFind;
            IntPtr pDisp;
            try
            {
                hrFind = shellWindows.FindWindowSW(vLoc, vRoot, NativeMethods.SWC_DESKTOP,
                                                  out _, NativeMethods.SWFO_NEEDDISPATCH, out pDisp);
            }
            finally
            {
                Marshal.FreeHGlobal(vLoc);
                Marshal.FreeHGlobal(vRoot);
            }

            if (hrFind != 0 || pDisp == IntPtr.Zero)
            {
                error = $"定位桌面 Shell 窗口失败 hr=0x{hrFind:X8}";
                return false;
            }

            var provider = (IServiceProvider)Marshal.GetObjectForIUnknown(pDisp);
            Marshal.Release(pDisp);
            _serviceProvider = provider;

            var sidTopLevelBrowser = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
            var iidShellBrowser = new Guid("000214E2-0000-0000-C000-000000000046");
            hr = provider.QueryService(ref sidTopLevelBrowser, ref iidShellBrowser, out IntPtr pBrowser);
            if (hr != 0 || pBrowser == IntPtr.Zero)
            {
                error = $"获取 IShellBrowser 失败 hr=0x{hr:X8}";
                return false;
            }
            var browser = (IShellBrowser)Marshal.GetObjectForIUnknown(pBrowser);
            Marshal.Release(pBrowser);
            _shellBrowser = browser;

            hr = browser.QueryActiveShellView(out IntPtr pView);
            if (hr != 0 || pView == IntPtr.Zero)
            {
                error = $"QueryActiveShellView 失败 hr=0x{hr:X8}";
                return false;
            }

            var iidFolderView = new Guid("cde725b0-ccc9-4519-917e-325d72fab4ce");
            hr = Marshal.QueryInterface(pView, ref iidFolderView, out IntPtr pFolderView);
            Marshal.Release(pView);
            if (hr != 0 || pFolderView == IntPtr.Zero)
            {
                error = $"获取 IFolderView 失败 hr=0x{hr:X8}";
                return false;
            }
            _view = (IFolderView)Marshal.GetObjectForIUnknown(pFolderView);
            Marshal.Release(pFolderView);

            return Enumerate(out error);
        }
        catch (Exception ex)
        {
            error = "连接桌面视图时异常：" + ex.Message;
            Dispose();
            return false;
        }
    }

    /// <summary>重新枚举当前图标（位置变化后必须重新读取，不能缓存）。</summary>
    public bool Enumerate(out string error)
    {
        error = "";
        if (_view == null) { error = "尚未连接到桌面视图"; return false; }

        foreach (var p in _pidls) NativeMethods.CoTaskMemFree(p);
        _pidls.Clear();

        int hr = _view.ItemCount(NativeMethods.SVGIO_ALLVIEW, out int count);
        if (hr != 0)
        {
            error = $"读取图标数量失败 hr=0x{hr:X8}（资源管理器可能正在重启）";
            return false;
        }

        var list = new List<DesktopItem>(count);
        for (int i = 0; i < count; i++)
        {
            hr = _view.Item(i, out IntPtr pidl);
            if (hr != 0 || pidl == IntPtr.Zero)
            {
                error = $"读取第 {i} 个图标失败 hr=0x{hr:X8}";
                continue;
            }
            _pidls.Add(pidl);

            string id = GetName(pidl, Sigdn.DesktopAbsoluteParsing);
            string display = GetName(pidl, Sigdn.NormalDisplay);
            if (string.IsNullOrEmpty(id)) id = $"<unnamed:{i}:{display}>";
            if (string.IsNullOrEmpty(display)) display = id;

            _view.GetItemPosition(pidl, out POINT pt);
            list.Add(new DesktopItem
            {
                Index = i,
                Id = id,
                DisplayName = display,
                Position = pt,
                Pidl = pidl,
            });
        }
        Items = list;

        if (NativeMethods.GetClientRect(DefViewHandle, out RECT cr) && cr.Width > 0 && cr.Height > 0)
        {
            _view.GetSpacing(out POINT declared);
            if (declared.X <= 0) declared.X = 95;
            if (declared.Y <= 0) declared.Y = 122;

            var grid = DetectGrid(list, cr.Width, cr.Height, declared);
            Geometry = new DesktopGeometry
            {
                ViewWidth = cr.Width,
                ViewHeight = cr.Height,
                SpacingX = grid.pitchX,
                SpacingY = grid.pitchY,
                Dpi = (int)NativeMethods.GetDpiForWindow(DefViewHandle),
                OriginX = grid.originX,
                OriginY = grid.originY,
                DeclaredSpacingX = declared.X,
                DeclaredSpacingY = declared.Y,
                GridFromPositions = grid.empirical,
            };
        }
        return true;
    }

    /// <summary>
    /// 从图标实际位置反推网格，而不是相信 IFolderView::GetSpacing。
    ///
    /// 实测（Windows 11 build 26300，改过显示缩放后）：GetSpacing 返回 95×125，
    /// 而图标实际落在 76×100 的网格上，两者恰好相差 1.25 倍 —— 说明
    /// GetSpacing 与位置坐标不同源。若把两者混用，算出的列数/行数会全错。
    /// 因此以位置为准：列间距 = 相邻列差值的最大公约数，原点 = 最小坐标。
    /// </summary>
    private static (int pitchX, int pitchY, int originX, int originY, bool empirical)
        DetectGrid(IReadOnlyList<DesktopItem> items, int viewWidth, int viewHeight, POINT declared)
    {
        if (items.Count < 2)
            return (declared.X, declared.Y, 0, 0, false);

        var (pitchX, originX, okX) = DetectAxis(items.Select(i => i.Position.X), viewWidth, declared.X);
        var (pitchY, originY, okY) = DetectAxis(items.Select(i => i.Position.Y), viewHeight, declared.Y);

        if (okX && okY) return (pitchX, pitchY, originX, originY, true);

        // 单轴成功就单轴采用，另一轴退回声明值
        return (okX ? pitchX : declared.X,
                okY ? pitchY : declared.Y,
                originX,
                originY,
                okX || okY);
    }

    private static (int pitch, int origin, bool ok) DetectAxis(IEnumerable<int> positions, int extent, int fallback)
    {
        var values = positions.Distinct().OrderBy(v => v).ToList();
        if (values.Count == 0) return (fallback, 0, false);
        if (values.Count == 1) return (fallback, values[0], false);

        int g = 0;
        for (int i = 1; i < values.Count; i++)
            g = Gcd(g, values[i] - values[i - 1]);

        // 间距必须落在合理区间，否则说明图标并没落在统一网格上（例如“对齐到网格”被关掉）
        if (g < 16 || g > extent / 2) return (fallback, values[0], false);

        int origin = values[0];
        // 校验：所有坐标都应能落在 origin + k*pitch 上（容差 1px）
        foreach (var v in values)
        {
            int k = (int)Math.Round((v - origin) / (double)g);
            if (Math.Abs(origin + k * g - v) > 1) return (fallback, origin, false);
        }
        return (g, origin, true);
    }

    private static int Gcd(int a, int b)
    {
        a = Math.Abs(a); b = Math.Abs(b);
        while (b != 0) { int t = a % b; a = b; b = t; }
        return a;
    }

    private static string GetName(IntPtr pidl, Sigdn form)
    {
        if (NativeMethods.SHGetNameFromIDList(pidl, form, out IntPtr p) != 0 || p == IntPtr.Zero)
            return "";
        try { return Marshal.PtrToStringUni(p) ?? ""; }
        finally { NativeMethods.CoTaskMemFree(p); }
    }

    public POINT GetPosition(DesktopItem item)
    {
        if (_view == null) return item.Position;
        return _view.GetItemPosition(item.Pidl, out POINT pt) == 0 ? pt : item.Position;
    }

    /// <summary>
    /// 一次性批量提交所有目标位置。单次调用可避免逐个移动时互相挤压（实测全量 40/40 精确）。
    /// </summary>
    public int ApplyPositions(IReadOnlyList<(DesktopItem Item, int X, int Y)> placements)
    {
        if (_view == null || placements.Count == 0) return 0;

        int n = placements.Count;
        int ptrSize = IntPtr.Size;
        IntPtr pArray = Marshal.AllocHGlobal(ptrSize * n);
        IntPtr pPoints = Marshal.AllocHGlobal(8 * n);
        try
        {
            for (int i = 0; i < n; i++)
            {
                Marshal.WriteIntPtr(pArray, i * ptrSize, placements[i].Item.Pidl);
                Marshal.WriteInt32(pPoints, i * 8, placements[i].X);
                Marshal.WriteInt32(pPoints, i * 8 + 4, placements[i].Y);
            }
            return _view.SelectAndPositionItems((uint)n, pArray, pPoints, NativeMethods.SVSI_POSITIONITEM);
        }
        finally
        {
            Marshal.FreeHGlobal(pArray);
            Marshal.FreeHGlobal(pPoints);
        }
    }

    /// <summary>
    /// 高频轮询专用的轻量读取：客户区尺寸、DPI、间距、图标数量、显示器拓扑。
    /// 不枚举图标、不解析名称，因此成本比 <see cref="Enumerate"/> 低两个数量级。
    /// 连接失效时返回 null，由调用方决定是否重连。
    /// </summary>
    public DesktopSignature? ReadSignature()
    {
        if (_view == null || DefViewHandle == IntPtr.Zero) return null;
        try
        {
            if (!NativeMethods.GetClientRect(DefViewHandle, out RECT cr) || cr.Width <= 0) return null;

            int hr = _view.ItemCount(NativeMethods.SVGIO_ALLVIEW, out int count);
            if (hr != 0) return null; // COM 连接已断（资源管理器重启等）

            int spX = 0, spY = 0;
            if (_view.GetSpacing(out POINT sp) == 0) { spX = sp.X; spY = sp.Y; }

            return new DesktopSignature(
                DefViewHandle, cr.Width, cr.Height,
                NativeMethods.GetDpiForWindow(DefViewHandle),
                spX, spY, count,
                NativeMethods.DescribeMonitors());
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        foreach (var p in _pidls) NativeMethods.CoTaskMemFree(p);
        _pidls.Clear();
        Items = Array.Empty<DesktopItem>();

        ReleaseCom(ref _view);
        ReleaseCom(ref _shellBrowser);
        ReleaseCom(ref _serviceProvider);
        ReleaseCom(ref _shellWindows);
        DefViewHandle = IntPtr.Zero;
        ListViewHandle = IntPtr.Zero;
    }

    private static void ReleaseCom<T>(ref T? obj) where T : class
    {
        if (obj == null) return;
        try
        {
            if (Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
        }
        catch { /* 资源管理器已退出时释放可能报错，忽略 */ }
        obj = null;
    }
}
