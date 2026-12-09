using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace CS2A.Helper.Desktop.Services;

public sealed class Cs2aApiClient : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(45) };
    public Cs2aApiClient() => _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

    public async Task<(HttpStatusCode Status, string Body)> PostAsync(string path, string jwt, object payload, string mirror, CancellationToken token = default)
    {
        var origin = new Uri($"https://{mirror.TrimEnd('/')}/");
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://onemails.net" + path);
        request.Headers.TryAddWithoutValidation("Authorization", $"JWT {jwt}");
        request.Headers.TryAddWithoutValidation("Origin", origin.GetLeftPart(UriPartial.Authority));
        request.Headers.Referrer = origin;
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, token);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(token));
    }
    public async Task<(HttpStatusCode Status, string Body)> GetAsync(string path, string jwt, CancellationToken token = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://onemails.net" + path);
        request.Headers.TryAddWithoutValidation("Authorization", $"JWT {jwt}");
        request.Headers.TryAddWithoutValidation("Origin", "https://cs2a.run");
        request.Headers.Referrer = new Uri("https://cs2a.run/");
        using var response = await _http.SendAsync(request, token);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(token));
    }

    public void Dispose() => _http.Dispose();
}
