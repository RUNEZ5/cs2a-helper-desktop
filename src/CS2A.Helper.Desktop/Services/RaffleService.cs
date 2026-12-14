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

    private sealed class ProfileRoundState
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<int, LotteryRound> Rounds = new();
        public readonly SemaphoreSlim Sync = new(1, 1);
        public DateTimeOffset LastFetchUtc = DateTimeOffset.MinValue;
    }

    // Round IDs and server timestamps are account-specific.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ProfileRoundState> _profileRounds =
        new(StringComparer.Ordinal);

    private static string NormalizeProfileId(string? profileId) =>
        string.IsNullOrWhiteSpace(profileId) ? "default" : profileId;

    private ProfileRoundState GetProfileState(string? profileId) =>
        _profileRounds.GetOrAdd(NormalizeProfileId(profileId), _ => new ProfileRoundState());

    public LotteryRound? GetCachedRound(int lotteryId, string? profileId = null)
    {
        var state = GetProfileState(profileId);
        return state.Rounds.TryGetValue(lotteryId, out var round) ? round : null;
    }

    public async Task<LotteryRound?> GetRoundAsync(int lotteryId, string jwt, CancellationToken token = default, string? profileId = null)
    {
        var state = GetProfileState(profileId);
        await state.Sync.WaitAsync(token);
        try
        {
            if (DateTimeOffset.UtcNow - state.LastFetchUtc < TimeSpan.FromSeconds(4))
                return GetCachedRound(lotteryId, profileId);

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
                    state.Rounds[id] = new LotteryRound(roundId, start.Value, finish.Value);
                    seenIds.Add(id);
                }
            }
            foreach (var cachedId in state.Rounds.Keys)
                if (!seenIds.Contains(cachedId)) state.Rounds.TryRemove(cachedId, out _);
            state.LastFetchUtc = DateTimeOffset.UtcNow;
            return GetCachedRound(lotteryId, profileId);
        }
        catch
        {
            state.LastFetchUtc = DateTimeOffset.UtcNow;
            throw;
        }
        finally { state.Sync.Release(); }
    }

    private static DateTimeOffset? ParseApiDate(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return null;
        return DateTimeOffset.TryParse(value.ToString(), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var parsed) ? parsed : null;
    }

    public async Task<(bool Success, string Message, bool Retryable)> JoinAsync(
        Lottery lottery, string jwt, CancellationToken token = default, string? profileId = null)
    {
        var status = HttpStatusCode.OK;
        try
        {
            var response = await _api.PostAsync("/lottery/join", jwt, new { lotteryId = lottery.Id }, "cs2a.run", token, profileId);
            status = response.Status;

            if (status == HttpStatusCode.RequestTimeout ||
                status == HttpStatusCode.TooManyRequests || (int)status >= 500)
            {
                var message = $"Временная ошибка сервера: HTTP {(int)status}.";
                _logger.Write("raffles", $"{lottery.Name}: {message}", "warning");
                return (false, message, true);
            }

            if (status == HttpStatusCode.Unauthorized)
            {
                var message = "Авторизация истекла. Переподключите аккаунт.";
                _logger.Write("raffles", $"{lottery.Name}: {message}", "bad");
                return (false, message, false);
            }

            if (status == HttpStatusCode.Forbidden)
            {
                var conditionError = false;
                try
                {
                    using var forbiddenDoc = JsonDocument.Parse(response.Body);
                    var forbiddenRoot = forbiddenDoc.RootElement;
                    var forbiddenData = forbiddenRoot.ValueKind == JsonValueKind.Object &&
                        forbiddenRoot.TryGetProperty("data", out var forbiddenInner) &&
                        forbiddenInner.ValueKind == JsonValueKind.Object ? forbiddenInner : forbiddenRoot;
                    conditionError = ReadString(forbiddenData, "error") == "CONDITION_ERROR" ||
                        ReadString(forbiddenRoot, "error") == "CONDITION_ERROR";
                }
                catch (JsonException) { }

                var message = conditionError
                    ? "Условия розыгрыша ещё не выполнены (HTTP 403)."
                    : "Сервер отклонил участие (HTTP 403): доступ запрещён.";
                _logger.Write("raffles", $"{lottery.Name}: {message}", conditionError ? "info" : "bad");
                return (false, message, false);
            }

            if ((int)status is < 200 or > 299)
            {
                var message = $"Сервер отклонил участие: HTTP {(int)status}.";
                _logger.Write("raffles", $"{lottery.Name}: {message}", "bad");
                return (false, message, false);
            }

            if (string.IsNullOrWhiteSpace(response.Body))
            {
                var message = "Сервер вернул пустой ответ; участие не подтверждено.";
                _logger.Write("raffles", $"{lottery.Name}: {message}", "bad");
                return (false, message, false);
            }

            using var doc = JsonDocument.Parse(response.Body);
            var root = doc.RootElement;
            var data = root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object
                ? inner : root;

            var error = ReadString(data, "error");
            if (string.IsNullOrWhiteSpace(error)) error = ReadString(root, "error");

            if (error == "CONDITION_ERROR")
            {
                const string message = "Условия розыгрыша ещё не выполнены.";
                _logger.Write("raffles", $"{lottery.Name}: {message}", "info");
                return (false, message, false);
            }

            var rejected = IsExplicitFalse(data, "success") || IsExplicitFalse(root, "success");
            if (rejected || !string.IsNullOrWhiteSpace(error))
            {
                var message = $"Сервер отклонил участие: {(string.IsNullOrWhiteSpace(error) ? "success=false" : error)}.";
                _logger.Write("raffles", $"{lottery.Name}: {message}", "bad");
                return (false, message, false);
            }

            // Only a valid 2xx JSON response without an explicit server rejection is accepted.
            const string successMessage = "Участие подтверждено ответом сервера.";
            _logger.Write("raffles", $"{lottery.Name}: {successMessage}", "ok");
            return (true, successMessage, false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            const string message = "Истекло время ожидания ответа сервера.";
            _logger.Write("raffles", $"{lottery.Name}: {message}", "warning");
            return (false, message, true);
        }
        catch (HttpRequestException ex)
        {
            _logger.Write("raffles", $"{lottery.Name}: временная сетевая ошибка — {ex.Message}", "warning");
            return (false, ex.Message, true);
        }
        catch (JsonException)
        {
            const string message = "Сервер вернул некорректный JSON; участие не подтверждено.";
            _logger.Write("raffles", $"{lottery.Name}: {message}", "bad");
            return (false, message, false);
        }
        catch (Exception ex)
        {
            _logger.Write("raffles", $"{lottery.Name}: ошибка участия — {ex.Message}", "bad");
            return (false, ex.Message, false);
        }
    }

    private static string ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            ? value.ToString() : "";

    private static bool IsExplicitFalse(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.False;
}
