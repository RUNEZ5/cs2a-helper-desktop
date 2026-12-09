using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CS2A.Helper.Desktop.Services;

public static class ProfileSecretStore
{
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CS2A Helper", "accounts");

    public static void Save(string profileId, string name, string value)
    {
        Validate(profileId, name);
        var folder = Path.Combine(Root, profileId, "secrets");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name + ".dat");
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(value ?? ""),
            null, DataProtectionScope.CurrentUser);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, encrypted);
        File.Move(temp, path, true);
    }

    public static string Load(string profileId, string name)
    {
        Validate(profileId, name);
        var path = Path.Combine(Root, profileId, "secrets", name + ".dat");
        try
        {
            if (!File.Exists(path)) return "";
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException) { return ""; }
        catch (IOException) { return ""; }
    }

    private static void Validate(string profileId, string name)
    {
        if (string.IsNullOrWhiteSpace(profileId) || profileId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Некорректный идентификатор профиля.", nameof(profileId));
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Некорректное имя секрета.", nameof(name));
    }
}
