namespace CS2A.Helper.Desktop.Services;

public static class CredentialStore
{
    public static void Save(string token) => AccountProfileStore.SaveActiveToken(token);

    public static void Save(string token, string? userId, string? username) =>
        AccountProfileStore.SaveActiveToken(token, userId, username);

    public static AccountProfile Save(string profileId, string token, string? userId, string? username) =>
        AccountProfileStore.SaveToken(profileId, token, userId, username);

    public static string? Load() => AccountProfileStore.LoadActiveToken();

    public static void Clear() => AccountProfileStore.ClearActiveToken();

    public static IReadOnlyList<AccountProfile> GetProfiles() => AccountProfileStore.GetProfiles();

    public static AccountProfile CreateProfile(string? username = null, string? userId = null) =>
        AccountProfileStore.CreateProfile(username, userId);

    public static bool SetActiveProfile(string profileId) => AccountProfileStore.SetActiveProfile(profileId);

    public static AccountProfile GetActiveProfile() => AccountProfileStore.EnsureActiveProfile();

    public static void UpdateActiveProfile(string? userId, string? username) =>
        AccountProfileStore.UpdateActiveProfile(userId, username);

    public static void UpdateProfile(string profileId, string? userId, string? username) =>
        AccountProfileStore.UpdateProfile(profileId, userId, username);
}
