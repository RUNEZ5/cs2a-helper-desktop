using System.IO;
namespace CS2A.Helper.Desktop.Services;

public sealed record LogEntry(DateTimeOffset Timestamp, string Module, string Message, string Level);
public sealed class AppLogger
{
    private readonly object _sync = new();
    private readonly string _file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CS2A Helper", "logs.txt");
    public event EventHandler<LogEntry>? EntryAdded;
    public void Write(string module, string message, string level = "info")
    {
        var entry = new LogEntry(DateTimeOffset.Now, module, message, level);
        lock (_sync)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.AppendAllText(_file, $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss zzz}\\t{entry.Level.ToUpperInvariant()}\\t{entry.Module}\\t{entry.Message}{Environment.NewLine}");
        }
        EntryAdded?.Invoke(this, entry);
    }
    public IReadOnlyList<LogEntry> ReadRecent(string module, int limit = 30)
    {
        if (limit <= 0) return Array.Empty<LogEntry>();
        lock (_sync)
        {
            if (!File.Exists(_file)) return Array.Empty<LogEntry>();
            var entries = new List<LogEntry>();
            foreach (var line in File.ReadLines(_file))
            {
                var parts = line.Split(new[] { "\\t", "\\\\t" }, 4, StringSplitOptions.None);
                if (parts.Length != 4 ||
                    !parts[2].Equals(module, StringComparison.OrdinalIgnoreCase) ||
                    !DateTimeOffset.TryParse(parts[0], out var timestamp))
                    continue;
                entries.Add(new LogEntry(timestamp, parts[2], parts[3], parts[1].ToLowerInvariant()));
            }
            return entries.TakeLast(limit).ToArray();
        }
    }
    public string ReadAll() { lock (_sync) return File.Exists(_file) ? File.ReadAllText(_file) : string.Empty; }
    public void Clear() { lock (_sync) { Directory.CreateDirectory(Path.GetDirectoryName(_file)!); File.WriteAllText(_file, ""); } }
}
