using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CS2A.Helper.Desktop.Services;

public static class CredentialStore
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CS2A Helper");
    private static readonly string LegacyFilePath = Path.Combine(Folder, "session.dat");

    public static void Save(string token) => Save(token, null);

    public static void Save(string token, string? username)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Токен пустой.", nameof(token));
        AccountStore.SaveToken(token, username);
    }

    public static string? Load()
    {
        var active = AccountStore.LoadActiveToken();
        if (!string.IsNullOrWhiteSpace(active)) return active;

        // One-time migration from the previous single-account storage format.
        try
        {
            if (!File.Exists(LegacyFilePath)) return null;
            var token = Encoding.UTF8.GetString(ProtectedData.Unprotect(
                File.ReadAllBytes(LegacyFilePath), null, DataProtectionScope.CurrentUser));
            if (string.IsNullOrWhiteSpace(token)) return null;
            AccountStore.SaveToken(token, "Основной аккаунт");
            File.Delete(LegacyFilePath);
            return token;
        }
        catch { return null; }
    }

    public static string? LoadForProfile(string accountId) => AccountStore.LoadToken(accountId);
    public static AccountProfile? SaveForProfile(string accountId, string token, string? username = null) => AccountStore.SaveTokenForAccount(accountId, token, username);
    public static AccountProfile CreateAccount() => AccountStore.CreateAccount();
    public static IReadOnlyList<AccountProfile> GetAccounts() => AccountStore.GetAccounts();
    public static AccountProfile? GetActiveAccount() => AccountStore.GetActiveAccount();
    public static bool SetActive(string accountId) => AccountStore.SetActive(accountId);

    public static void Clear()
    {
        var active = AccountStore.GetActiveAccount();
        if (active is not null) AccountStore.Remove(active.Id);
    }
}
