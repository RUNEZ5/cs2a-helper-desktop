using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace CS2A.Helper.Desktop.Services;

public sealed class GithubUpdater
{
    private const string Api = "https://api.github.com/repos/RUNEZ5/cs2a-helper-desktop/releases/latest";
    private static readonly HttpClient Client = CreateClient();
    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("CS2A-Helper-Updater/1.0");
        return c;
    }
    public async Task<(Version? Version, string? Url)> CheckAsync(CancellationToken token = default)
    {
        using var response = await Client.GetAsync(Api, token);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var tag = doc.RootElement.GetProperty("tag_name").GetString()?.TrimStart('v');
        if (!Version.TryParse(tag, out var latest)) return (null, null);
        foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            if (string.Equals(asset.GetProperty("name").GetString(), "CS2A-Helper-Desktop-Update.zip", StringComparison.OrdinalIgnoreCase))
                return (latest, asset.GetProperty("browser_download_url").GetString());
        return (latest, null);
    }
    public async Task<string> DownloadAsync(string url, CancellationToken token = default)
    {
        var path = Path.Combine(Path.GetTempPath(), "CS2A-Helper-Setup-" + Guid.NewGuid().ToString("N") + ".exe");
        using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = File.Create(path);
        await input.CopyToAsync(output, token);
        return path;
    }
}
