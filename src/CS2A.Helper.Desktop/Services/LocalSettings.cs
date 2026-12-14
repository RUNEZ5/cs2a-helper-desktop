using System.IO;
using System.Text.Json;

namespace CS2A.Helper.Desktop.Services;

public sealed class ProfileAutomationSettings
{
    public bool FarmAutoClaim { get; set; }
    public bool FarmAutoSell { get; set; }
    public bool RafflesAutoJoin { get; set; }
    public int SpamIntervalSeconds { get; set; } = 5;
    public List<int> AutoRaffleIds { get; set; } = [];
}

public sealed class LocalSettings
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CS2A Helper");
    private static readonly string FilePath = Path.Combine(Folder, "settings.json");

    public bool FarmAutoClaim { get; set; }
    public bool FarmAutoSell { get; set; }
    public bool RafflesAutoJoin { get; set; }
    public List<int> AutoRaffleIds { get; set; } = [];
    public Dictionary<string, ProfileAutomationSettings> ProfileAutomation { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, long> RaffleEnabledAtUtc { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> RaffleTerminalRounds { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> RafflePendingRounds { get; set; } = new(StringComparer.Ordinal);\n    // Retry counters are persisted per profile, raffle and server round.\n    public Dictionary<string, int> RaffleAttemptCounts { get; set; } = new(StringComparer.Ordinal);
    public bool StartWithWindows { get; set; }
    public bool MinimizeToTray { get; set; }
    public bool NotificationsEnabled { get; set; } = true;
    public int PromoIntervalSeconds { get; set; } = 1;
    public int TelegramApiId { get; set; }
    public string TelegramPhone { get; set; } = "";
    public string TelegramMirror { get; set; } = "cs2a.run";
    public int TelegramScanDays { get; set; } = 7;
    public bool TelegramAutoMonitor { get; set; }
    public int SpamIntervalSeconds { get; set; } = 5;

    public static LocalSettings Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<LocalSettings>(File.ReadAllText(FilePath), Options) ?? new() : new(); }
        catch { return new(); }
    }

    public void Save()
    {
        lock (this)
        {
            Directory.CreateDirectory(Folder);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Options));
            File.Move(temp, FilePath, true);
        }
    }
}
