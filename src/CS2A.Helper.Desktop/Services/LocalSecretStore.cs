using System.Security.Cryptography;
using System.IO;
using System.Text;

namespace CS2A.Helper.Desktop.Services;

public static class LocalSecretStore
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CS2A Helper", "secrets");

    public static void Save(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        Directory.CreateDirectory(Folder);
        var path = PathFor(key);
        if (string.IsNullOrEmpty(value))
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, true);
    }

    public static string Load(string key)
    {
        try
        {
            var path = PathFor(key);
            if (!File.Exists(path)) return "";
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
        }
        catch { return ""; }
    }

    public static void Clear(string key) => Save(key, "");

    private static string PathFor(string key)
    {
        var safe = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(Folder, safe + ".dat");
    }
}
