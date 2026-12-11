using System.Net;
using System.Text.Json;

namespace CS2A.Helper.Desktop.Services;

public sealed record FarmActionResult(bool Success, string Message);

public sealed class FarmService
{
    private readonly Cs2aApiClient _api;
    private readonly AppLogger _logger;

    public FarmService(Cs2aApiClient api, AppLogger logger)
    {
        _api = api;
        _logger = logger;
    }

    public async Task<FarmActionResult> ClaimOpenDailyEggAsync(string jwt, bool sellItem, CancellationToken token = default, string? profileId = null)
    {
        try
        {
            var stateResponse = await _api.GetAsync("/v1/farm/state", jwt, token, profileId);
            if (!IsSuccess(stateResponse.Status))
                return Fail($"Не удалось проверить ферму: HTTP {(int)stateResponse.Status}");

            using var stateDoc = JsonDocument.Parse(stateResponse.Body);
            var state = Unwrap(stateDoc.RootElement);
            if (!TryProperty(state, "dailyEgg", out var egg) || egg.ValueKind != JsonValueKind.Object)
            {
                var pending = ReadBool(state, "firstEggPending");
                return Fail(pending ? "Ожидается первое яйцо аккаунта." : "Сервер не сообщил о доступном ежедневном яйце.");
            }

            var status = ReadString(egg, "status").ToLowerInvariant();
            if (status != "ready")
            {
                var message = status switch
                {
                    "opened" => "Ежедневное яйцо уже открыто.",
                    "claimed" => "Яйцо уже забрано.",
                    "expired" => "Срок получения яйца истёк.",
                    _ => $"Яйцо пока недоступно (status: {status})."
                };
                _logger.Write("farm", message, "info");
                return new(false, message);
            }

            var tier = ReadInt(egg, "tier", -1);
            var boxId = ReadInt(egg, "boxId", 0);
            var slug = ReadString(egg, "slug");
            if (tier < 0 || boxId <= 0 || string.IsNullOrWhiteSpace(slug))
                return Fail("Сервер вернул неполные данные ежедневного яйца.");

            _logger.Write("farm", $"Найдено яйцо {slug} (уровень {tier}).", "ok");

            var claim = await _api.PostAsync("/v1/farm/eggs/daily/claim", jwt, new { tier }, "cs2a.run", token, profileId);
            var claimError = GetApiError(claim.Status, claim.Body);
            if (claimError is not null) return Fail($"Не удалось забрать яйцо: {claimError}");

            _logger.Write("farm", $"Яйцо {slug} забрано, открываю кейс.", "ok");
            var show = await _api.GetAsync($"/v1/box/{Uri.EscapeDataString(slug)}/show", jwt, token, profileId);
            if (!IsSuccess(show.Status))
                return Fail($"Яйцо забрано, но параметры кейса получить не удалось (HTTP {(int)show.Status}).");

            using var showDoc = JsonDocument.Parse(show.Body);
            var showData = Unwrap(showDoc.RootElement);
            var boxAmount = ReadInt(showData, "price", ReadInt(showData, "amount", ReadInt(showData, "boxAmount", 0)));

            var open = await _api.PostAsync("/v1/box/open", jwt,
                new { boxId, count = 1, duration = 5000, isFree = true, boxAmount }, "cs2a.run", token, profileId);
            var openError = GetApiError(open.Status, open.Body);
            if (openError is not null)
                return Fail($"Яйцо забрано, но кейс открыть не удалось: {openError}");

            using var openDoc = JsonDocument.Parse(open.Body);
            var openData = Unwrap(openDoc.RootElement);
            var won = FindWonItem(openData);
            var itemId = ReadInt(won, "userItemId", ReadInt(won, "id", 0));
            var itemName = ReadString(won, "name");
            if (string.IsNullOrWhiteSpace(itemName)) itemName = ReadString(won, "marketHashName");
            if (string.IsNullOrWhiteSpace(itemName)) itemName = ReadString(won, "localizationKey");

            _logger.Write("farm", $"Кейс открыт{(string.IsNullOrWhiteSpace(itemName) ? "." : $": {itemName}.")}", "ok");

            if (sellItem && itemId > 0)
            {
                var sale = await _api.PostAsync("/marketplace/exchange-items", jwt,
                    new { userItemIds = new[] { itemId }, wishItemIds = Array.Empty<int>() }, "cs2a.run", token, profileId);
                var saleError = GetApiError(sale.Status, sale.Body);
                if (saleError is null)
                {
                    _logger.Write("farm", "Полученный предмет продан.", "ok");
                    return new(true, $"Яйцо открыто{(string.IsNullOrWhiteSpace(itemName) ? "" : $": {itemName}")}. Предмет продан.");
                }

                _logger.Write("farm", $"Предмет не продан: {saleError}", "warning");
                return new(true, $"Яйцо открыто{(string.IsNullOrWhiteSpace(itemName) ? "" : $": {itemName}")}. Не удалось продать предмет: {saleError}");
            }

            if (sellItem && itemId <= 0)
                _logger.Write("farm", "Кейс открыт, но ID предмета не получен; автоматическая продажа пропущена.", "warning");

            return new(true, $"Яйцо открыто{(string.IsNullOrWhiteSpace(itemName) ? "" : $": {itemName}")}.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Write("farm", $"Ошибка фермы: {ex.Message}", "bad");
            return new(false, $"Ошибка фермы: {ex.Message}");
        }
    }

    private FarmActionResult Fail(string message)
    {
        _logger.Write("farm", message, "bad");
        return new(false, message);
    }

    private static bool IsSuccess(HttpStatusCode status) => (int)status is >= 200 and <= 299;

    private static JsonElement Unwrap(JsonElement root) =>
        TryProperty(root, "data", out var data) && data.ValueKind == JsonValueKind.Object ? data : root;

    private static JsonElement FindWonItem(JsonElement data)
    {
        if (TryProperty(data, "item", out var item)) return item;
        if (TryProperty(data, "skin", out var skin)) return skin;
        if (TryProperty(data, "items", out var items) && items.ValueKind == JsonValueKind.Array && items.GetArrayLength() > 0)
            return items[0];
        return default;
    }

    private static string? GetApiError(HttpStatusCode status, string body)
    {
        if (!IsSuccess(status)) return $"HTTP {(int)status}";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var data = Unwrap(root);
            var error = ReadString(data, "error");
            if (!string.IsNullOrWhiteSpace(error)) return error;
            if (TryProperty(root, "success", out var success) && success.ValueKind == JsonValueKind.False)
                return "сервер отклонил запрос";
            return null;
        }
        catch (JsonException) { return null; }
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value)) return true;
        value = default;
        return false;
    }

    private static string ReadString(JsonElement element, string name) =>
        TryProperty(element, name, out var value) ? value.ToString() : "";

    private static int ReadInt(JsonElement element, string name, int fallback = 0)
    {
        if (!TryProperty(element, name, out var value)) return fallback;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        return int.TryParse(value.ToString(), out var parsed) ? parsed : fallback;
    }

    private static bool ReadBool(JsonElement element, string name) =>
        TryProperty(element, name, out var value) && value.ValueKind == JsonValueKind.True;
}
