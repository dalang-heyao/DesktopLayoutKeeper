using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopLayoutKeeper;

public sealed class DisplaySignature
{
    public int ViewWidth { get; set; }
    public int ViewHeight { get; set; }
    public int Dpi { get; set; }
    public int SpacingX { get; set; }
    public int SpacingY { get; set; }
    public string Monitors { get; set; } = "";

    public override string ToString() =>
        $"{ViewWidth}x{ViewHeight} @{(Dpi == 0 ? 100 : Dpi * 100 / 96)}% ({SpacingX}x{SpacingY})";
}

public sealed class GridInfo
{
    public int SpacingX { get; set; }
    public int SpacingY { get; set; }
    public int OriginX { get; set; }
    public int OriginY { get; set; }
    public int Cols { get; set; }
    public int Rows { get; set; }
    public bool SnapToGrid { get; set; }
}

public sealed class SavedItem
{
    /// <summary>稳定标识：真实项目为桌面绝对路径，虚拟项目为 ::{CLSID}。</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int CellX { get; set; }
    public int CellY { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
}

public sealed class LayoutDocument
{
    public int Version { get; set; } = 1;
    public DateTimeOffset SavedAt { get; set; }
    public DisplaySignature Display { get; set; } = new();
    public GridInfo Grid { get; set; } = new();
    public List<SavedItem> Items { get; set; } = new();

    [JsonIgnore]
    public int RowCount => Items.Count == 0 ? 0 : Items.Max(i => i.CellY) + 1;
}

/// <summary>保存来源：决定更新哪一份备份文件。</summary>
public enum SaveKind
{
    /// <summary>手动保存：只覆盖 manual 备份。</summary>
    Manual,
    /// <summary>自动保存：只覆盖 auto 备份。</summary>
    Auto,
}

public sealed class LayoutStore
{
    public string RootDirectory { get; }
    public string LayoutPath { get; }
    /// <summary>上次手动保存的布局快照，只被手动保存覆盖。</summary>
    public string ManualBackupPath { get; }
    /// <summary>上次自动保存的布局快照，每次自动保存都会更新。</summary>
    public string AutoBackupPath { get; }

    public LayoutStore()
    {
        RootDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DesktopLayoutKeeper");
        LayoutPath = Path.Combine(RootDirectory, "layout.json");
        ManualBackupPath = Path.Combine(RootDirectory, "layout.manual.bak");
        AutoBackupPath = Path.Combine(RootDirectory, "layout.auto.bak");
    }

    public string BackupPathFor(SaveKind kind) =>
        kind == SaveKind.Manual ? ManualBackupPath : AutoBackupPath;

    public bool HasBackup(SaveKind kind) => File.Exists(BackupPathFor(kind));

    /// <summary>读取指定来源的备份快照；不存在或损坏时返回 null 并给出原因。</summary>
    public LayoutDocument? LoadBackup(SaveKind kind, out string error)
    {
        error = "";
        string label = kind == SaveKind.Manual ? "手动备份" : "自动备份";
        var path = BackupPathFor(kind);
        if (!File.Exists(path)) { error = $"尚无{label}"; return null; }
        try
        {
            var doc = JsonSerializer.Deserialize<LayoutDocument>(File.ReadAllText(path), JsonOptions);
            if (doc == null || doc.Items == null) { error = $"{label}文件内容为空"; return null; }
            return doc;
        }
        catch (Exception ex)
        {
            error = $"读取{label}失败：{ex.Message}";
            return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public LayoutDocument? Load(out string error)
    {
        error = "";
        if (!File.Exists(LayoutPath)) return null;
        try
        {
            var json = File.ReadAllText(LayoutPath);
            var doc = JsonSerializer.Deserialize<LayoutDocument>(json, JsonOptions);
            if (doc == null || doc.Items == null) { error = $"布局文件 {Path.GetFileName(LayoutPath)} 内容为空"; return null; }
            return doc;
        }
        catch (Exception ex)
        {
            error = $"读取 {Path.GetFileName(LayoutPath)} 失败：{ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// 保存布局：写为当前基准，并按来源更新对应的备份快照。
    /// 手动保存只覆盖 manual 备份，自动保存只覆盖 auto 备份，两者互不影响。
    /// </summary>
    public void Save(LayoutDocument doc, SaveKind kind)
    {
        WriteCurrent(doc);
        WriteSnapshot(doc, kind);
    }

    /// <summary>把一份布局设为当前基准，不触碰手动/自动备份。</summary>
    public void Promote(LayoutDocument doc) => WriteCurrent(doc);

    /// <summary>原子写入：先写临时文件并落盘，再整体替换，避免中途崩溃留下半截 JSON。</summary>
    private void WriteCurrent(LayoutDocument doc)
    {
        Directory.CreateDirectory(RootDirectory);
        doc.SavedAt = DateTimeOffset.Now;

        string temp = LayoutPath + ".tmp";
        var json = JsonSerializer.Serialize(doc, JsonOptions);

        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(fs, new System.Text.UTF8Encoding(false)))
        {
            writer.Write(json);
            writer.Flush();
            fs.Flush(flushToDisk: true);
        }

        if (File.Exists(LayoutPath))
            File.Replace(temp, LayoutPath, null, ignoreMetadataErrors: true);
        else
            File.Move(temp, LayoutPath);
    }

    /// <summary>写入对应来源的备份快照；备份失败不影响主流程。</summary>
    private void WriteSnapshot(LayoutDocument doc, SaveKind kind)
    {
        try
        {
            string path = BackupPathFor(kind);
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(doc, JsonOptions), new System.Text.UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temp, path, null, ignoreMetadataErrors: true);
            else File.Move(temp, path);
        }
        catch { /* 备份快照失败不影响主流程 */ }
    }
}
