using System.Text;
using Microsoft.Win32;

namespace DesktopLayoutKeeper;

public sealed class RestoreResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public int Requested { get; set; }
    public int Applied { get; set; }
    public int Failed { get; set; }
    public int Missing { get; set; }
    public int NewIcons { get; set; }
    public bool Adaptive { get; set; }
    public bool AutoArrangeSuspected { get; set; }
    public List<string> Details { get; } = new();
}

/// <summary>
/// 布局的捕获 / 恢复 / 自动监控。
/// 所有 Shell 调用都在 UI 线程（STA）执行，符合 IShellWindows 的线程模型要求。
/// </summary>
public sealed class LayoutController : IDisposable
{
    private readonly LayoutStore _store = new();
    private readonly DesktopSession _session = new();
    private readonly System.Windows.Forms.Timer _stableTimer;   // 一次性：稳定期后触发挂起的恢复
    private readonly System.Windows.Forms.Timer _retryTimer;    // 一次性：重连桌面失败时的短重试
    private readonly System.Windows.Forms.Timer _autoStartTimer;
    private readonly System.Windows.Forms.Timer _autoSaveTimer;

    private DesktopSignature? _lastSig;
    // 上一次观测到的显示几何。资源管理器重启时不清空它，
    // 用来判断"重启后环境到底变没变"，决定要不要覆盖图标位置。
    private DesktopSignature? _lastKnownGeometry;
    private SynchronizationContext? _uiContext;
    private DateTime _stableSince = DateTime.UtcNow;
    private bool _pendingRestore;
    private string _pendingReason = "显示环境变化";
    private int _retryAttempt;
    // 当前网格下"正确排列"的位置指纹（Id|格子X,格子Y 按 Id 排序串联）。恢复成功/保存/启动确认时更新。
    private string? _expectedFingerprint;
    private bool _busy;
    private bool _systemEventsHooked;

    private const int StableMilliseconds = 700;   // 签名需保持不变多久才算“稳定”
    private const int PostDelayMilliseconds = 1200; // 稳定后再等一会儿，让外壳把重排做完
    private const int MaxAttempts = 3;
    public const int DefaultAutoSaveMinutes = 30;      // 自动保存默认周期
    public const int MinAutoSaveMinutes = 3;           // 低于 120 秒静默期的间隔会被连续跳过，下限设为 3 分钟
    public const int MaxAutoSaveMinutes = 1440;
    private int _autoSaveMinutes = DefaultAutoSaveMinutes;
    private const int AutoSaveQuietSeconds = 120;      // 显示刚变化后等这么久再自动保存

    /// <summary>自动备份（保存）周期（分钟），可手动配置；默认 30。</summary>
    public int AutoSaveMinutes
    {
        get => _autoSaveMinutes;
        set
        {
            _autoSaveMinutes = Math.Clamp(value, MinAutoSaveMinutes, MaxAutoSaveMinutes);
            _autoSaveTimer.Interval = _autoSaveMinutes * 60 * 1000;
        }
    }

    public LayoutDocument? Layout { get; private set; }
    public string LoadError { get; private set; } = "";
    public bool AutoRestoreEnabled { get; set; }

    /// <summary>每 <see cref="AutoSaveMinutes"/> 分钟把当前布局写为基准并更新自动备份（有变化才写）。</summary>
    public bool AutoSaveEnabled { get; set; } = true;
    public DesktopGeometry? CurrentGeometry { get; private set; }
    public int CurrentIconCount { get; private set; }
    public string LastStatus { get; private set; } = "就绪";

    public event Action? StateChanged;
    public event Action<string>? StatusChanged;

    public LayoutStore Store => _store;

    /// <summary>
    /// 预演恢复规划：当前布局在当前网格下，是否有图标真的回不到原位。
    /// 与真正恢复用的是同一套 LayoutPlanner.Plan，因此贴右锚定等“看着越界、实际能救回”
    /// 的情况不会被误判成放不下。用于界面黄条，只读、不改任何状态。
    /// </summary>
    public bool PreviewHasCapacityProblem()
    {
        var layout = Layout;
        var geom = _session.Geometry;
        if (layout == null || geom == null) return false;
        if (_session.Items.Count == 0) return false;
        try
        {
            var plan = LayoutPlanner.Plan(layout, _session.Items, geom);
            return plan.HasCapacityProblem;
        }
        catch
        {
            // 预演失败不应影响界面，退回保守的“无问题”
            return false;
        }
    }

    public LayoutController()
    {
        Logger.Initialize(_store.RootDirectory);
        Layout = _store.Load(out string err);
        LoadError = err;
        if (err.Length > 0) Logger.Warn(err);
        if (Layout != null)
            Logger.Info($"已载入布局：{Layout.Items.Count} 个图标，保存于 {Layout.SavedAt:yyyy-MM-dd HH:mm:ss}，{Layout.Display}");

        // 纯事件驱动：不再有周期性轮询。稳定计时与重连重试都各用一次性定时器。
        _stableTimer = new System.Windows.Forms.Timer { Interval = StableMilliseconds };
        _stableTimer.Tick += OnStableTick;
        _retryTimer = new System.Windows.Forms.Timer { Interval = 800 };
        _retryTimer.Tick += (_, _) => { _retryTimer.Stop(); EvaluateEnvironment("资源管理器重启重试"); };

        _autoStartTimer = new System.Windows.Forms.Timer { Interval = 2500 };
        _autoStartTimer.Tick += OnStartupTick;

        _autoSaveTimer = new System.Windows.Forms.Timer
        {
            Interval = _autoSaveMinutes * 60 * 1000,
        };
        _autoSaveTimer.Tick += (_, _) => AutoSaveIfChanged();
    }

    public void Start()
    {
        ConnectAndEnumerate(quiet: true);
        _lastSig = _session.ReadSignature();
        _lastKnownGeometry = _lastSig;
        _stableSince = DateTime.UtcNow;
        _uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        // 初值：几何与基准一致时，基准指纹就是当前网格下的正确排列；
        // 几何不一致时留空，等启动检测恢复成功后写入。
        if (Layout != null && CurrentGeometry != null && !GeometryDiffers(Layout.Display, CurrentGeometry))
            _expectedFingerprint = Fingerprint(Layout);

        HookSystemEvents();

        _autoStartTimer.Start();
        // 始终启动计时器：开关随时可能在界面/托盘里被切换，Tick 内会先检查 AutoSaveEnabled
        _autoSaveTimer.Start();
    }

    /// <summary>
    /// 主体检测机制：订阅系统广播。分辨率/缩放变化时由 Windows 主动通知，
    /// 平时零开销，不需要靠定时器去“问”。
    /// </summary>
    private void HookSystemEvents()
    {
        try
        {
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _systemEventsHooked = true;
            Logger.Info("已订阅系统显示事件（纯事件驱动，无轮询）");
        }
        catch (Exception ex)
        {
            Logger.Warn("订阅系统显示事件失败：" + ex.Message);
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Logger.Info("收到系统事件：显示设置变化");
        Post(() => EvaluateEnvironment("显示设置变化"));
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        // 缩放在部分场景下只发 UserPreferenceChanged，不发 DisplaySettingsChanged
        if (e.Category != UserPreferenceCategory.General &&
            e.Category != UserPreferenceCategory.Desktop &&
            e.Category != UserPreferenceCategory.VisualStyle) return;
        Post(() => EvaluateEnvironment($"系统偏好变化（{e.Category}）"));
    }

    private void Post(Action action)
    {
        if (_uiContext != null) _uiContext.Post(_ => action(), null);
        else action();
    }

    /// <summary>
    /// 外壳（任务栏/资源管理器）重启广播（TaskbarCreated）。立即触发一次环境判定，
    /// 走"重连 + 几何是否变化 / 位置指纹核对"分支。
    /// </summary>
    public void NotifyExplorerRestarted()
    {
        Logger.Info("收到外壳广播 TaskbarCreated（任务栏/资源管理器重启）");
        Post(() => EvaluateEnvironment("资源管理器重启"));
    }

    /// <summary>手动刷新：重新连接并读取当前几何与图标数量。</summary>
    public void RefreshNow()
    {
        ConnectAndEnumerate(quiet: false);
        _lastSig = _session.ReadSignature();
        _lastKnownGeometry = _lastSig;
        _stableSince = DateTime.UtcNow;
        StateChanged?.Invoke();
    }

    private void OnStartupTick(object? sender, EventArgs e)
    {
        _autoStartTimer.Stop();
        if (!AutoRestoreEnabled || Layout == null) return;
        if (CurrentGeometry == null) return;

        // 启动时若当前几何与保存时不一致，说明上次关机前后发生过变化，补一次恢复。
        // 比较的是「真正决定单元→像素映射」的视图尺寸与网格间距，而不是 DPI 数值：
        // 改缩放后资源管理器可能在上报不同 DPI 的同时仍使用同一套网格，那不需要重排。
        if (GeometryDiffers(Layout.Display, CurrentGeometry))
        {
            SetStatus("启动检测到显示设置与保存时不一致，正在恢复…");
            _ = RunRestoreAsync("程序启动", applyDelay: true);
            return;
        }

        // 几何与基准一致：核对当前图标排列是否仍与基准相同，乱了就恢复
        _expectedFingerprint ??= Fingerprint(Layout);
        if (_session.Enumerate(out _) && _session.Geometry != null)
        {
            CurrentIconCount = _session.Items.Count;
            CurrentGeometry = _session.Geometry;
            if (ComputeArrangementFingerprint(_session.Geometry) != _expectedFingerprint)
            {
                Logger.Info("启动检测：图标排列与基准不一致，开始恢复…");
                SetStatus("启动检测到图标排列与基准不一致，正在恢复…");
                _ = RunRestoreAsync("程序启动", applyDelay: true);
            }
        }
    }

    /// <summary>两份显示签名是否使用了不同的“单元→像素”映射（视图尺寸或网格间距不同）。</summary>
    private static bool GeometryDiffers(DisplaySignature a, DisplaySignature b) =>
        a.ViewWidth != b.ViewWidth ||
        a.ViewHeight != b.ViewHeight ||
        a.SpacingX != b.SpacingX ||
        a.SpacingY != b.SpacingY;

    private static bool GeometryDiffers(DisplaySignature saved, DesktopGeometry geom) =>
        saved.ViewWidth != geom.ViewWidth ||
        saved.ViewHeight != geom.ViewHeight ||
        saved.SpacingX != geom.SpacingX ||
        saved.SpacingY != geom.SpacingY;

    /// <summary>只更新界面状态，不写日志——用于核心层已经记录过的消息，避免重复。</summary>
    private void SetStatusQuiet(string text)
    {
        LastStatus = text;
        StatusChanged?.Invoke(text);
    }

    private void SetStatus(string text)
    {
        LastStatus = text;
        Logger.Info(text);
        StatusChanged?.Invoke(text);
    }

    private void ConnectAndEnumerate(bool quiet)
    {
        if (!_session.Connect(out string error))
        {
            if (!quiet) SetStatus("连接桌面失败：" + error);
            else Logger.Warn("连接桌面失败：" + error);
            CurrentGeometry = null;
            CurrentIconCount = 0;
            return;
        }
        CurrentGeometry = _session.Geometry;
        CurrentIconCount = _session.Items.Count;
        if (!quiet)
            Logger.Info($"已连接桌面：{CurrentIconCount} 个图标，视图 {CurrentGeometry?.ViewWidth}×{CurrentGeometry?.ViewHeight}，网格 {CurrentGeometry?.SpacingX}×{CurrentGeometry?.SpacingY}");
    }

    /// <summary>
    /// 环境判定统一入口（全部由系统事件触发：显示设置变化 / 系统偏好变化 /
    /// 外壳广播 TaskbarCreated；没有周期性轮询）。
    ///
    /// 几何签名（客户区 + DPI + 间距 + 显示器 + 桌面窗口句柄）变了 → 完整枚举并恢复；
    /// 没变 → 用位置指纹核对一次图标排列，乱了也恢复。
    /// </summary>
    private void EvaluateEnvironment(string reason)
    {
        if (_busy) return;

        var defView = NativeMethods.FindDesktopDefView();
        if (defView == IntPtr.Zero)
        {
            if (_lastSig != null)
            {
                _lastSig = null;
                _stableSince = DateTime.UtcNow;
                _pendingRestore = false;
                Logger.Warn("检测到资源管理器已退出，等待其重新启动");
                SetStatus("资源管理器已退出，等待重启…");
            }
            // 外壳可能还没把桌面视图建好：短间隔重试几次（最多 8 次，约 6.4 秒）
            ScheduleReconnectRetry();
            return;
        }

        // 句柄变了 = 资源管理器重启过，旧 COM 连接已失效，需要重连
        if (!_session.IsConnected || defView != _session.DefViewHandle)
        {
            if (!_session.Connect(out string err))
            {
                Logger.Warn("重新连接桌面失败：" + err);
                ScheduleReconnectRetry();
                return;
            }
            _retryAttempt = 0;
            var newSig = _session.ReadSignature();
            _lastSig = newSig;
            _stableSince = DateTime.UtcNow;

            // 资源管理器重启后：几何变了直接排恢复；几何没变也不能盲信外壳还原的位置
            // （实测重启后图标可能被打乱），用位置指纹核对，不一致同样恢复。
            bool geometryChanged = newSig == null
                                   || _lastKnownGeometry == null
                                   || !_lastKnownGeometry.Value.SameGeometryAs(newSig.Value);
            _lastKnownGeometry = newSig;

            if (geometryChanged && AutoRestoreEnabled)
            {
                _pendingReason = "资源管理器重启";
                _pendingRestore = true;
                StartStableTimer();
                Logger.Info("资源管理器已重启，且显示几何与重启前不同，将恢复布局");
                SetStatus("资源管理器已重启且显示设置变化，等待稳定后恢复…");
            }
            else
            {
                Logger.Info("资源管理器已重启，显示几何未变，核对图标位置是否与基准一致…");
                VerifyArrangement("资源管理器重启");
                if (!_pendingRestore)
                {
                    Logger.Info("资源管理器已重启，显示设置未变，图标位置与基准一致，未重排");
                    SetStatus("资源管理器已重启，显示设置未变，未重排");
                }
            }
            StateChanged?.Invoke();
            return;
        }

        var sig = _session.ReadSignature();
        if (sig == null)
        {
            // COM 通道异常（例如外壳正在重建视图），丢弃连接，下一轮走重连分支
            _session.Dispose();
            _lastSig = null;
            return;
        }

        CurrentIconCount = sig.Value.ItemCount;

        if (_lastSig == null || !_lastSig.Value.GeometryEquals(sig.Value))
        {
            _lastSig = sig;
            _lastKnownGeometry = sig;
            _stableSince = DateTime.UtcNow;

            // 只有几何确实变了，才付出完整枚举的代价
            _session.Enumerate(out _);
            CurrentGeometry = _session.Geometry;
            CurrentIconCount = _session.Items.Count;

            Logger.Info($"显示环境变化（{reason}）：{DescribeChange()}");
            if (AutoRestoreEnabled)
            {
                _pendingReason = "显示环境变化";
                _pendingRestore = true;
                StartStableTimer();
                SetStatus("检测到显示设置变化，等待稳定后恢复…");
            }
            StateChanged?.Invoke();
            return;
        }

        // 系统事件触发但几何签名没变（显示器状态切换/休眠唤醒/切输入源等）：
        // 用位置指纹核对一次图标排列，不一致就排恢复。
        VerifyArrangement(reason);
    }

    private void StartStableTimer()
    {
        _stableTimer.Stop();
        _stableTimer.Start();
    }

    /// <summary>稳定期到：只负责把挂起的恢复真正发出去（再在 RunRestoreAsync 内等 1.2 秒）。</summary>
    private void OnStableTick(object? sender, EventArgs e)
    {
        _stableTimer.Stop();
        if (_busy || !_pendingRestore || !AutoRestoreEnabled) return;
        if ((DateTime.UtcNow - _stableSince).TotalMilliseconds < StableMilliseconds)
        {
            _stableTimer.Start();
            return;
        }
        _pendingRestore = false;
        _ = RunRestoreAsync(_pendingReason, applyDelay: true);
    }

    private void ScheduleReconnectRetry()
    {
        if (_retryAttempt >= 8) return;
        _retryAttempt++;
        _retryTimer.Stop();
        _retryTimer.Start();
    }

    /// <summary>
    /// 把"每个图标在哪一格"压成一个字符串指纹：Id|格子X,格子Y;（按 Id 排序）。
    /// 和基准的 Fingerprint 格式完全一致，直接字符串相等即可判断排列有没有变。
    /// </summary>
    private string ComputeArrangementFingerprint(DesktopGeometry geom)
    {
        var originX = geom.OriginX >= 0 ? geom.OriginX : 0;
        var originY = geom.OriginY >= 0 ? geom.OriginY : 0;
        var sb = new StringBuilder(_session.Items.Count * 48);
        foreach (var item in _session.Items.OrderBy(i => DesktopId.Canonicalize(i.Id), StringComparer.OrdinalIgnoreCase))
        {
            var id = DesktopId.Canonicalize(item.Id);
            var pos = item.Position;
            sb.Append(id).Append('|')
              .Append(LayoutPlanner.CellOf(pos.X, geom.SpacingX, originX)).Append(',')
              .Append(LayoutPlanner.CellOf(pos.Y, geom.SpacingY, originY)).Append(';');
        }
        return sb.ToString();
    }

    /// <summary>
    /// 事件路径的排列校验：整体算一个位置指纹，与"上次确认正确"的指纹比较；
    /// 不一致就挂起恢复（稳定期后由一次性定时器触发）。
    /// 仅在自动恢复开、有基准指纹、非“自动排列图标”、不忙且无挂起恢复时执行。
    /// </summary>
    private void VerifyArrangement(string reason)
    {
        if (Layout == null || !AutoRestoreEnabled || _busy || _pendingRestore) return;
        if (_expectedFingerprint == null) return;
        if (ReadViewFlags().autoArrange) return; // 系统会持续重排，恢复无意义
        if (!_session.Enumerate(out _)) return;
        var geom = _session.Geometry;
        if (geom == null) return;
        CurrentIconCount = _session.Items.Count;

        if (ComputeArrangementFingerprint(geom) == _expectedFingerprint) return;

        _pendingReason = "图标位置校验";
        _pendingRestore = true;
        _stableSince = DateTime.UtcNow;
        Logger.Info($"系统事件（{reason}）后发现图标排列与基准不一致，等待稳定后自动恢复");
        SetStatus("检测到图标被重排，等待稳定后恢复…");
        StartStableTimer();
        StateChanged?.Invoke();
    }

    private string DescribeChange()
    {
        var g = CurrentGeometry;
        if (g == null) return "桌面视图不可用";
        return $"视图 {g.ViewWidth}×{g.ViewHeight}，DPI {g.Dpi}，网格间距 {g.SpacingX}×{g.SpacingY}，显示器 {NativeMethods.DescribeMonitors()}";
    }

    // ------------------------------------------------------------------
    // 保存
    // ------------------------------------------------------------------

    /// <summary>
    /// 把当前桌面状态捕获成布局文档（不写盘）。
    /// 手动保存与自动保存共用这一份逻辑，避免两处实现走偏。
    /// </summary>
    private LayoutDocument? CaptureLayout(out string error)
    {
        error = "";
        if (!_session.Connect(out string connectError))
        {
            error = "连接桌面失败：" + connectError;
            return null;
        }
        var geom = _session.Geometry;
        if (geom == null || _session.Items.Count == 0)
        {
            error = "当前桌面没有图标";
            return null;
        }

        var originX = geom.OriginX >= 0 ? geom.OriginX : 0;
        var originY = geom.OriginY >= 0 ? geom.OriginY : 0;

        var doc = new LayoutDocument
        {
            SavedAt = DateTimeOffset.Now,
            Display = new DisplaySignature
            {
                ViewWidth = geom.ViewWidth,
                ViewHeight = geom.ViewHeight,
                Dpi = geom.Dpi,
                SpacingX = geom.SpacingX,
                SpacingY = geom.SpacingY,
                Monitors = NativeMethods.DescribeMonitors(),
            },
            Grid = new GridInfo
            {
                SpacingX = geom.SpacingX,
                SpacingY = geom.SpacingY,
                OriginX = originX,
                OriginY = originY,
                Cols = geom.Cols,
                Rows = geom.Rows,
                SnapToGrid = ReadViewFlags().snapToGrid,
            },
        };

        foreach (var item in _session.Items)
        {
            doc.Items.Add(new SavedItem
            {
                Id = DesktopId.Canonicalize(item.Id),
                Name = item.DisplayName,
                CellX = LayoutPlanner.CellOf(item.Position.X, geom.SpacingX, originX),
                CellY = LayoutPlanner.CellOf(item.Position.Y, geom.SpacingY, originY),
                X = item.Position.X,
                Y = item.Position.Y,
            });
        }

        return doc;
    }

    public bool SaveLayout(out string message)
    {
        var doc = CaptureLayout(out string error);
        if (doc == null)
        {
            message = error;
            Logger.Warn(message);
            return false;
        }

        try
        {
            _store.Save(doc, SaveKind.Manual);
        }
        catch (Exception ex)
        {
            message = "写入布局文件失败：" + ex.Message;
            Logger.Error(message);
            return false;
        }

        var geom = _session.Geometry!;
        Layout = doc;
        CurrentGeometry = geom;
        CurrentIconCount = _session.Items.Count;
        _expectedFingerprint = Fingerprint(doc);

        var flags = ReadViewFlags();
        message = $"已保存 {doc.Items.Count} 个图标（{geom.Cols}×{geom.Rows} 网格，{doc.Display}）";
        Logger.Info(message + " → " + _store.LayoutPath);
        if (!flags.snapToGrid)
            Logger.Warn("“将图标与网格对齐”似乎已关闭，图标未必落在网格上，恢复精度可能下降");
        SetStatus(message);
        StateChanged?.Invoke();
        return true;
    }

    /// <summary>布局指纹：只关心"哪个图标在哪个单元"，用于判断是否存在实质变化。</summary>
    private static string Fingerprint(LayoutDocument doc)
    {
        var sb = new StringBuilder(doc.Items.Count * 48);
        foreach (var item in doc.Items.OrderBy(i => i.Id, StringComparer.OrdinalIgnoreCase))
            sb.Append(item.Id).Append('|').Append(item.CellX).Append(',').Append(item.CellY).Append(';');
        return sb.ToString();
    }

    /// <summary>
    /// 定期保存（周期见 AutoSaveMinutes）。只在"确实变了"且"环境稳定"时写盘，
    /// 避免把显示变化过程中的临时错乱当成新基准。
    /// </summary>
    private void AutoSaveIfChanged()
    {
        if (!AutoSaveEnabled || _busy) return;

        // 环境刚变化过：此时位置可能还在被外壳调整，等下一轮
        if ((DateTime.UtcNow - _stableSince).TotalSeconds < AutoSaveQuietSeconds)
        {
            Logger.Info($"自动保存跳过：显示环境刚变化不足 {AutoSaveQuietSeconds} 秒");
            return;
        }

        // 自动排列开启时，位置由系统决定，不代表用户的分类意图
        if (ReadViewFlags().autoArrange)
        {
            Logger.Warn("自动保存跳过：「自动排列图标」已开启，当前位置没有保留价值");
            return;
        }

        var doc = CaptureLayout(out string error);
        if (doc == null)
        {
            Logger.Warn("自动保存跳过：" + error);
            return;
        }

        string currentArrangement = Fingerprint(doc); // 当前网格下桌面实际排列的指纹

        // 几何与基准不同：不直接写盘，而是把「实际位置 − 基准映射过来的期望位置」这点偏移折算回基准。
        // 基准永远用它自己那套网格表达，所以来回切分辨率不会逐次漂移，也不必为每个分辨率各存一份。
        bool folded = false;
        if (Layout != null && GeometryDiffers(Layout.Display, doc.Display))
        {
            var geom = _session.Geometry;
            if (geom == null) return;
            doc = LayoutPlanner.FoldChanges(Layout, doc, geom);
            folded = true;
        }

        if (Layout != null && Fingerprint(Layout) == Fingerprint(doc))
            return; // 与基准一致：不写盘，也不留日志

        try
        {
            _store.Save(doc, SaveKind.Auto);   // 只覆盖自动备份，手动备份不受影响
        }
        catch (Exception ex)
        {
            Logger.Error("自动保存失败：" + ex.Message);
            return;
        }

        Layout = doc;
        CurrentGeometry = _session.Geometry;
        CurrentIconCount = _session.Items.Count;
        _expectedFingerprint = currentArrangement;
        Logger.Info(folded
            ? $"已按当前显示折算回基准并保存 {doc.Items.Count} 个图标（{AutoSaveMinutes} 分钟定期）→ {_store.LayoutPath}"
            : $"已自动保存 {doc.Items.Count} 个图标（{AutoSaveMinutes} 分钟定期）→ {_store.LayoutPath}");
        SetStatus(folded ? "已把当前分辨率下的调整折算回基准" : "已自动保存当前布局");
        StateChanged?.Invoke();
    }

    // ------------------------------------------------------------------
    // 恢复
    // ------------------------------------------------------------------

    private async Task RunRestoreAsync(string reason, bool applyDelay)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if (applyDelay)
            {
                await Task.Delay(PostDelayMilliseconds);
            }

            RestoreResult? result = null;
            for (int attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                result = RestoreCore($"{reason}{(attempt > 1 ? $"（第 {attempt} 次尝试）" : "")}");
                if (result.Success) break;
                if (attempt < MaxAttempts) await Task.Delay(800 * attempt);
            }

            if (result != null)
            {
                SetStatusQuiet(result.Message);
                if (!result.Success) Logger.Error("恢复未完全成功：" + result.Message);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("自动恢复异常：" + ex);
            SetStatus("恢复异常：" + ex.Message);
        }
        finally
        {
            _busy = false;
            StateChanged?.Invoke();
        }
    }

    /// <summary>对应的备份快照是否存在（界面据此启用按钮）。</summary>
    public bool HasBackup(SaveKind kind) => _store.HasBackup(kind);

    /// <summary>
    /// 恢复某一份备份快照：把快照设为当前基准（不修改两份备份文件本身），
    /// 再按它重排桌面。手动备份只被手动保存覆盖，自动备份每次自动保存都会更新，
    /// 所以两者各自代表「最后一次手动保存时 / 最后一次自动保存时」的布局。
    /// </summary>
    public async Task<RestoreResult> RestoreBackupAsync(SaveKind kind)
    {
        string label = kind == SaveKind.Manual ? "手动备份" : "自动备份";
        if (_busy) return new RestoreResult { Success = false, Message = "正在执行其他操作，请稍候" };

        var doc = _store.LoadBackup(kind, out string error);
        if (doc == null)
        {
            Logger.Warn($"恢复上次{label}失败：{error}");
            return new RestoreResult { Success = false, Message = error };
        }

        _busy = true;
        try
        {
            await Task.Yield();
            try
            {
                _store.Promote(doc);
            }
            catch (Exception ex)
            {
                Logger.Error($"写入基准失败：{ex.Message}");
                return new RestoreResult { Success = false, Message = "写入布局文件失败：" + ex.Message };
            }
            Layout = doc;
            Logger.Info($"已将上次{label}设为当前布局（{doc.Items.Count} 个图标，保存于 {doc.SavedAt:yyyy-MM-dd HH:mm:ss}）");
            var result = RestoreCore($"恢复上次{label}");
            SetStatusQuiet(result.Message);
            return result;
        }
        catch (Exception ex)
        {
            Logger.Error($"恢复上次{label}异常：{ex.Message}");
            return new RestoreResult { Success = false, Message = "恢复失败：" + ex.Message };
        }
        finally
        {
            _busy = false;
            StateChanged?.Invoke();
        }
    }

    /// <summary>
    /// 恢复的实际执行体。刻意保持同步：所有 Shell COM 调用必须留在创建它的 STA 线程上，
    /// 一旦跨线程（await 后落到线程池）就会触发 RPC_E_WRONG_THREAD。
    /// </summary>
    public RestoreResult RestoreCore(string reason)
    {
        var result = new RestoreResult();
        Logger.Info($"开始恢复布局（{reason}）");

        if (Layout == null)
        {
            result.Message = "尚未保存任何布局，请先点击“保存当前布局”";
            return result;
        }
        if (!_session.Connect(out string error))
        {
            result.Message = "连接桌面失败：" + error;
            Logger.Error(result.Message);
            return result;
        }
        var geom = _session.Geometry;
        if (geom == null)
        {
            result.Message = "无法读取桌面视图几何信息";
            return result;
        }

        var flags = ReadViewFlags();
        result.AutoArrangeSuspected = flags.autoArrange;
        if (flags.autoArrange)
        {
            string warn = "检测到「自动排列图标」已开启，Windows 会覆盖手动位置。本程序不会修改该设置，请手动关闭后再恢复。";
            Logger.Warn(warn);
            result.Details.Add(warn);
        }

        var plan = LayoutPlanner.Plan(Layout, _session.Items, geom);
        result.Adaptive = plan.Adaptive;
        result.Missing = plan.Missing.Count;
        result.NewIcons = plan.NewItems.Count;
        result.Requested = plan.Placements.Count;
        foreach (var n in plan.Notes) Logger.Info(n);
        foreach (var w in plan.Warnings) { Logger.Warn(w); result.Details.Add(w); }

        if (plan.Missing.Count > 0)
            Logger.Info($"跳过 {plan.Missing.Count} 个已不存在的图标：" + string.Join("、", plan.Missing.Take(8).Select(m => m.Name)));

        if (plan.Placements.Count == 0)
        {
            result.Message = "没有需要恢复的图标";
            result.Success = plan.Missing.Count == Layout.Items.Count ? false : true;
            return result;
        }

        int hr = _session.ApplyPositions(plan.Placements.Select(p => (p.Item, p.X, p.Y)).ToList());
        if (hr != 0)
        {
            result.Message = $"设置图标位置失败 hr=0x{hr:X8}";
            Logger.Error(result.Message);
            return result;
        }

        // 校验：逐个读回实际位置，不用“假设成功”
        Thread.Sleep(120);
        var mismatches = new List<(PlannedPlacement Plan, POINT Actual)>();
        for (int pass = 0; pass < 6; pass++)
        {
            mismatches.Clear();
            foreach (var p in plan.Placements)
            {
                var actual = _session.GetPosition(p.Item);
                if (Math.Abs(actual.X - p.X) > 2 || Math.Abs(actual.Y - p.Y) > 2)
                    mismatches.Add((p, actual));
            }
            if (mismatches.Count == 0) break;
            Thread.Sleep(150);
        }

        result.Applied = plan.Placements.Count - mismatches.Count;
        result.Failed = mismatches.Count;

        foreach (var m in mismatches.Take(20))
        {
            string detail = $"「{m.Plan.Item.DisplayName}」期望 ({m.Plan.X},{m.Plan.Y}) 实际 ({m.Actual.X},{m.Actual.Y})";
            result.Details.Add(detail);
            Logger.Warn("位置未生效：" + detail);
        }

        var parts = new List<string>();
        parts.Add($"已恢复 {result.Applied}/{plan.Placements.Count} 个图标");
        if (result.Adaptive && plan.SavedCols > 0)
            parts.Add($"网格由 {plan.SavedCols}×{plan.SavedRows} 适配为 {plan.Cols}×{plan.Rows}");
        else if (plan.AnchoredGroups > 0)
            parts.Add($"贴右边缘的 {plan.AnchoredGroups} 组保持贴边");
        if (result.NewIcons > 0) parts.Add($"新增 {result.NewIcons} 个未纳入分组");
        if (result.Missing > 0) parts.Add($"跳过 {result.Missing} 个已删除");
        if (result.Failed > 0) parts.Add($"{result.Failed} 个未能放到目标位置");

        result.Success = result.Failed == 0;
        if (result.Success && _session.Enumerate(out _) && _session.Geometry != null)
        {
            // 恢复后重新枚举（位置与顺序已被外壳更新），把当前排列记为新的“正确指纹”
            CurrentGeometry = _session.Geometry;
            CurrentIconCount = _session.Items.Count;
            _expectedFingerprint = ComputeArrangementFingerprint(_session.Geometry);
        }
        result.Message = string.Join("，", parts);
        if (result.Failed > 0)
            result.Message += result.AutoArrangeSuspected
                ? "。疑似「自动排列图标」阻止了定位，请手动关闭后重试"
                : "。Windows 可能不允许这些位置，详情见日志";

        Logger.Info("恢复结束：" + result.Message);
        return result;
    }

    // ------------------------------------------------------------------
    // 视图标志：只读取，绝不修改用户设置
    // ------------------------------------------------------------------

    public static (bool autoArrange, bool snapToGrid) ReadViewFlags()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Bags\1\Desktop");
            if (key?.GetValue("FFlags") is int fflags)
            {
                const int FWF_AUTOARRANGE = 0x0001;
                const int FWF_SNAPTOGRID = 0x0004;
                return ((fflags & FWF_AUTOARRANGE) != 0, (fflags & FWF_SNAPTOGRID) != 0);
            }
        }
        catch { }
        return (false, true);
    }

    public void Dispose()
    {
        if (_systemEventsHooked)
        {
            try
            {
                SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
                SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            }
            catch { }
            _systemEventsHooked = false;
        }

        _stableTimer.Stop();
        _stableTimer.Dispose();
        _retryTimer.Stop();
        _retryTimer.Dispose();
        _autoStartTimer.Stop();
        _autoStartTimer.Dispose();
        _autoSaveTimer.Stop();
        _autoSaveTimer.Dispose();
        _session.Dispose();
    }
}
