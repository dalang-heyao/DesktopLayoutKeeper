using System.Runtime.InteropServices;
using DesktopLayoutKeeper;

namespace DesktopLayoutKeeper.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        // 关键：必须在读取任何窗口矩形之前声明 PerMonitorV2，
        // 否则 GetClientRect 返回的是 DPI 虚拟化尺寸（1920 会变成 1536）。
        NativeMethods.SetProcessDpiAwarenessContext((IntPtr)(-4));
        Logger.Initialize(Path.Combine(Path.GetTempPath(), "dlk-tests"));

        Console.WriteLine("=== 计划器：同一分辨率原样还原 ===");
        TestIdentity();

        Console.WriteLine();
        Console.WriteLine("=== 计划器：分辨率缩小后按行分组续排 ===");
        TestShrink();

        Console.WriteLine();
        Console.WriteLine("=== 计划器：DPI 改变（125% → 150%）===");
        TestDpiChange();

        Console.WriteLine();
        Console.WriteLine("=== 计划器：图标增删 ===");
        TestAddRemove();

        Console.WriteLine();
        Console.WriteLine("=== 归一化：图标在公共/用户桌面间搬家 ===");
        TestDesktopRootNormalization();

        Console.WriteLine();
        Console.WriteLine("=== 黄条判定：锚定可还原不算放不下 ===");
        TestCapacityPreview();

        Console.WriteLine();
        Console.WriteLine("=== 计划器：容量溢出 ===");
        TestOverflow();

        Console.WriteLine();
        Console.WriteLine("=== 几何签名：资源管理器重启不该触发重排 ===");
        TestSignatureCompare();

        Console.WriteLine();
        Console.WriteLine("=== 锚定：网格变宽后贴右分组仍贴右边 ===");
        TestRightAnchorGrow();

        Console.WriteLine();
        Console.WriteLine("=== 锚定：网格变窄后右侧多列块不被拆散 ===");
        TestRightBlockShrink();

        Console.WriteLine();
        Console.WriteLine("=== 锚定：不贴边的分组与铺满整行都不位移 ===");
        TestNoDrift();

        Console.WriteLine();
        Console.WriteLine("=== 锚定：装不下时退回自适应 ===");
        TestAnchorFallback();

        Console.WriteLine();
        Console.WriteLine("=== 折算：只切分辨率不动图标，基准零位移 ===");
        TestFoldNoChange();

        Console.WriteLine();
        Console.WriteLine("=== 折算：在 1080p 下拖动，偏移折算回 2K 基准 ===");
        TestFoldAfterDrag();

        Console.WriteLine();
        Console.WriteLine("=== 折算：新增/删除图标同步回基准 ===");
        TestFoldAddRemove();

        Console.WriteLine();
        Console.WriteLine("=== 真实桌面：打乱后完整还原 ===");
        TestLiveRoundTrip();

        Console.WriteLine();
        Console.WriteLine($"结果：{_passed} 通过，{_failed} 失败");
        return _failed == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------
    // 构造一个与真实桌面同构的样本：20 列 × 8 行，若干行分组
    // ---------------------------------------------------------------
    private static LayoutDocument MakeLayout(int cols, int rows, int spX, int spY, int ox, int oy,
                                              Action<LayoutDocument>? customise = null)
    {
        // 复刻实测布局：行 0 有 3 个、行 7 塞满整行，模拟“每行一类软件”
        var rowsSpec = new List<List<int>>
        {
            new() { 0, 1, 2 },          // 第 0 行：系统图标
            new() { 0 },                // 第 1 行
            new() { 0, 3 },             // 第 2 行
            new() { 0, 1, 2 },          // 第 4 行（跳过第 3 行，模拟留白）
            new() { 0, 1, 2 },
            new() { 0, 1, 15, 16, 17, 18, 19 },
            Enumerable.Range(0, 20).ToList(),  // 第 7 行：满行
        };
        var rowIndices = new[] { 0, 1, 2, 4, 5, 6, 7 };

        var doc = new LayoutDocument
        {
            SavedAt = DateTimeOffset.Now,
            Display = new DisplaySignature { ViewWidth = cols * spX + ox, ViewHeight = rows * spY + oy, Dpi = 120, SpacingX = spX, SpacingY = spY },
            Grid = new GridInfo { SpacingX = spX, SpacingY = spY, OriginX = ox, OriginY = oy, Cols = cols, Rows = rows, SnapToGrid = true },
        };

        for (int r = 0; r < rowsSpec.Count; r++)
        {
            int cellY = rowIndices[r];
            for (int c = 0; c < rowsSpec[r].Count; c++)
            {
                int cellX = rowsSpec[r][c];
                doc.Items.Add(new SavedItem
                {
                    Id = $@"C:\Users\test\Desktop\R{cellY}C{cellX}.lnk",
                    Name = $"R{cellY}C{cellX}",
                    CellX = cellX,
                    CellY = cellY,
                    X = ox + cellX * spX,
                    Y = oy + cellY * spY,
                });
            }
        }
        customise?.Invoke(doc);
        return doc;
    }

    /// <summary>按给定的单元坐标构造布局，用于锚定相关的定向测试。</summary>
    private static LayoutDocument MakeCustom(int cols, int rows, int spX, int spY, int ox, int oy,
                                             params (int X, int Y)[] cells)
    {
        var doc = new LayoutDocument
        {
            SavedAt = DateTimeOffset.Now,
            Display = new DisplaySignature
            {
                ViewWidth = cols * spX + ox, ViewHeight = rows * spY + oy,
                Dpi = 120, SpacingX = spX, SpacingY = spY,
            },
            Grid = new GridInfo { SpacingX = spX, SpacingY = spY, OriginX = ox, OriginY = oy, Cols = cols, Rows = rows, SnapToGrid = true },
        };
        foreach (var (x, y) in cells)
        {
            doc.Items.Add(new SavedItem
            {
                Id = $@"C:\Users\test\Desktop\R{y}C{x}.lnk",
                Name = $"R{y}C{x}",
                CellX = x,
                CellY = y,
                X = ox + x * spX,
                Y = oy + y * spY,
            });
        }
        return doc;
    }

    private static DesktopGeometry Geom(int cols, int rows, int spX, int spY, int ox, int oy)
        => new()
        {
            ViewWidth = cols * spX + ox, ViewHeight = rows * spY + oy,
            SpacingX = spX, SpacingY = spY, Dpi = 120, OriginX = ox, OriginY = oy,
        };

    private static Dictionary<string, (int X, int Y)> CellsOf(RestorePlan plan)
        => plan.Placements.ToDictionary(p => p.Item.DisplayName, p => (p.CellX, p.CellY));

    /// <summary>把恢复计划落成一份"当前实况"布局（模拟在目标几何下抓取桌面）。</summary>
    private static LayoutDocument DocFromPlan(RestorePlan plan, DesktopGeometry geom)
    {
        var doc = new LayoutDocument
        {
            SavedAt = DateTimeOffset.Now,
            Display = new DisplaySignature
            {
                ViewWidth = geom.ViewWidth, ViewHeight = geom.ViewHeight, Dpi = geom.Dpi,
                SpacingX = geom.SpacingX, SpacingY = geom.SpacingY,
            },
            Grid = new GridInfo
            {
                SpacingX = geom.SpacingX, SpacingY = geom.SpacingY,
                OriginX = geom.OriginX, OriginY = geom.OriginY,
                Cols = plan.Cols, Rows = plan.Rows, SnapToGrid = true,
            },
        };
        foreach (var p in plan.Placements)
        {
            doc.Items.Add(new SavedItem
            {
                Id = p.Item.Id, Name = p.Item.DisplayName,
                CellX = p.CellX, CellY = p.CellY, X = p.X, Y = p.Y,
            });
        }
        return doc;
    }

    private static List<DesktopItem> ItemsFrom(LayoutDocument doc)
    {
        return doc.Items.Select((s, i) => new DesktopItem
        {
            Index = i,
            Id = s.Id,
            DisplayName = s.Name,
            Position = new POINT(s.X, s.Y),
        }).ToList();
    }

    private static void TestIdentity()
    {
        var doc = MakeLayout(20, 8, 95, 122, 17, 2);
        var geom = new DesktopGeometry { ViewWidth = 1920, ViewHeight = 1080, SpacingX = 95, SpacingY = 122, Dpi = 120, OriginX = 17, OriginY = 2 };
        var plan = LayoutPlanner.Plan(doc, ItemsFrom(doc), geom);

        Check("不触发自适应", !plan.Adaptive, $"Adaptive={plan.Adaptive}");
        Check("网格 20×8", plan.Cols == 20 && plan.Rows == 8, $"{plan.Cols}×{plan.Rows}");
        Check("全部图标都有目标位置", plan.Placements.Count == doc.Items.Count, $"{plan.Placements.Count}/{doc.Items.Count}");

        bool allExact = plan.Placements.All(p =>
            p.X == doc.Items.First(s => s.Id == p.Item.Id).X &&
            p.Y == doc.Items.First(s => s.Id == p.Item.Id).Y);
        Check("像素坐标与原布局完全一致", allExact, "");
        Check("没有重复占用单元", plan.Placements.Select(p => (p.CellX, p.CellY)).Distinct().Count() == plan.Placements.Count, "");
    }

    private static void TestShrink()
    {
        var doc = MakeLayout(20, 8, 95, 122, 17, 2);
        // 1280x720：列数 (1280-17)/95 = 13，行数 (720-2)/122 = 5
        var geom = new DesktopGeometry { ViewWidth = 1280, ViewHeight = 720, SpacingX = 95, SpacingY = 122, Dpi = 120, OriginX = 17, OriginY = 2 };
        var plan = LayoutPlanner.Plan(doc, ItemsFrom(doc), geom);

        Check("触发自适应", plan.Adaptive, $"Adaptive={plan.Adaptive}");
        Check("网格 13×5", plan.Cols == 13 && plan.Rows == 5, $"{plan.Cols}×{plan.Rows}");
        Check("全部图标都安排了位置", plan.Placements.Count == doc.Items.Count, $"{plan.Placements.Count}/{doc.Items.Count}");
        Check("无重叠单元", plan.Placements.Select(p => (p.CellX, p.CellY)).Distinct().Count() == plan.Placements.Count,
            $"distinct={plan.Placements.Select(p => (p.CellX, p.CellY)).Distinct().Count()}");
        Check("全部在边界内", plan.Placements.All(p => p.CellX >= 0 && p.CellX < plan.Cols && p.CellY >= 0 && p.CellY < plan.Rows), "");

        // 组内顺序必须保持：每个原行内按 CellX 升序的相对次序不变
        bool orderKept = true;
        foreach (var group in doc.Items.GroupBy(s => s.CellY))
        {
            var saved = group.OrderBy(s => s.CellX).Select(s => s.Id).ToList();
            var placed = plan.Placements.Where(p => saved.Contains(p.Item.Id))
                          .OrderBy(p => p.CellY).ThenBy(p => p.CellX)
                          .Select(p => p.Item.Id).ToList();
            if (!saved.SequenceEqual(placed)) { orderKept = false; break; }
        }
        Check("每行组内顺序保持不变", orderKept, "");

        // 每个分组占用到的行必须是连续的纵向带（允许纵向续行，不允许被打散到不相邻的行）
        bool bandContiguous = true;
        foreach (var group in doc.Items.GroupBy(s => s.CellY))
        {
            var ids = group.Select(s => s.Id).ToHashSet();
            var rowsUsed = plan.Placements.Where(p => ids.Contains(p.Item.Id))
                                          .Select(p => p.CellY).Distinct().OrderBy(r => r).ToList();
            if (rowsUsed.Count > 1 && rowsUsed.Last() - rowsUsed.First() + 1 != rowsUsed.Count)
            { bandContiguous = false; break; }
        }
        Check("每个分组占用连续行（纵向续行）", bandContiguous, "");

        var rowMix = plan.Placements.GroupBy(p => p.CellY).Select(g => g.Count()).ToList();
        Console.WriteLine($"    (第 7 行的 20 个图标在 13 列下折行，占用到第 {plan.Placements.Max(p => p.CellY)} 行)");
    }

    private static void TestDpiChange()
    {
        var doc = MakeLayout(20, 8, 95, 122, 17, 2);
        // 150%：间距按比例放大，原点也随之缩放；屏幕仍是 1920x1080
        var geom = new DesktopGeometry { ViewWidth = 1920, ViewHeight = 1080, SpacingX = 114, SpacingY = 146, Dpi = 144, OriginX = 20, OriginY = 2 };
        var plan = LayoutPlanner.Plan(doc, ItemsFrom(doc), geom);

        Check("网格按新间距重算", plan.Cols == (1920 - 20) / 114 && plan.Rows == (1080 - 2) / 146,
            $"{plan.Cols}×{plan.Rows}");
        Check("全部在边界内", plan.Placements.All(p => p.CellX >= 0 && p.CellX < plan.Cols && p.CellY >= 0 && p.CellY < plan.Rows), "");
        Check("像素坐标使用新间距", plan.Placements.All(p => p.X == 20 + p.CellX * 114 && p.Y == 2 + p.CellY * 146), "");
        Console.WriteLine($"    (DPI 150% 下网格收缩为 {plan.Cols}×{plan.Rows}，自适应={plan.Adaptive})");
    }

    private static void TestAddRemove()
    {
        var doc = MakeLayout(20, 8, 95, 122, 17, 2);
        var items = ItemsFrom(doc);

        // 删掉 3 个，新增 2 个（其中一个正好落在原布局占用的单元上）
        var removed = doc.Items.Take(3).Select(s => s.Id).ToHashSet();
        items = items.Where(i => !removed.Contains(i.Id)).ToList();
        items.Add(new DesktopItem { Index = 100, Id = @"C:\Users\test\Desktop\新图标A.lnk", DisplayName = "新图标A", Position = new POINT(17 + 10 * 95, 2 + 3 * 122) });
        // 放在第 7 行最后一列：该处被 R7C19 占用且 R7C19 未被删除，必然冲突
        items.Add(new DesktopItem { Index = 101, Id = @"C:\Users\test\Desktop\新图标B.lnk", DisplayName = "新图标B", Position = new POINT(17 + 19 * 95, 2 + 7 * 122) });

        var geom = new DesktopGeometry { ViewWidth = 1920, ViewHeight = 1080, SpacingX = 95, SpacingY = 122, Dpi = 120, OriginX = 17, OriginY = 2 };
        var plan = LayoutPlanner.Plan(doc, items, geom);

        Check("缺失的 3 个图标被跳过", plan.Missing.Count == 3, $"{plan.Missing.Count}");
        Check("识别出 2 个新图标", plan.NewItems.Count == 2, $"{plan.NewItems.Count}");
        Check("既有图标仍原样还原", !plan.Adaptive, "");
        Check("无重叠单元", plan.Placements.Select(p => (p.CellX, p.CellY)).Distinct().Count() == plan.Placements.Count, "");

        var conflictB = plan.Placements.FirstOrDefault(p => p.Item.Id.Contains("新图标B"));
        bool bMovedOffConflict = conflictB != null && !(conflictB.CellX == 19 && conflictB.CellY == 7);
        Check("冲突的新图标让出被占用的单元", bMovedOffConflict,
            conflictB == null ? "未安排" : $"({conflictB.CellX},{conflictB.CellY})");
        Check("新图标落在网格末尾附近", conflictB != null && conflictB.CellY >= 5,
            conflictB == null ? "未安排" : $"row={conflictB.CellY}");
        var freeA = plan.Placements.FirstOrDefault(p => p.Item.Id.Contains("新图标A"));
        Check("无冲突的新图标位置不变", freeA == null, freeA == null ? "未移动（正确）" : $"被移动了→({freeA.CellX},{freeA.CellY})");
    }

    /// <summary>
    /// 图标从公共桌面搬到用户桌面：绝对路径变了，但应视为同一个图标，
    /// 不能被误判成"删掉一个 + 新增一个"而污染基准。
    /// </summary>
    private static void TestDesktopRootNormalization()
    {
        string publicDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory).TrimEnd('\\');
        string userDesktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory).TrimEnd('\\');

        var doc = new LayoutDocument
        {
            SavedAt = DateTimeOffset.Now,
            Display = new DisplaySignature { ViewWidth = 1920, ViewHeight = 1080, Dpi = 96, SpacingX = 76, SpacingY = 100 },
            Grid = new GridInfo { SpacingX = 76, SpacingY = 100, OriginX = 16, OriginY = 2, Cols = 25, Rows = 10, SnapToGrid = true },
        };
        // 布局里记的是公共桌面路径
        doc.Items.Add(new SavedItem { Id = publicDesktop + @"\夸克网盘.lnk", Name = "夸克网盘", CellX = 0, CellY = 0 });
        doc.Items.Add(new SavedItem { Id = publicDesktop + @"\Epic.lnk", Name = "Epic", CellX = 1, CellY = 0 });
        // 当前桌面：同样两个图标，已搬到用户桌面；位置与保存一致
        var items = new List<DesktopItem>
        {
            new() { Index = 0, Id = userDesktop + @"\夸克网盘.lnk", DisplayName = "夸克网盘", Position = new POINT(16, 2) },
            new() { Index = 1, Id = userDesktop + @"\Epic.lnk", DisplayName = "Epic", Position = new POINT(92, 2) },
        };
        var geom = new DesktopGeometry { ViewWidth = 1920, ViewHeight = 1080, SpacingX = 76, SpacingY = 100, Dpi = 96, OriginX = 16, OriginY = 2 };
        var plan = LayoutPlanner.Plan(doc, items, geom);

        Check("跨桌面根目录搬家不判为缺失", plan.Missing.Count == 0, $"missing={plan.Missing.Count}");
        Check("跨桌面根目录搬家不判为新增", plan.NewItems.Count == 0, $"new={plan.NewItems.Count}");
        Check("跨桌面根目录搬家仍能原样还原 2 个图标", plan.Placements.Count == 2 && !plan.Adaptive,
            $"placed={plan.Placements.Count} adaptive={plan.Adaptive}");

        // 规范 Id：Canonicalize 应把公共桌面路径改写成用户桌面路径
        Check("Canonicalize 把公共桌面路径改写为用户桌面",
            DesktopId.Canonicalize(publicDesktop + @"\夸克网盘.lnk") == userDesktop + @"\夸克网盘.lnk",
            DesktopId.Canonicalize(publicDesktop + @"\夸克网盘.lnk"));
        Check("MatchKey 对两个桌面根目录给出相同键",
            DesktopId.MatchKey(publicDesktop + @"\a.lnk") == DesktopId.MatchKey(userDesktop + @"\a.lnk"), "");
        Check("虚拟项目 Id 不被改写",
            DesktopId.MatchKey("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}") == "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", "");
    }

    /// <summary>
    /// 黄条误报修复：27×11 布局在 25×11 屏幕上，贴右组靠锚定左移即可完整还原，
    /// 不应被标记为"放不下"。真正容量不足时才标记。
    /// </summary>
    private static void TestCapacityPreview()
    {
        // 27 列布局，最右列放几个贴右边图标
        var doc = MakeLayout(27, 11, 76, 93, 16, 2);
        var itemsFromWide = ItemsFrom(doc);
        // 25 列屏幕
        var narrowGeom = new DesktopGeometry { ViewWidth = 1920, ViewHeight = 1080, SpacingX = 76, SpacingY = 93, Dpi = 96, OriginX = 16, OriginY = 2 };
        var narrowPlan = LayoutPlanner.Plan(doc, itemsFromWide, narrowGeom);
        Check("27列布局在25列屏幕靠锚定还原，不报放不下", !narrowPlan.HasCapacityProblem,
            $"adaptive={narrowPlan.Adaptive} warnings={string.Join(" | ", narrowPlan.Warnings)}");

        // 极小屏幕：真放不下
        var tinyGeom = new DesktopGeometry { ViewWidth = 500, ViewHeight = 300, SpacingX = 76, SpacingY = 93, Dpi = 96, OriginX = 16, OriginY = 2 };
        var tinyPlan = LayoutPlanner.Plan(doc, itemsFromWide, tinyGeom);
        Check("极小屏幕确实报告放不下", tinyPlan.HasCapacityProblem,
            $"adaptive={tinyPlan.Adaptive} warnings={string.Join(" | ", tinyPlan.Warnings)}");
    }

    private static void TestOverflow()
    {
        var doc = MakeLayout(20, 8, 95, 122, 17, 2);
        int total = doc.Items.Count;
        // 极小屏幕：只能放 6×3 = 18 格，图标有 35 个
        var geom = new DesktopGeometry { ViewWidth = 600, ViewHeight = 400, SpacingX = 95, SpacingY = 122, Dpi = 96, OriginX = 17, OriginY = 2 };
        var plan = LayoutPlanner.Plan(doc, ItemsFrom(doc), geom);

        Check("报告容量不足", plan.Warnings.Any(w => w.Contains("最多容纳")), string.Join(" | ", plan.Warnings));
        Check("已安排的图标不重叠", plan.Placements.Select(p => (p.CellX, p.CellY)).Distinct().Count() == plan.Placements.Count, "");
        Check("已安排的图标都在边界内", plan.Placements.All(p => p.CellX >= 0 && p.CellX < plan.Cols && p.CellY >= 0 && p.CellY < plan.Rows), "");
        Console.WriteLine($"    ({total} 个图标 / {plan.Cols * plan.Rows} 格 → 安排 {plan.Placements.Count} 个，其余明确报告失败)");
    }

    // ---------------------------------------------------------------
    // 真实桌面往返测试：打乱后按计划还原，再逐项核对
    // ---------------------------------------------------------------
    private static void TestLiveRoundTrip()
    {
        using var session = new DesktopSession();
        if (!session.Connect(out string error))
        {
            Check("连接桌面", false, error);
            return;
        }
        var geom = session.Geometry!;
        Console.WriteLine($"    桌面：{session.Items.Count} 个图标，视图 {geom.ViewWidth}×{geom.ViewHeight}，网格 {geom.Cols}×{geom.Rows}，间距 {geom.SpacingX}×{geom.SpacingY}，原点 ({geom.OriginX},{geom.OriginY})");

        Check("网格原点识别成功", geom.OriginX >= 0 && geom.OriginY >= 0, $"origin=({geom.OriginX},{geom.OriginY})");

        var original = session.Items.ToDictionary(i => i.Id, i => (X: i.Position.X, Y: i.Position.Y));

        // 用应用同一套代码抓取布局
        var doc = new LayoutDocument
        {
            SavedAt = DateTimeOffset.Now,
            Display = new DisplaySignature { ViewWidth = geom.ViewWidth, ViewHeight = geom.ViewHeight, Dpi = geom.Dpi, SpacingX = geom.SpacingX, SpacingY = geom.SpacingY },
            Grid = new GridInfo { SpacingX = geom.SpacingX, SpacingY = geom.SpacingY, OriginX = geom.OriginX, OriginY = geom.OriginY, Cols = geom.Cols, Rows = geom.Rows, SnapToGrid = true },
        };
        foreach (var it in session.Items)
        {
            doc.Items.Add(new SavedItem
            {
                Id = it.Id,
                Name = it.DisplayName,
                CellX = LayoutPlanner.CellOf(it.Position.X, geom.SpacingX, geom.OriginX),
                CellY = LayoutPlanner.CellOf(it.Position.Y, geom.SpacingY, geom.OriginY),
                X = it.Position.X,
                Y = it.Position.Y,
            });
        }

        // JSON 往返，确认序列化无损
        var tmp = Path.Combine(Path.GetTempPath(), "dlk-tests", "roundtrip.json");
        Directory.CreateDirectory(Path.GetDirectoryName(tmp)!);
        var storeDir = Path.Combine(Path.GetTempPath(), "dlk-tests", "store");
        var store = new LayoutStore();
        typeof(LayoutStore).GetProperty("LayoutPath")!.GetValue(store);
        System.IO.File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(doc, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<LayoutDocument>(System.IO.File.ReadAllText(tmp))!;
        Check("布局 JSON 往返无损", reloaded.Items.Count == doc.Items.Count &&
              reloaded.Items.All(s => doc.Items.Any(o => o.Id == s.Id && o.CellX == s.CellX && o.CellY == s.CellY)), "");

        // 打乱：按行主序铺满网格前 N 格
        var scrambled = new List<(DesktopItem Item, int X, int Y)>();
        for (int i = 0; i < session.Items.Count; i++)
        {
            int c = i % geom.Cols, r = i / geom.Cols;
            scrambled.Add((session.Items[i], geom.OriginX + c * geom.SpacingX, geom.OriginY + r * geom.SpacingY));
        }
        session.ApplyPositions(scrambled);
        Thread.Sleep(500);
        session.Enumerate(out _);

        int movedByScramble = session.Items.Count(i => session.GetPosition(i) is var p &&
            (p.X != original[i.Id].X || p.Y != original[i.Id].Y));
        Check("打乱确实改变了位置", movedByScramble > 0, $"移动了 {movedByScramble} 个");

        // 还原
        var plan = LayoutPlanner.Plan(reloaded, session.Items, session.Geometry!);
        Check("还原计划为原样映射", !plan.Adaptive, $"Adaptive={plan.Adaptive}");
        int hr = session.ApplyPositions(plan.Placements.Select(p => (p.Item, p.X, p.Y)).ToList());
        Check("批量提交成功", hr == 0, $"hr=0x{hr:X8}");
        Thread.Sleep(600);

        int restored = 0;
        var bad = new List<string>();
        foreach (var item in session.Items)
        {
            var now = session.GetPosition(item);
            if (original.TryGetValue(item.Id, out var want))
            {
                if (now.X == want.X && now.Y == want.Y) restored++;
                else bad.Add($"{item.DisplayName}: 期望({want.X},{want.Y}) 实际({now.X},{now.Y})");
            }
        }
        Check($"全部 {original.Count} 个图标精确还原", restored == original.Count, string.Join("; ", bad.Take(5)));
    }

    // ---------------------------------------------------------------
    // 边缘锚定：右侧那一堆图标必须跟着右边缘走
    // ---------------------------------------------------------------
    private static void TestRightAnchorGrow()
    {
        // 20×8 基线：左边一组，最右列一竖条（模拟“习惯把东西堆在右边”）
        var doc = MakeCustom(20, 8, 95, 122, 17, 2,
            (0, 0), (1, 0), (2, 0), (0, 1), (1, 1),
            (18, 0), (19, 0), (19, 1));
        var geom = Geom(27, 11, 95, 122, 17, 2);   // 2560×1440 时实测为 27×11
        var plan = LayoutPlanner.Plan(doc, ItemsFrom(doc), geom);
        var cells = CellsOf(plan);

        Check("网格 27×11", plan.Cols == 27 && plan.Rows == 11, $"{plan.Cols}×{plan.Rows}");
        Check("不触发压缩重排", !plan.Adaptive, $"Adaptive={plan.Adaptive}");
        Check("识别出 1 组贴右", plan.Anchored && plan.AnchoredGroups == 1,
            $"Anchored={plan.Anchored} groups={plan.AnchoredGroups}");
        Check("竖向条仍贴最右列", cells["R0C19"] == (26, 0) && cells["R1C19"] == (26, 1),
            $"R0C19={cells["R0C19"]} R1C19={cells["R1C19"]}");
        Check("同块左邻格一起平移", cells["R0C18"] == (25, 0), $"R0C18={cells["R0C18"]}");
        Check("左侧分组零位移",
            cells["R0C0"] == (0, 0) && cells["R0C2"] == (2, 0) && cells["R1C1"] == (1, 1),
            $"R0C0={cells["R0C0"]} R0C2={cells["R0C2"]} R1C1={cells["R1C1"]}");
        Check("无重叠单元", plan.Placements.Select(p => (p.CellX, p.CellY)).Distinct().Count() == plan.Placements.Count, "");
    }

    private static void TestRightBlockShrink()
    {
        // 25×10 基线：右侧 2 列 × 2 行的块，缩小到 17 列后必须整块左移，而不是被 clamp 后换行拆散
        var doc = MakeCustom(25, 10, 95, 122, 17, 2,
            (0, 0), (1, 0), (2, 0),
            (23, 0), (24, 0), (23, 1), (24, 1));
        var geom = Geom(17, 6, 95, 122, 17, 2);
        var plan = LayoutPlanner.Plan(doc, ItemsFrom(doc), geom);
        var cells = CellsOf(plan);

        Check("不触发压缩重排", !plan.Adaptive, $"Adaptive={plan.Adaptive}");
        Check("右侧块整体左移 8 列",
            cells["R0C23"] == (15, 0) && cells["R0C24"] == (16, 0) &&
            cells["R1C23"] == (15, 1) && cells["R1C24"] == (16, 1),
            string.Join(" ", new[] { "R0C23", "R0C24", "R1C23", "R1C24" }.Select(k => $"{k}={cells[k]}")));
        Check("块内没有任何图标被甩到左边缘",
            new[] { "R0C23", "R0C24", "R1C23", "R1C24" }.All(k => cells[k].X >= 15),
            string.Join(" ", new[] { "R0C23", "R0C24", "R1C23", "R1C24" }.Select(k => $"{k}={cells[k]}")));
        Check("左侧分组零位移", cells["R0C0"] == (0, 0) && cells["R0C2"] == (2, 0), "");
        Check("全部在边界内",
            plan.Placements.All(p => p.CellX >= 0 && p.CellX < plan.Cols && p.CellY >= 0 && p.CellY < plan.Rows), "");
    }

    private static void TestNoDrift()
    {
        var cells = new List<(int, int)>();
        for (int x = 0; x < 20; x++) cells.Add((x, 7));   // 铺满整行
        cells.Add((10, 3));                                // 中间孤立图标（离两边都远）
        var doc = MakeCustom(20, 8, 95, 122, 17, 2, cells.ToArray());
        var plan = LayoutPlanner.Plan(doc, ItemsFrom(doc), Geom(27, 11, 95, 122, 17, 2));
        var placed = CellsOf(plan);

        Check("铺满整行的分组零位移",
            Enumerable.Range(0, 20).All(x => placed[$"R7C{x}"] == (x, 7)),
            string.Join(" ", Enumerable.Range(0, 20).Where(x => placed[$"R7C{x}"] != (x, 7)).Select(x => $"R7C{x}={placed[$"R7C{x}"]}")));
        Check("中间孤立图标零位移", placed["R3C10"] == (10, 3), $"R3C10={placed["R3C10"]}");
        Check("不产生任何贴右平移", !plan.Anchored, $"Anchored={plan.Anchored} groups={plan.AnchoredGroups}");
    }

    private static void TestAnchorFallback()
    {
        // 6 列的极端屏幕：贴右块左移 14 列后会压在左侧分组上 → 必须整体退回自适应压缩
        var doc = MakeCustom(20, 8, 95, 122, 17, 2,
            (0, 0), (1, 0), (2, 0),
            (14, 0), (15, 0), (16, 0), (17, 0), (18, 0), (19, 0));
        var plan = LayoutPlanner.Plan(doc, ItemsFrom(doc), Geom(6, 8, 95, 122, 17, 2));

        Check("退回自适应", plan.Adaptive, $"Adaptive={plan.Adaptive}");
        Check("无重叠单元",
            plan.Placements.Select(p => (p.CellX, p.CellY)).Distinct().Count() == plan.Placements.Count, "");
        Check("全部在边界内",
            plan.Placements.All(p => p.CellX >= 0 && p.CellX < plan.Cols && p.CellY >= 0 && p.CellY < plan.Rows), "");
        Check("全部图标都有位置", plan.Placements.Count == doc.Items.Count, $"{plan.Placements.Count}/{doc.Items.Count}");
    }

    // ---------------------------------------------------------------
    // 折算：单一基准 + 增量回写（模型 B）
    // ---------------------------------------------------------------
    private static LayoutDocument Baseline27()
        => MakeCustom(27, 11, 93, 122, 20, 2,
            (0, 0), (1, 0), (2, 0), (0, 1), (1, 1),      // 左侧一组
            (25, 0), (26, 0), (26, 1));                   // 右侧竖条

    private static void TestFoldNoChange()
    {
        var baseline = Baseline27();
        var geom = Geom(20, 8, 95, 123, 17, 2);           // 切到 1080p
        var plan = LayoutPlanner.Plan(baseline, ItemsFrom(baseline), geom);
        var current = DocFromPlan(plan, geom);            // 1080p 上恢复后的实况

        var folded = LayoutPlanner.FoldChanges(baseline, current, geom);
        var want = baseline.Items.ToDictionary(i => i.Id, i => (i.CellX, i.CellY));
        var bad = folded.Items.Where(i => !want.TryGetValue(i.Id, out var c) || c != (i.CellX, i.CellY)).ToList();

        Check("折算后图标数一致", folded.Items.Count == baseline.Items.Count, $"{folded.Items.Count}/{baseline.Items.Count}");
        Check("只是切了分辨率 → 基准单元零位移", bad.Count == 0,
            string.Join("; ", bad.Select(i => $"{i.Name}({i.CellX},{i.CellY})")));
        Check("基准几何未被改写",
            folded.Display.ViewWidth == baseline.Display.ViewWidth &&
            folded.Display.SpacingX == baseline.Display.SpacingX &&
            folded.Grid.Cols == baseline.Grid.Cols && folded.Grid.Rows == baseline.Grid.Rows,
            $"{folded.Display.ViewWidth} {folded.Display.SpacingX} {folded.Grid.Cols}×{folded.Grid.Rows}");
    }

    private static void TestFoldAfterDrag()
    {
        var baseline = Baseline27();
        var geom = Geom(20, 8, 95, 123, 17, 2);
        var current = DocFromPlan(LayoutPlanner.Plan(baseline, ItemsFrom(baseline), geom), geom);

        // 1080p 上：左边第一个图标右移 3 格；贴右竖条里的一个左移 4 格
        var left = current.Items.First(i => i.Name == "R0C0");
        left.CellX += 3;
        var right = current.Items.First(i => i.Name == "R0C26");
        right.CellX -= 4;

        var folded = LayoutPlanner.FoldChanges(baseline, current, geom);
        var byId = folded.Items.ToDictionary(i => i.Id, i => (i.CellX, i.CellY));

        Check("左侧图标偏移 +3 累加回基准", byId[left.Id] == (3, 0), $"{byId[left.Id]}");
        Check("贴右图标偏移 -4 累加回基准", byId[right.Id] == (22, 0), $"{byId[right.Id]}");
        Check("未动的图标仍然零位移",
            byId[baseline.Items.First(i => i.Name == "R1C1").Id] == (1, 1), "");
    }

    private static void TestFoldAddRemove()
    {
        var baseline = Baseline27();
        var geom = Geom(20, 8, 95, 123, 17, 2);
        var current = DocFromPlan(LayoutPlanner.Plan(baseline, ItemsFrom(baseline), geom), geom);

        var removed = current.Items.First(i => i.Name == "R0C2");
        current.Items.Remove(removed);
        current.Items.Add(new SavedItem
        {
            Id = @"C:\Users\test\Desktop\新图标.lnk",
            Name = "新图标",
            CellX = 19, CellY = 7,          // 1080p 下的最右列底部
            X = geom.OriginX + 19 * geom.SpacingX,
            Y = geom.OriginY + 7 * geom.SpacingY,
        });

        var folded = LayoutPlanner.FoldChanges(baseline, current, geom);
        var byId = folded.Items.ToDictionary(i => i.Id, i => (i.CellX, i.CellY));
        var added = folded.Items.FirstOrDefault(i => i.Name == "新图标");

        Check("删除的图标同步从基准移除", !byId.ContainsKey(removed.Id), "仍在");
        Check("新增图标折算到基准右边缘", added != null && (added.CellX, added.CellY) == (26, 7),
            added == null ? "未写入" : $"({added.CellX},{added.CellY})");
        Check("折算结果无重复单元",
            folded.Items.Select(i => (i.CellX, i.CellY)).Distinct().Count() == folded.Items.Count, "");
        Check("全部落在基准网格内",
            folded.Items.All(i => i.CellX >= 0 && i.CellX < 27 && i.CellY >= 0 && i.CellY < 11), "");
    }

    /// <summary>
    /// 资源管理器重启后桌面窗口句柄必然改变，但显示几何可能完全没变。
    /// 这种情况必须判定为"几何相同"，否则会用保存的旧布局覆盖用户未保存的手动调整。
    /// </summary>
    private static void TestSignatureCompare()
    {
        static DesktopSignature Sig(IntPtr h, int w, int hh, uint dpi, int sx, int sy, string mon, int count = 40)
            => new(h, w, hh, dpi, sx, sy, count, mon);

        var baseline = Sig((IntPtr)0x1111, 1920, 1080, 96, 76, 100, "M1");

        var newHandleSameGeom = Sig((IntPtr)0x2222, 1920, 1080, 96, 76, 100, "M1");
        Check("句柄变了、几何没变 → 视为同一几何（不重排）",
            baseline.SameGeometryAs(newHandleSameGeom), "");
        Check("但句柄变化本身仍能被 GeometryEquals 识别",
            !baseline.GeometryEquals(newHandleSameGeom), "");

        Check("缩放变化 → 几何变化",
            !baseline.SameGeometryAs(Sig((IntPtr)0x1111, 1920, 1080, 120, 95, 125, "M1")), "");
        Check("分辨率变化 → 几何变化",
            !baseline.SameGeometryAs(Sig((IntPtr)0x1111, 2560, 1440, 96, 76, 100, "M1")), "");
        Check("显示器拓扑变化 → 几何变化",
            !baseline.SameGeometryAs(Sig((IntPtr)0x1111, 1920, 1080, 96, 76, 100, "M1|M2")), "");
        Check("仅网格间距变化 → 几何变化",
            !baseline.SameGeometryAs(Sig((IntPtr)0x1111, 1920, 1080, 96, 80, 100, "M1")), "");
        Check("仅图标数量变化 → 不算几何变化",
            baseline.SameGeometryAs(Sig((IntPtr)0x1111, 1920, 1080, 96, 76, 100, "M1", 43)), "");
    }

    private static void Check(string name, bool condition, string detail)
    {
        if (condition) { _passed++; Console.WriteLine($"  [PASS] {name}"); }
        else { _failed++; Console.WriteLine($"  [FAIL] {name}  {detail}"); }
    }
}
