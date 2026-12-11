using System.Net;
using System.Net.Http;
using System.Text.Json;
using CS2A.Helper.Desktop.Models;

namespace CS2A.Helper.Desktop.Services;

public sealed record LotteryRound(string Id, DateTimeOffset StartAt, DateTimeOffset FinishAt);

public sealed class RaffleService
{
    private readonly Cs2aApiClient _api;
    private readonly AppLogger _logger;

    public RaffleService(Cs2aApiClient api, AppLogger logger)
    {
        _api = api;
        _logger = logger;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, LotteryRound> _rounds = new();
    private readonly SemaphoreSlim _roundSync = new(1, 1);
    private DateTimeOffset _lastRoundFetchUtc = DateTimeOffset.MinValue;

    public LotteryRound? GetCachedRound(int lotteryId) =>
        _rounds.TryGetValue(lotteryId, out var round) ? round : null;

    public async Task<LotteryRound?> GetRoundAsync(int lotteryId, string jwt, CancellationToken token = default, string? profileId = null)
    {
        await _roundSync.WaitAsync(token);
        try
        {
            if (DateTimeOffset.UtcNow - _lastRoundFetchUtc < TimeSpan.FromSeconds(4))
                return GetCachedRound(lotteryId);

            var response = await _api.GetAsync("/lottery/state?mode=1", jwt, token, profileId);
            if ((int)response.Status is < 200 or > 299)
                throw new HttpRequestException($"Не удалось получить состояние розыгрышей: HTTP {(int)response.Status}.");
            using var document = JsonDocument.Parse(response.Body);
            var root = document.RootElement;
            var data = root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object
                ? inner : root;
            if (!data.TryGetProperty("categories", out var categories) || categories.ValueKind != JsonValueKind.Array)
                throw new JsonException("Сервер не вернул категории розыгрышей.");

            var seenIds = new HashSet<int>();
            foreach (var category in categories.EnumerateArray())
            {
                if (!category.TryGetProperty("lotteries", out var lotteries) || lotteries.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var lottery in lotteries.EnumerateArray())
                {
                    if (!lottery.TryGetProperty("id", out var idValue) || !idValue.TryGetInt32(out var id))
                        continue;
                    if (!lottery.TryGetProperty("round", out var roundValue) || roundValue.ValueKind != JsonValueKind.Object)
                        continue;
                    var roundId = roundValue.TryGetProperty("id", out var roundIdValue) ? roundIdValue.ToString() : "";
                    var start = ParseApiDate(roundValue, "startAt");
                    var finish = ParseApiDate(roundValue, "finishAt");
                    if (string.IsNullOrWhiteSpace(roundId) || start is null || finish is null) continue;
                    _rounds[id] = new LotteryRound(roundId, start.Value, finish.Value);
                    seenIds.Add(id);
                }
            }
            foreach (var cachedId in _rounds.Keys)
                if (!seenIds.Contains(cachedId)) _rounds.TryRemove(cachedId, out _);
            _lastRoundFetchUtc = DateTimeOffset.UtcNow;
            return GetCachedRound(lotteryId);
        }
        catch
        {
            _lastRoundFetchUtc = DateTimeOffset.UtcNow;
            throw;
        }
        finally { _roundSync.Release(); }
    }

    private static DateTimeOffset? ParseApiDate(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return null;
        return DateTimeOffset.TryParse(value.ToString(), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var parsed) ? parsed : null;
    }

    public async Task<(bool Success, string Message, bool Retryable)> JoinAsync(Lottery lottery, string jwt, CancellationToken token = default, string? profileId = null)
    {
        var status = HttpStatusCode.OK;
        try
        {
            var response = await _api.PostAsync("/lottery/join", jwt, new { lotteryId = lottery.Id }, "cs2a.run", token, profileId);
            status = response.Status;
            var body = response.Body;
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object
                ? inner : root;

            var error = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("error", out var errorValue)
                ? errorValue.ToString() : "";
            bool rejected = data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("success", out var successValue) && successValue.ValueKind == JsonValueKind.False;

            var conditionError = error == "CONDITION_ERROR";
            var message = conditionError
                ? "Условия розыгрыша ещё не выполнены."
                : rejected || !string.IsNullOrWhiteSpace(error)
                    ? $"Ошибка: {(string.IsNullOrWhiteSpace(error) ? $"HTTP {(int)status}" : error)}"
                    : (int)status is >= 200 and <= 399
                        ? "Заявка на участие отправлена."
                        : $"Ошибка HTTP {(int)status}.";

            var ok = (int)status is >= 200 and <= 399 && error != "CONDITION_ERROR" && status != HttpStatusCode.Forbidden && !rejected && string.IsNullOrWhiteSpace(error);
            var retryable = status == HttpStatusCode.RequestTimeout ||
                status == HttpStatusCode.TooManyRequests || (int)status >= 500;
            _logger.Write("raffles", $"{lottery.Name}: {message}", ok ? "ok" : (message.Contains("Условия", StringComparison.Ordinal) ? "info" : "bad"));
            return (ok, message, retryable);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            var message = "Истекло время ожидания ответа сервера.";
            _logger.Write("raffles", $"{lottery.Name}: {message}", "warning");
            return (false, message, true);
        }
        catch (HttpRequestException ex)
        {
            _logger.Write("raffles", $"{lottery.Name}: {ex.Message}", "warning");
            return (false, ex.Message, true);
        }
        catch (JsonException)
        {
            var message = "Сервер вернул ответ, который не удалось разобрать.";
            var retryable = status == HttpStatusCode.RequestTimeout ||
                status == HttpStatusCode.TooManyRequests || (int)status >= 500;
            _logger.Write("raffles", $"{lottery.Name}: {message}", retryable ? "warning" : "bad");
            return (false, message, retryable);
        }
        catch (Exception ex)
        {
            _logger.Write("raffles", $"{lottery.Name}: {ex.Message}", "bad");
            return (false, ex.Message, false);
        }
    }
}
