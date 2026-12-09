using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CS2A.Helper.Desktop.Services;

public sealed record AccountProfile(string Id, string UserId, string Username, long CreatedAtUtc);

public static class AccountProfileStore
{
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CS2A Helper");
    private static readonly string AccountsFolder = Path.Combine(Root, "accounts");
    private static readonly string MetadataPath = Path.Combine(AccountsFolder, "profiles.json");
    private static readonly string ActivePath = Path.Combine(AccountsFolder, "active-profile");
    private static readonly string LegacyPath = Path.Combine(Root, "session.dat");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly object Sync = new();

    public static IReadOnlyList<AccountProfile> GetProfiles()
    {
        lock (Sync)
        {
            EnsureStorage();
            return ReadProfiles();
        }
    }

    public static AccountProfile EnsureActiveProfile()
    {
        lock (Sync)
        {
            EnsureStorage();
            var profiles = ReadProfiles();
            var activeId = ReadActiveId();
            var active = profiles.FirstOrDefault(x => x.Id == activeId);
            if (active is not null) return active;

            active = new AccountProfile(Guid.NewGuid().ToString("N"), "", "Основной аккаунт",
                DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            profiles.Add(active);
            WriteProfiles(profiles);
            WriteActiveId(active.Id);
            return active;
        }
    }

    public static AccountProfile CreateProfile(string? username = null, string? userId = null)
    {
        lock (Sync)
        {
            EnsureStorage();
            var profiles = ReadProfiles();
            var profile = new AccountProfile(Guid.NewGuid().ToString("N"),
                userId?.Trim() ?? "",
                string.IsNullOrWhiteSpace(username) ? $"Аккаунт {profiles.Count + 1}" : username.Trim(),
                DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            profiles.Add(profile);
            WriteProfiles(profiles);
            return profile;
        }
    }

    public static bool SetActiveProfile(string profileId)
    {
        lock (Sync)
        {
            EnsureStorage();
            if (!ReadProfiles().Any(x => x.Id == profileId)) return false;
            WriteActiveId(profileId);
            return true;
        }
    }

    public static string? LoadActiveToken()
    {
        var profile = EnsureActiveProfile();
        return LoadToken(profile.Id);
    }

    public static string? LoadToken(string profileId)
    {
        lock (Sync)
        {
            EnsureStorage();
            var path = TokenPath(profileId);
            try
            {
                if (!File.Exists(path)) return null;
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                    File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
            }
            catch (CryptographicException) { return null; }
            catch (IOException) { return null; }
        }
    }

    public static AccountProfile SaveActiveToken(string token, string? userId = null, string? username = null)
    {
        var profile = EnsureActiveProfile();
        return SaveToken(profile.Id, token, userId, username);
    }

    public static AccountProfile SaveToken(string profileId, string token, string? userId = null, string? username = null)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Токен пустой.", nameof(token));
        lock (Sync)
        {
            EnsureStorage();
            var profiles = ReadProfiles();
            var index = profiles.FindIndex(x => x.Id == profileId);
            if (index < 0) throw new InvalidOperationException("Профиль аккаунта не найден.");

            var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(token),
                null, DataProtectionScope.CurrentUser);
            WriteAtomic(TokenPath(profileId), encrypted);

            var current = profiles[index];
            var updated = current with
            {
                UserId = string.IsNullOrWhiteSpace(userId) ? current.UserId : userId.Trim(),
                Username = string.IsNullOrWhiteSpace(username) ? current.Username : username.Trim()
            };
            profiles[index] = updated;
            WriteProfiles(profiles);
            return updated;
        }
    }

    public static void UpdateProfile(string profileId, string? userId, string? username)
    {
        lock (Sync)
        {
            EnsureStorage();
            var profiles = ReadProfiles();
            var index = profiles.FindIndex(x => x.Id == profileId);
            if (index < 0) return;
            var current = profiles[index];
            profiles[index] = current with
            {
                UserId = string.IsNullOrWhiteSpace(userId) ? current.UserId : userId.Trim(),
                Username = string.IsNullOrWhiteSpace(username) ? current.Username : username.Trim()
            };
            WriteProfiles(profiles);
        }
    }

    public static void UpdateActiveProfile(string? userId, string? username)
    {
        lock (Sync)
        {
            EnsureStorage();
            var profiles = ReadProfiles();
            var activeId = ReadActiveId();
            var index = profiles.FindIndex(x => x.Id == activeId);
            if (index < 0) return;
            var current = profiles[index];
            profiles[index] = current with
            {
                UserId = string.IsNullOrWhiteSpace(userId) ? current.UserId : userId.Trim(),
                Username = string.IsNullOrWhiteSpace(username) ? current.Username : username.Trim()
            };
            WriteProfiles(profiles);
        }
    }

    public static void ClearActiveToken()
    {
        var profile = EnsureActiveProfile();
        lock (Sync)
        {
            var path = TokenPath(profile.Id);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    public static string GetActiveProfileId() => EnsureActiveProfile().Id;

    private static void EnsureStorage()
    {
        Directory.CreateDirectory(AccountsFolder);
        if (File.Exists(MetadataPath)) return;

        var profiles = new List<AccountProfile>();
        if (File.Exists(LegacyPath))
        {
            try
            {
                var token = Encoding.UTF8.GetString(ProtectedData.Unprotect(
                    File.ReadAllBytes(LegacyPath), null, DataProtectionScope.CurrentUser));
                if (!string.IsNullOrWhiteSpace(token))
                {
                    var profile = new AccountProfile(Guid.NewGuid().ToString("N"), "", "Основной аккаунт",
                        DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(token),
                        null, DataProtectionScope.CurrentUser);
                    WriteAtomic(TokenPath(profile.Id), encrypted);
                    profiles.Add(profile);
                    WriteActiveId(profile.Id);
                }
                File.Delete(LegacyPath);
            }
            catch (CryptographicException)
            {
                // Keep an unreadable legacy file for recovery; do not overwrite it.
            }
            catch (IOException) { }
        }
        WriteProfiles(profiles);
    }

    private static List<AccountProfile> ReadProfiles()
    {
        try
        {
            if (!File.Exists(MetadataPath)) return [];
            return JsonSerializer.Deserialize<List<AccountProfile>>(File.ReadAllText(MetadataPath), JsonOptions) ?? [];
        }
        catch (JsonException) { return []; }
        catch (IOException) { return []; }
    }

    private static void WriteProfiles(List<AccountProfile> profiles) =>
        WriteAtomic(MetadataPath, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(profiles, JsonOptions)));

    private static string ReadActiveId()
    {
        try { return File.Exists(ActivePath) ? File.ReadAllText(ActivePath).Trim() : ""; }
        catch (IOException) { return ""; }
    }

    private static void WriteActiveId(string id) =>
        WriteAtomic(ActivePath, Encoding.UTF8.GetBytes(id));

    private static string TokenPath(string id) => Path.Combine(AccountsFolder, id + ".dat");

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, true);
    }
}
