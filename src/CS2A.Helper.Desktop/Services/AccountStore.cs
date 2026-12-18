using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CS2A.Helper.Desktop.Services;

public sealed record AccountProfile(string Id, string Username, DateTimeOffset AddedAt)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Username) ? "Аккаунт CS2A" : Username;
    [JsonIgnore] public string ProxyUrl { get; init; } = "";
    [JsonIgnore] public bool ProxyDecryptionFailed { get; init; }
    public string ProxyProtected { get; init; } = "";
    // Optional referral URL belongs to this profile and is persisted in accounts.json.
    public string ReferralUrl { get; init; } = "";
    public bool IsPending { get; init; }
}

public static class AccountStore
{
    private sealed class StoreState
    {
        public string ActiveAccountId { get; set; } = "";
        public List<AccountProfile> Accounts { get; set; } = [];
    }

    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CS2A Helper", "accounts");
    private static readonly string StatePath = Path.Combine(Folder, "accounts.json");
    private static readonly string TokensFolder = Path.Combine(Folder, "tokens");

    public static IReadOnlyList<AccountProfile> GetAccounts()
    {
        lock (Sync) return ReadState().Accounts.ToArray();
    }

    public static AccountProfile? GetActiveAccount()
    {
        lock (Sync)
        {
            var state = ReadState();
            return state.Accounts.FirstOrDefault(x => x.Id == state.ActiveAccountId);
        }
    }

    public static string? GetProxy(string accountId)
    {
        lock (Sync)
        {
            var account = ReadState().Accounts.FirstOrDefault(x => x.Id == accountId);
            if (account is null && accountId is not "default" and not "unlinked")
                throw new InvalidOperationException("Профиль удалён или недоступен. Запрос через него заблокирован.");
            if (account?.ProxyDecryptionFailed == true)
                throw new CryptographicException("Не удалось расшифровать сохранённый прокси. Повторно введи его в настройках профиля.");
            return account?.ProxyUrl;
        }
    }

    public static bool SetProxy(string accountId, string? proxyUrl)
    {
        lock (Sync)
        {
            var state = ReadState();
            var index = state.Accounts.FindIndex(x => x.Id == accountId);
            if (index < 0) return false;
            var value = (proxyUrl ?? "").Trim();
            var protectedValue = string.IsNullOrWhiteSpace(value)
                ? ""
                : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
            state.Accounts[index] = state.Accounts[index] with { ProxyUrl = value, ProxyProtected = protectedValue, ProxyDecryptionFailed = false };
            SaveState(state);
            return true;
        }
    }

    public static bool SetReferralUrl(string accountId, string? referralUrl)
    {
        lock (Sync)
        {
            var state = ReadState();
            var index = state.Accounts.FindIndex(x => x.Id == accountId);
            if (index < 0) return false;
            state.Accounts[index] = state.Accounts[index] with { ReferralUrl = (referralUrl ?? "").Trim() };
            SaveState(state);
            return true;
        }
    }

    public static string? LoadActiveToken()
    {
        lock (Sync)
        {
            var state = ReadState();
            return LoadTokenCore(state.ActiveAccountId);
        }
    }

    public static string? LoadToken(string accountId)
    {
        lock (Sync) return LoadTokenCore(accountId);
    }

    public static AccountProfile SaveToken(string token, string? username = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        lock (Sync)
        {
            Directory.CreateDirectory(TokensFolder);
            var state = ReadState();
            var normalizedName = username?.Trim() ?? "";
            var account = !string.IsNullOrWhiteSpace(normalizedName)
                ? state.Accounts.FirstOrDefault(x => string.Equals(x.Username, normalizedName, StringComparison.OrdinalIgnoreCase))
                : state.Accounts.FirstOrDefault(x => x.Id == state.ActiveAccountId);

            if (account is null && !string.IsNullOrWhiteSpace(state.ActiveAccountId))
            {
                var active = state.Accounts.FirstOrDefault(x => x.Id == state.ActiveAccountId);
                if (active is not null && string.IsNullOrWhiteSpace(LoadTokenCore(active.Id)))
                {
                    account = active with { Username = string.IsNullOrWhiteSpace(normalizedName) ? active.Username : normalizedName };
                    var activeIndex = state.Accounts.FindIndex(x => x.Id == active.Id);
                    state.Accounts[activeIndex] = account;
                }
            }

            if (account is null)
            {
                account = new AccountProfile(Guid.NewGuid().ToString("N"),
                    string.IsNullOrWhiteSpace(normalizedName) ? $"Аккаунт {state.Accounts.Count + 1}" : normalizedName,
                    DateTimeOffset.UtcNow);
                state.Accounts.Add(account);
            }
            else if (!string.IsNullOrWhiteSpace(normalizedName) && account.Username != normalizedName)
            {
                account = account with { Username = normalizedName };
                var index = state.Accounts.FindIndex(x => x.Id == account.Id);
                state.Accounts[index] = account;
            }

            var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser);
            WriteAtomic(TokenPath(account.Id), encrypted);
            state.ActiveAccountId = account.Id;
            SaveState(state);
            return account;
        }
    }

    public static AccountProfile? SaveTokenForAccount(string accountId, string token, string? username = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        lock (Sync)
        {
            var state = ReadState();
            var index = state.Accounts.FindIndex(x => x.Id == accountId);
            if (index < 0) return null;
            var account = state.Accounts[index];
            account = account with { IsPending = false };
            if (!string.IsNullOrWhiteSpace(username))
                account = account with { Username = username.Trim() };
            state.Accounts[index] = account;
            var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser);
            WriteAtomic(TokenPath(accountId), encrypted);
            SaveState(state);
            return account;
        }
    }

    // Creates a registration draft without changing the currently active account.
    public static AccountProfile CreatePendingAccount()
    {
        lock (Sync)
        {
            var state = ReadState();
            var account = new AccountProfile(Guid.NewGuid().ToString("N"),
                $"Новая регистрация {state.Accounts.Count + 1}", DateTimeOffset.UtcNow) { IsPending = true };
            state.Accounts.Add(account);
            SaveState(state);
            return account;
        }
    }

    public static AccountProfile CreateAccount()
    {
        lock (Sync)
        {
            var state = ReadState();
            var account = new AccountProfile(Guid.NewGuid().ToString("N"),
                $"Новый аккаунт {state.Accounts.Count + 1}", DateTimeOffset.UtcNow);
            state.Accounts.Add(account);
            state.ActiveAccountId = account.Id;
            SaveState(state);
            return account;
        }
    }

    public static bool SetActive(string accountId)
    {
        lock (Sync)
        {
            var state = ReadState();
            var account = state.Accounts.FirstOrDefault(x => x.Id == accountId);
            if (account is null || account.IsPending) return false;
            state.ActiveAccountId = accountId;
            SaveState(state);
            return true;
        }
    }

    public static bool Remove(string accountId)
    {
        lock (Sync)
        {
            var state = ReadState();
            var removed = state.Accounts.RemoveAll(x => x.Id == accountId) > 0;
            if (!removed) return false;
            var path = TokenPath(accountId);
            if (File.Exists(path)) File.Delete(path);
            if (state.ActiveAccountId == accountId)
                state.ActiveAccountId = state.Accounts.FirstOrDefault()?.Id ?? "";
            SaveState(state);
            return true;
        }
    }

    private static StoreState ReadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return new();
            var state = JsonSerializer.Deserialize<StoreState>(File.ReadAllText(StatePath), JsonOptions) ?? new();
            state.Accounts = state.Accounts.Select(account =>
            {
                try
                {
                    var proxy = string.IsNullOrWhiteSpace(account.ProxyProtected)
                        ? ""
                        : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(account.ProxyProtected), null, DataProtectionScope.CurrentUser));
                    return account with { ProxyUrl = proxy };
                }
                catch { return account with { ProxyUrl = "", ProxyDecryptionFailed = true }; }
            }).ToList();
            return state;
        }
        catch { return new(); }
    }

    private static void SaveState(StoreState state)
    {
        Directory.CreateDirectory(Folder);
        var json = JsonSerializer.Serialize(state, JsonOptions);
        WriteAtomic(StatePath, Encoding.UTF8.GetBytes(json));
    }

    private static string? LoadTokenCore(string accountId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(accountId)) return null;
            var path = TokenPath(accountId);
            if (!File.Exists(path)) return null;
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
        }
        catch { return null; }
    }

    private static string TokenPath(string accountId) => Path.Combine(TokensFolder, accountId + ".dat");

    private static void WriteAtomic(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, true);
    }
}
