using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CS2A.Helper.Desktop.Services;

public static class CredentialStore
{
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CS2A Helper");
    private static readonly string FilePath = Path.Combine(Folder, "session.dat");
    public static void Save(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Токен пустой.", nameof(token));
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Folder);
        File.WriteAllBytes(FilePath, encrypted);
    }
    public static string? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser));
        }
        catch { return null; }
    }
    public static void Clear() { try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { } }
}
