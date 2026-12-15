using System.Text;

namespace DesktopLayoutKeeper;

public static class Logger
{
    private static readonly object Gate = new();
    private const int MaxBufferLines = 150;   // 界面只需最近这些
    private const int RetentionDays = 7;      // 磁盘上只留一周

    private static readonly List<string> Buffer = new();
    private static string? _filePath;

    public static event Action<string>? MessageLogged;

    public static string LogDirectory { get; private set; } = "";

    public static void Initialize(string rootDirectory)
    {
        LogDirectory = Path.Combine(rootDirectory, "logs");
        try
        {
            Directory.CreateDirectory(LogDirectory);
            _filePath = Path.Combine(LogDirectory, $"dlk-{DateTime.Now:yyyyMMdd}.log");

            // 清理过期日志，避免长期使用后无限堆积
            var cutoff = DateTime.Now.AddDays(-RetentionDays);
            foreach (var old in Directory.GetFiles(LogDirectory, "dlk-*.log"))
            {
                try { if (File.GetLastWriteTime(old) < cutoff) File.Delete(old); } catch { }
            }
        }
        catch { _filePath = null; }
    }

    public static void Info(string message) => Write("INFO ", message);

    public static void Warn(string message) => Write("WARN ", message);

    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        string line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] {message}";
        lock (Gate)
        {
            Buffer.Add(line);
            if (Buffer.Count > MaxBufferLines) Buffer.RemoveRange(0, Buffer.Count - MaxBufferLines);

            if (_filePath != null)
            {
                try { File.AppendAllText(_filePath, line + Environment.NewLine, new UTF8Encoding(false)); }
                catch { /* 日志失败不影响主流程 */ }
            }
        }
        try { MessageLogged?.Invoke(line); } catch { }
    }

    public static string[] Snapshot()
    {
        lock (Gate) return Buffer.ToArray();
    }
}
