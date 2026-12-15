namespace DesktopLayoutKeeper;

public sealed class PlannedPlacement
{
    public required DesktopItem Item { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public int CellX { get; init; }
    public int CellY { get; init; }
    public bool IsNewItem { get; init; }
}

public sealed class RestorePlan
{
    public List<PlannedPlacement> Placements { get; } = new();
    public List<SavedItem> Missing { get; } = new();
    public List<DesktopItem> NewItems { get; } = new();
    public List<string> Warnings { get; } = new();
    /// <summary>过程说明（正常信息，不是警告）。</summary>
    public List<string> Notes { get; } = new();
    public bool Adaptive { get; set; }
    /// <summary>
    /// 当前网格是否真的放不下原布局（有图标回不到原位/无法放到目标位置）。
    /// 纯边缘锚定平移不算——它只是把贴边的组移到新边缘，布局语义完整保留。
    /// </summary>
    public bool HasCapacityProblem { get; set; }
    /// <summary>是否发生过"贴合边缘的图标组跟着边缘平移"。</summary>
    public bool Anchored { get; set; }
    /// <summary>本次按边缘锚定平移的组数。</summary>
    public int AnchoredGroups { get; set; }
    public int Cols { get; set; }
    public int Rows { get; set; }
    public int OriginX { get; set; }
    public int OriginY { get; set; }
    public int SpacingX { get; set; }
    public int SpacingY { get; set; }
    public int SavedCols { get; set; }
    public int SavedRows { get; set; }
}

/// <summary>
/// 把“保存时的网格单元”映射到“当前的网格单元”。
///
/// 设计原则：
///  - 布局以“单元坐标（列,行）”保存，而不是像素，因此分辨率/DPI 变化后可以重新计算坐标。
///  - 贴边的图标簇按“离哪条边更近”判定锚点：贴右的整组随右边缘平移，
///    所以网格变宽变窄时右侧那一堆仍然贴着右边（详见 <see cref="MapWithAnchors"/>）。
///  - 锚定映射不可用（越界/重叠）时才退化：能原样映射就原样映射（同一分辨率切回来 100% 还原），
///    否则按“行分组”重排：每个分组占据独立的纵向带，组内顺序不变，
///    单行放不下时在同组的下一行继续，绝不与其他组交错。
///  - 新增图标不参与分组计算，只在占用冲突时被搬到空位，避免打乱既有布局。
/// </summary>
public static class LayoutPlanner
{
    private sealed class RowGroup
    {
        public int SavedRow;
        public int StartCol;
        public List<SavedItem> Items = new();
    }

    public static RestorePlan Plan(LayoutDocument layout, IReadOnlyList<DesktopItem> current, DesktopGeometry geom)
    {
        var plan = new RestorePlan
        {
            SpacingX = geom.SpacingX,
            SpacingY = geom.SpacingY,
            SavedCols = layout.Grid.Cols,
            SavedRows = layout.Grid.Rows,
        };

        if (!ResolveGrid(layout, geom, plan, out int originX, out int originY, out int cols, out int rows))
            return plan;

        // 2) 以稳定标识建立映射。索引不参与判定，索引只在本会话内使用。
        // Id 用 MatchKey 归一化：公共桌面/用户桌面视作同一位置，图标在两者间搬家不算增删。
        var currentById = new Dictionary<string, DesktopItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in current)
        {
            string key = DesktopId.MatchKey(item.Id);
            if (!currentById.ContainsKey(key)) currentById[key] = item;
        }
        var savedIds = new HashSet<string>(layout.Items.Select(i => DesktopId.MatchKey(i.Id)), StringComparer.OrdinalIgnoreCase);

        var present = new List<SavedItem>();
        foreach (var saved in layout.Items)
        {
            if (currentById.ContainsKey(DesktopId.MatchKey(saved.Id))) present.Add(saved);
            else plan.Missing.Add(saved);
        }
        foreach (var item in current)
        {
            if (!savedIds.Contains(DesktopId.MatchKey(item.Id))) plan.NewItems.Add(item);
        }

        // 3) 目标单元：优先按“边缘锚定”平移，装不下的再单独排。
        var targets = ResolveTargets(present, layout, cols, rows, plan);

        // 6) 生成像素坐标
        foreach (var s in present)
        {
            if (!targets.TryGetValue(s.Id, out var cell)) continue;
            var item = currentById[DesktopId.MatchKey(s.Id)];
            plan.Placements.Add(new PlannedPlacement
            {
                Item = item,
                CellX = cell.cx,
                CellY = cell.cy,
                X = originX + cell.cx * geom.SpacingX,
                Y = originY + cell.cy * geom.SpacingY,
            });
        }

        // 7) 新增图标：不参与分组，仅在被占用/越界时挪到空位，并放进同一批次避免互相挤压
        var occupied = new HashSet<(int, int)>(plan.Placements.Select(p => (p.CellX, p.CellY)));
        foreach (var item in plan.NewItems)
        {
            int cx = CellOf(item.Position.X, geom.SpacingX, originX);
            int cy = CellOf(item.Position.Y, geom.SpacingY, originY);
            bool ok = cx >= 0 && cx < cols && cy >= 0 && cy < rows && occupied.Add((cx, cy));
            if (ok) continue; // 位置本来就空着，不动它

            if (TryFindFreeCell(occupied, cols, rows, out int fx, out int fy))
            {
                occupied.Add((fx, fy));
                plan.Placements.Add(new PlannedPlacement
                {
                    Item = item,
                    CellX = fx,
                    CellY = fy,
                    X = originX + fx * geom.SpacingX,
                    Y = originY + fy * geom.SpacingY,
                    IsNewItem = true,
                });
            }
            else
            {
                plan.Warnings.Add($"新增图标「{item.DisplayName}」没有空位可放，保持原位");
            }
        }

        int total = present.Count + plan.NewItems.Count;
        if (total > cols * rows)
        {
            plan.HasCapacityProblem = true;
            plan.Warnings.Add($"当前网格最多容纳 {cols * rows} 个图标，桌面共有 {total} 个，将有 {total - cols * rows} 个无法放到目标位置");
        }

        return plan;
    }

    private static int ScaleOrigin(int savedOrigin, int savedSpacing, int currentSpacing)
    {
        if (savedSpacing <= 0) return 0;
        return (int)Math.Round(savedOrigin * (double)currentSpacing / savedSpacing);
    }

    /// <summary>
    /// 确定当前几何下的网格原点与行列数。
    /// GetSpacing 之外还需要“第一个单元的像素偏移”，实测中它随 DPI 变化，
    /// 所以优先用当前桌面实测的众数，失败时按比例缩放保存值。
    /// </summary>
    private static bool ResolveGrid(LayoutDocument layout, DesktopGeometry geom, RestorePlan plan,
                                    out int originX, out int originY, out int cols, out int rows)
    {
        originX = geom.OriginX >= 0 ? geom.OriginX : ScaleOrigin(layout.Grid.OriginX, layout.Grid.SpacingX, geom.SpacingX);
        originY = geom.OriginY >= 0 ? geom.OriginY : ScaleOrigin(layout.Grid.OriginY, layout.Grid.SpacingY, geom.SpacingY);
        originX = Math.Clamp(originX, 0, Math.Max(0, geom.SpacingX - 1));
        originY = Math.Clamp(originY, 0, Math.Max(0, geom.SpacingY - 1));

        cols = GeometryMath.Cols(geom.ViewWidth, geom.SpacingX, originX);
        rows = GeometryMath.Rows(geom.ViewHeight, geom.SpacingY, originY);

        plan.OriginX = originX;
        plan.OriginY = originY;
        plan.Cols = cols;
        plan.Rows = rows;

        if (cols <= 0 || rows <= 0)
        {
            plan.Warnings.Add($"当前桌面可用区域过小（{geom.ViewWidth}×{geom.ViewHeight}），无法计算网格");
            return false;
        }
        return true;
    }

    /// <summary>
    /// 求解每个待放置图标的目标单元，按优先级退化：
    ///   边缘锚定 → 全部放不下时退回原样/分带压缩 → 部分放不下时锚定保留 + 其余填空。
    /// </summary>
    private static Dictionary<string, (int cx, int cy)> ResolveTargets(List<SavedItem> present, LayoutDocument layout,
                                                                      int cols, int rows, RestorePlan plan)
    {
        // 基准网格直接取自基准文档（保存时必然写入有效值，不再为残缺旧文件留兜底）
        int savedCols = layout.Grid.Cols;
        int savedRows = layout.Grid.Rows;

        var targets = new Dictionary<string, (int cx, int cy)>(StringComparer.OrdinalIgnoreCase);
        var overflow = present.Count == 0
            ? new List<SavedItem>()
            : MapWithAnchors(present, savedCols, savedRows, cols, rows, targets, plan);

        if (present.Count > 0 && targets.Count == 0)
        {
            // 一个都放不下 → 退回原来的映射逻辑：能原样就原样，否则按行分组压缩
            overflow.Clear();
            bool allFit = present.All(s => s.CellX >= 0 && s.CellX < cols && s.CellY >= 0 && s.CellY < rows);
            bool unique = present.Select(s => (s.CellX, s.CellY)).Distinct().Count() == present.Count;

            if (allFit && unique)
            {
                foreach (var s in present) targets[s.Id] = (s.CellX, s.CellY);
            }
            else
            {
                plan.Adaptive = true;
                if (!allFit) plan.HasCapacityProblem = true;
                string why = !allFit
                    ? $"原始网格 {layout.Grid.Cols}×{layout.Grid.Rows} 在当前 {cols}×{rows} 下放不下"
                    : "保存的单元存在重复";
                plan.Warnings.Add(why);
                AssignAdaptive(present, cols, rows, targets, plan);
            }
        }
        else if (overflow.Count > 0)
        {
            // 部分分组装不下：已锚定的分组原地保留，剩下的按分组顺序填进剩余空位，
            // 这样"右边那一堆"不会因为别的分组放不下而被一起冲散。
            plan.Adaptive = true;
            plan.HasCapacityProblem = true;
            plan.Warnings.Add($"{overflow.Count} 个图标在当前网格下回不到原位，已按分组顺序排到空位");
            var seed = new bool[rows, cols];
            foreach (var c in targets.Values) seed[c.cy, c.cx] = true;
            AssignCompact(BuildRowGroups(overflow, cols), cols, rows, targets, seed);
        }

        return targets;
    }

    // ------------------------------------------------------------------
    // 边缘锚定
    //
    // 坐标以“单元坐标”保存，但单元坐标是绝对列号/行号，网格一变宽变窄，
    // 贴边的东西就不知道该往哪边跟。这里用“离哪条边更近”判定锚点：
    //   · 贴右（离右边缘 ≤ EdgeHugCells 且确实比离左边缘近）→ 整组随右边缘平移
    //   · 其余一律左对齐（含铺满整行的情况，位移为 0）
    //   · 纵向保守：只有整组贴住最后一行、上方还留白时才做底对齐
    // 判定粒度是“连成一片的图标簇”，不是行分组——同一行里可能既有左块又有右块。
    // ------------------------------------------------------------------

    /// <summary>离边缘不超过这么多格，就算“贴着这条边”。</summary>
    private const int EdgeHugCells = 2;

    private sealed class Cluster
    {
        public List<SavedItem> Items { get; } = new();
        public int MinX { get; private set; } = int.MaxValue;
        public int MaxX { get; private set; } = int.MinValue;
        public int MinY { get; private set; } = int.MaxValue;
        public int MaxY { get; private set; } = int.MinValue;

        public void Add(SavedItem s)
        {
            Items.Add(s);
            if (s.CellX < MinX) MinX = s.CellX;
            if (s.CellX > MaxX) MaxX = s.CellX;
            if (s.CellY < MinY) MinY = s.CellY;
            if (s.CellY > MaxY) MaxY = s.CellY;
        }
    }

    /// <summary>按上下左右相邻（共享边）聚成连通的图标簇。</summary>
    private static List<Cluster> BuildClusters(List<SavedItem> present)
    {
        var byCell = new Dictionary<(int, int), List<SavedItem>>();
        foreach (var s in present)
        {
            var key = (s.CellX, s.CellY);
            if (!byCell.TryGetValue(key, out var list)) byCell[key] = list = new List<SavedItem>();
            list.Add(s);
        }

        var clusters = new List<Cluster>();
        var visited = new HashSet<(int, int)>();
        var stack = new Stack<(int, int)>();

        foreach (var start in byCell.Keys)
        {
            if (!visited.Add(start)) continue;
            var cluster = new Cluster();
            stack.Clear();
            stack.Push(start);
            while (stack.Count > 0)
            {
                var cell = stack.Pop();
                foreach (var s in byCell[cell]) cluster.Add(s);
                // 四邻域：只认共享边，斜对角相连算两组
                var neighbours = new[]
                {
                    (cell.Item1 + 1, cell.Item2), (cell.Item1 - 1, cell.Item2),
                    (cell.Item1, cell.Item2 + 1), (cell.Item1, cell.Item2 - 1),
                };
                foreach (var next in neighbours)
                    if (byCell.ContainsKey(next) && visited.Add(next)) stack.Push(next);
            }
            clusters.Add(cluster);
        }
        return clusters;
    }

    /// <summary>
    /// 把保存的单元映射到当前网格：贴右的簇跟着右边缘平移，其余保持原列号。
    /// 纵向默认不动，只有整组装不下时才整组上移（绝不打散簇内关系）。
    /// 返回无法原地放置的图标（按簇整体投降，交给调用方重新排布）。
    /// </summary>
    private static List<SavedItem> MapWithAnchors(List<SavedItem> present, int savedCols, int savedRows,
                                                  int cols, int rows,
                                                  Dictionary<string, (int cx, int cy)> targets, RestorePlan plan)
    {
        var overflow = new List<SavedItem>();
        if (present.Count == 0) return overflow;
        if (savedCols <= 0 || savedRows <= 0) { overflow.AddRange(present); return overflow; }

        int colDelta = cols - savedCols;
        int shiftedRight = 0, shiftedUp = 0;
        var occupied = new HashSet<(int, int)>();

        // 按位置排序后再处理，保证同样的输入永远得到同样的结果
        foreach (var cluster in BuildClusters(present).OrderBy(c => c.MinY).ThenBy(c => c.MinX))
        {
            int rightGap = savedCols - 1 - cluster.MaxX;
            // 贴右必须是“真的比左边更近”，否则铺满整行的簇会被误判（它两边缺口都是 0）
            bool anchorRight = rightGap <= EdgeHugCells && rightGap < cluster.MinX;

            int dx = anchorRight ? colDelta : 0;
            if (anchorRight && cluster.MaxX + dx >= cols) dx = cols - 1 - cluster.MaxX;
            if (cluster.MinX + dx < 0) dx = -cluster.MinX;
            int dy = cluster.MaxY >= rows ? rows - 1 - cluster.MaxY : 0;

            bool fits = cluster.MinX + dx >= 0 && cluster.MaxX + dx < cols &&
                        cluster.MinY + dy >= 0 && cluster.MaxY + dy < rows;

            if (fits)
            {
                var cells = cluster.Items.Select(s => (s.CellX + dx, s.CellY + dy)).ToList();
                fits = cells.Distinct().Count() == cells.Count && !cells.Any(occupied.Contains);
                if (fits) foreach (var c in cells) occupied.Add(c);
            }

            if (!fits)
            {
                overflow.AddRange(cluster.Items);
                continue;
            }

            if (dx != 0) shiftedRight++;
            if (dy != 0) shiftedUp++;
            foreach (var s in cluster.Items) targets[s.Id] = (s.CellX + dx, s.CellY + dy);
        }

        if (shiftedRight > 0)
        {
            plan.Anchored = true;
            plan.AnchoredGroups = shiftedRight;
            plan.Notes.Add($"贴右边缘的 {shiftedRight} 组图标随边缘平移（网格 {savedCols}×{savedRows} → {cols}×{rows}）");
        }
        if (shiftedUp > 0)
            plan.Notes.Add($"有 {shiftedUp} 组图标因当前网格行数不足而整体上移");
        return overflow;
    }

    public static int CellOf(int pixel, int spacing, int origin)
    {
        if (spacing <= 0) return 0;
        return (int)Math.Round((pixel - origin) / (double)spacing);
    }

    // ------------------------------------------------------------------
    // 折算回基准
    //
    // 布局永远只有一份，坐标始终用“基准那套网格”表达。
    // 在别的分辨率下改动时，把“实际位置”与“基准映射过来的期望位置”之间的差值累加回基准：
    // 基准只记录“你到底想怎么摆”，而不是每个分辨率各存一份临时样子。
    // ------------------------------------------------------------------

    /// <summary>把整份布局的单元坐标映射到目标几何（与恢复时用的是同一套规则）。</summary>
    public static Dictionary<string, (int cx, int cy)> MapCells(LayoutDocument layout, DesktopGeometry geom)
    {
        var plan = new RestorePlan
        {
            SpacingX = geom.SpacingX,
            SpacingY = geom.SpacingY,
            SavedCols = layout.Grid.Cols,
            SavedRows = layout.Grid.Rows,
        };
        if (!ResolveGrid(layout, geom, plan, out _, out _, out int cols, out int rows))
            return new Dictionary<string, (int cx, int cy)>(StringComparer.OrdinalIgnoreCase);

        return ResolveTargets(layout.Items.ToList(), layout, cols, rows, plan);
    }

    /// <summary>
    /// 把“当前几何下的实况”折算回基准布局：
    /// 老图标 = 基准单元 + 相对期望位置的偏移；新增图标按反向锚定折算；删除的图标同步移除。
    /// 返回的文档仍然使用基准自己的几何与网格，因此基准不会被别的分辨率“改写”。
    /// </summary>
    public static LayoutDocument FoldChanges(LayoutDocument baseline, LayoutDocument current, DesktopGeometry geom)
    {
        int baseCols = baseline.Grid.Cols;
        int baseRows = baseline.Grid.Rows;
        if (baseCols <= 0 || baseRows <= 0) return baseline;

        var gridPlan = new RestorePlan { SpacingX = geom.SpacingX, SpacingY = geom.SpacingY };
        if (!ResolveGrid(baseline, geom, gridPlan, out _, out _, out int cols, out int rows))
            return baseline;

        var mapped = MapCells(baseline, geom);
        var baseById = new Dictionary<string, SavedItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in baseline.Items)
        {
            string key = DesktopId.MatchKey(s.Id);
            if (!baseById.ContainsKey(key)) baseById[key] = s;
        }
        // MapCells 的键也按 MatchKey 归一化，保证折算时能与基准对上
        var mappedByKey = new Dictionary<string, (int cx, int cy)>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in mapped)
            mappedByKey[DesktopId.MatchKey(kv.Key)] = kv.Value;

        var fold = new LayoutDocument
        {
            Version = baseline.Version,
            SavedAt = DateTimeOffset.Now,
            Display = baseline.Display,
            Grid = baseline.Grid,
        };

        var pending = new List<(SavedItem Item, int X, int Y, string CanonicalId)>();
        foreach (var cur in current.Items)
        {
            string key = DesktopId.MatchKey(cur.Id);
            if (baseById.TryGetValue(key, out var b))
            {
                // 没有期望位置（映射时被降级/丢弃）就保持基准原样，不能因为一次失败的恢复把图标删掉
                if (!mappedByKey.TryGetValue(key, out var exp)) { pending.Add((b, b.CellX, b.CellY, cur.Id)); continue; }
                pending.Add((b,
                    Math.Clamp(b.CellX + (cur.CellX - exp.cx), 0, baseCols - 1),
                    Math.Clamp(b.CellY + (cur.CellY - exp.cy), 0, baseRows - 1),
                    cur.Id));
            }
            else
            {
                var (bx, by) = FoldCell(cur.CellX, cur.CellY, cols, baseCols, baseRows);
                pending.Add((cur, bx, by, cur.Id));
            }
        }

        // 折算后可能撞在同一格（例如在窄屏下把两个图标摞在一起），按 Id 顺序就近挪开
        var taken = new HashSet<(int, int)>();
        foreach (var (item, x0, y0, canonicalId) in pending.OrderBy(p => p.Item.Id, StringComparer.OrdinalIgnoreCase))
        {
            var (x, y) = NearestFree(taken, x0, y0, baseCols, baseRows);
            if (x < 0) continue; // 基准网格已满，丢弃多出来的图标
            fold.Items.Add(new SavedItem
            {
                // 用当前真实 Id（规范化到用户桌面），让基准在图标搬家后自愈
                Id = DesktopId.Canonicalize(canonicalId),
                Name = item.Name,
                CellX = x,
                CellY = y,
                X = baseline.Grid.OriginX + x * baseline.Grid.SpacingX,
                Y = baseline.Grid.OriginY + y * baseline.Grid.SpacingY,
            });
        }
        return fold;
    }

    /// <summary>把当前几何下的单元坐标折算回基准网格：贴右的按右边缘对齐，其余保持列号。</summary>
    private static (int cx, int cy) FoldCell(int cx, int cy, int cols, int baseCols, int baseRows)
    {
        int rightGap = cols - 1 - cx;
        bool rightHug = rightGap <= EdgeHugCells && rightGap < cx;
        int bx = rightHug ? cx + (baseCols - cols) : cx;
        return (Math.Clamp(bx, 0, baseCols - 1), Math.Clamp(cy, 0, baseRows - 1));
    }

    /// <summary>占用则按曼哈顿距离找最近的空格；整个网格都满了返回 (-1,-1)。</summary>
    private static (int cx, int cy) NearestFree(HashSet<(int, int)> taken, int cx, int cy, int cols, int rows)
    {
        if (cx >= 0 && cx < cols && cy >= 0 && cy < rows && taken.Add((cx, cy))) return (cx, cy);

        int limit = Math.Max(cols, rows);
        for (int d = 1; d <= limit; d++)
        {
            for (int dy = -d; dy <= d; dy++)
            {
                int dx = d - Math.Abs(dy);
                foreach (int nx in dx == 0 ? new[] { cx } : new[] { cx - dx, cx + dx })
                {
                    int ny = cy + dy;
                    if (nx < 0 || nx >= cols || ny < 0 || ny >= rows) continue;
                    if (taken.Add((nx, ny))) return (nx, ny);
                }
            }
        }
        return (-1, -1);
    }

    /// <summary>
    /// 自适应排布，按优先级退化：
    ///  阶段 A（分带）：每个保存行独占纵向带，完全复刻“一行一类”。能放下就到此为止。
    ///  阶段 B（压缩）：行数不够时，按分组顺序逐行铺排，每组仍是连续块，组内顺序不变；
    ///                放不下的尾巴做一次全盘扫描填空。全程确定性，不会随机重排。
    /// </summary>
    private static void AssignAdaptive(List<SavedItem> present, int cols, int rows,
                                       Dictionary<string, (int cx, int cy)> targets, RestorePlan plan)
    {
        var groups = BuildRowGroups(present, cols);

        if (TryAssignBanded(groups, cols, rows, targets))
        {
            plan.Warnings.Add("已保持每个分组独占一行");
            return;
        }

        targets.Clear();
        int unplaced = AssignCompact(groups, cols, rows, targets, new bool[rows, cols]);
        plan.Warnings.Add($"行数不足以让 {groups.Count} 个分组各占一行，已按分组顺序压缩排布（组内顺序保持不变）");
        if (unplaced > 0)
            plan.Warnings.Add($"有 {unplaced} 个图标在当前网格容量下无法安排到目标位置");
    }

    /// <summary>把图标按保存的行分成“行分组”，组内按列排序。</summary>
    private static List<RowGroup> BuildRowGroups(IEnumerable<SavedItem> items, int cols)
    {
        return items
            .GroupBy(s => s.CellY)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var list = g.OrderBy(s => s.CellX).ToList();
                return new RowGroup
                {
                    SavedRow = g.Key,
                    StartCol = Math.Clamp(list.Min(s => s.CellX), 0, Math.Max(0, cols - 1)),
                    Items = list,
                };
            })
            .ToList();
    }

    /// <summary>阶段 A：每组一条独立纵向带。任何一组放不下就整体放弃，交给阶段 B。</summary>
    private static bool TryAssignBanded(List<RowGroup> groups, int cols, int rows,
                                        Dictionary<string, (int cx, int cy)> targets)
    {
        int nextFreeRow = 0;
        foreach (var group in groups)
        {
            if (group.SavedRow >= rows) return false;

            int startRow = Math.Max(group.SavedRow, nextFreeRow);
            if (startRow >= rows) return false;

            int row = startRow, col = group.StartCol;
            foreach (var item in group.Items)
            {
                if (col >= cols) { col = 0; row++; }
                if (row >= rows) return false; // 该组会越界，阶段 A 不可行
                targets[item.Id] = (col, row);
                col++;
            }
            nextFreeRow = row + 1;
        }
        return true;
    }

    /// <summary>阶段 B：按分组顺序铺排，组内连续；最后对剩余图标做一次全盘填空。</summary>
    private static int AssignCompact(List<RowGroup> groups, int cols, int rows,
                                     Dictionary<string, (int cx, int cy)> targets, bool[,] occupied)
    {
        int scanRow = 0, scanCol = 0;
        var unplaced = new List<SavedItem>();

        for (int gi = 0; gi < groups.Count; gi++)
        {
            var group = groups[gi];
            // 尽量让每个分组从新的一行开始，避免两组挤在同一行开头
            if (gi > 0 && scanCol != 0) { scanRow++; scanCol = 0; }

            foreach (var item in group.Items)
            {
                if (!SeekFree(ref scanRow, ref scanCol, occupied, cols, rows))
                {
                    unplaced.Add(item);
                    continue;
                }
                occupied[scanRow, scanCol] = true;
                targets[item.Id] = (scanCol, scanRow);
                scanCol++;
            }
        }

        // 全盘填空：把前面因越界而没排上的图标塞进剩余空格（确定性：行优先顺序）
        int stillUnplaced = 0;
        foreach (var item in unplaced)
        {
            int sr = 0, sc = 0;
            if (!SeekFree(ref sr, ref sc, occupied, cols, rows)) { stillUnplaced++; continue; }
            occupied[sr, sc] = true;
            targets[item.Id] = (sc, sr);
        }
        return stillUnplaced;
    }

    /// <summary>行优先寻找下一个空单元；扫到末尾后允许回绕一次，尽量不浪费空间。</summary>
    private static bool SeekFree(ref int row, ref int col, bool[,] occupied, int cols, int rows)
    {
        int total = rows * cols;
        for (int step = 0; step < total; step++)
        {
            if (row >= rows) { row = 0; col = 0; }
            if (col >= cols) { col = 0; row++; continue; }
            if (!occupied[row, col]) return true;
            col++;
        }
        return false;
    }

    /// <summary>为新增图标找空位：从网格末尾向前找，让新图标落在不起眼的角落，不干扰既有分组。</summary>
    private static bool TryFindFreeCell(HashSet<(int, int)> occupied, int cols, int rows, out int cx, out int cy)
    {
        for (int r = rows - 1; r >= 0; r--)
            for (int c = cols - 1; c >= 0; c--)
                if (!occupied.Contains((c, r))) { cx = c; cy = r; return true; }
        cx = cy = 0;
        return false;
    }
}
