using CS2A.Helper.Desktop.Models;

namespace CS2A.Helper.Desktop.Services;

public sealed record AutomationSnapshot(
    bool FarmActive,
    DateTimeOffset? FarmNextUtc,
    bool RafflesActive,
    DateTimeOffset? RafflesNextUtc,
    int RaffleSchedules);

public sealed class AutomationCoordinator : IDisposable
{
    private static readonly TimeSpan RolloverWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PollRetry = TimeSpan.FromSeconds(5);
    private readonly FarmService _farm;
    private readonly RaffleService _raffles;
    private readonly AppLogger _logger;
    private readonly LocalSettings _settings;
    private readonly SemaphoreSlim _raffleQueue = new(1, 1);
    private readonly object _sync = new();
    private CancellationTokenSource? _farmCts;
    private CancellationTokenSource? _raffleCts;
    private DateTimeOffset? _farmNext;
    private readonly Dictionary<int, DateTimeOffset> _raffleNext = new();
    private string? _raffleProfileId;

    public event Action<AutomationSnapshot>? StateChanged;

    public AutomationCoordinator(FarmService farm, RaffleService raffles, AppLogger logger, LocalSettings? settings = null)
    {
        _farm = farm;
        _raffles = raffles;
        _logger = logger;
        _settings = settings ?? LocalSettings.Load();
    }

    public AutomationSnapshot Snapshot
    {
        get
        {
            lock (_sync)
            {
                return new(
                    _farmCts is { IsCancellationRequested: false },
                    _farmNext,
                    _raffleCts is { IsCancellationRequested: false },
                    _raffleNext.Count == 0 ? null : _raffleNext.Values.Min(),
                    _raffleNext.Count);
            }
        }
    }

    public void StartFarm(Func<string?> jwtProvider, Func<bool> sellProvider)
    {
        StopFarm();
        var profileId = CredentialStore.GetActiveAccount()?.Id;
        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            _farmCts = cts;
            _farmNext = NextMoscowThreeAm();
        }
        _logger.Write("farm", "Автоматизация включена · ежедневная проверка в 03:00 МСК", "ok");
        Publish();
        _ = FarmLoopAsync(jwtProvider, sellProvider, cts, profileId);
    }

    public void StopFarm()
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            cts = _farmCts;
            _farmCts = null;
            _farmNext = null;
        }
        cts?.Cancel();
        if (cts is not null) _logger.Write("farm", "Автоматизация остановлена", "info");
        Publish();
    }

    public void StartRaffles(Func<string?> jwtProvider, IEnumerable<int>? raffleIds = null)
    {
        StopRaffles(clearEnableTimes: false);
        var selectedIds = raffleIds is null
            ? Catalog.Lotteries.Select(x => x.Id).ToHashSet()
            : raffleIds.ToHashSet();
        var selected = Catalog.Lotteries.Where(x => selectedIds.Contains(x.Id)).ToArray();
        if (selected.Length == 0) return;

        var profileId = CredentialStore.GetActiveAccount()?.Id ?? "default";
        var enabledNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_settings)
        {
            if (profileId != "default")
            {
                foreach (var lottery in Catalog.Lotteries)
                {
                    var staleKey = RaffleKey("default", lottery.Id);
                    _settings.RaffleEnabledAtUtc.Remove(staleKey);
                    _settings.RafflePendingRounds.Remove(staleKey);
                    _settings.RaffleTerminalRounds.Remove(staleKey);
                }
            }
            foreach (var lottery in Catalog.Lotteries)
            {
                var key = RaffleKey(profileId, lottery.Id);
                if (selectedIds.Contains(lottery.Id))
                {
                    if (!_settings.RaffleEnabledAtUtc.ContainsKey(key))
                        _settings.RaffleEnabledAtUtc[key] = enabledNow;
                }
                else
                {
                    _settings.RaffleEnabledAtUtc.Remove(key);
                    _settings.RafflePendingRounds.Remove(key);
                    _settings.RaffleTerminalRounds.Remove(key);
                }
            }
            _settings.Save();
        }

        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            _raffleCts = cts;
            _raffleProfileId = profileId;
            _raffleNext.Clear();
            for (var i = 0; i < selected.Length; i++)
            {
                var key = RaffleKey(profileId, selected[i].Id);
                var enabledAt = DateTimeOffset.FromUnixTimeMilliseconds(_settings.RaffleEnabledAtUtc[key]);
                _raffleNext[selected[i].Id] = enabledAt.AddMinutes(selected[i].CycleMinutes).Add(RolloverWait);
            }
        }
        _logger.Write("raffles", $"Автоучастие включено · {selected.Length} расписаний · профиль {profileId}", "ok");
        Publish();
        var tasks = selected.Select(item => RaffleLoopAsync(item, jwtProvider, profileId, cts)).ToArray();
        _ = Task.WhenAll(tasks).ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
    }

    public void StopRaffles() => StopRaffles(clearEnableTimes: true);

    private void StopRaffles(bool clearEnableTimes)
    {
        CancellationTokenSource? cts;
        string? profileId;
        lock (_sync)
        {
            cts = _raffleCts;
            _raffleCts = null;
            profileId = _raffleProfileId;
            _raffleProfileId = null;
            _raffleNext.Clear();
        }
        cts?.Cancel();
        if (clearEnableTimes && profileId is not null)
        {
            lock (_settings)
            {
                foreach (var lottery in Catalog.Lotteries)
                {
                    var key = RaffleKey(profileId, lottery.Id);
                    _settings.RaffleEnabledAtUtc.Remove(key);
                    _settings.RafflePendingRounds.Remove(key);
                    _settings.RaffleTerminalRounds.Remove(key);
                }
                _settings.Save();
            }
        }
        if (cts is not null) _logger.Write("raffles", "Автоучастие остановлено", "info");
        Publish();
    }

    private async Task FarmLoopAsync(Func<string?> jwtProvider, Func<bool> sellProvider, CancellationTokenSource source, string? profileId)
    {
        var token = source.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var next = NextMoscowThreeAm();
                lock (_sync) _farmNext = next;
                Publish();
                await Task.Delay(next - DateTimeOffset.UtcNow, token);

                var requestProfileId = profileId ?? CredentialStore.GetActiveAccount()?.Id;
                var jwt = string.IsNullOrWhiteSpace(requestProfileId) ? jwtProvider() : CredentialStore.LoadForProfile(requestProfileId);
                if (string.IsNullOrWhiteSpace(jwt))
                    _logger.Write("farm", "Плановая проверка пропущена: аккаунт не подключён", "warning");
                else
                {
                    token.ThrowIfCancellationRequested();
                    _logger.Write("farm", "Запущена плановая проверка ежедневного яйца", "info");
                    await _farm.ClaimOpenDailyEggAsync(jwt, sellProvider(), token, requestProfileId);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { _logger.Write("farm", $"Сбой планировщика: {ex.Message}", "bad"); }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_farmCts, source))
                {
                    _farmCts = null;
                    _farmNext = null;
                }
            }
            source.Dispose();
            Publish();
        }
    }

    private async Task RaffleLoopAsync(Lottery lottery, Func<string?> jwtProvider, string profileId, CancellationTokenSource source)
    {
        var token = source.Token;
        var key = RaffleKey(profileId, lottery.Id);
        try
        {
            while (!token.IsCancellationRequested)
            {
                var nextDelay = TimeSpan.FromMinutes(5);
                try
                {
                    var requestProfileId = profileId == "default" ? CredentialStore.GetActiveAccount()?.Id : profileId;
                    var jwt = string.IsNullOrWhiteSpace(requestProfileId) ? jwtProvider() : CredentialStore.LoadForProfile(requestProfileId);
                    if (string.IsNullOrWhiteSpace(jwt))
                    {
                        _logger.Write("raffles", $"{lottery.Name}: нет JWT профиля; повтор через 5 минут", "warning");
                    }
                    else
                    {
                        var round = await _raffles.GetRoundAsync(lottery.Id, jwt, token, requestProfileId);
                        token.ThrowIfCancellationRequested();
                        if (round is null)
                        {
                            _logger.Write("raffles", $"{lottery.Name}: сервер пока не сообщил текущий раунд", "warning");
                            nextDelay = PollRetry;
                        }
                        else
                        {
                            long enabledAtMs;
                            string? terminalRound;
                            string? pendingRound;
                            lock (_settings)
                            {
                                enabledAtMs = _settings.RaffleEnabledAtUtc.TryGetValue(key, out var savedAt)
                                    ? savedAt : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                if (!_settings.RaffleEnabledAtUtc.ContainsKey(key))
                                {
                                    _settings.RaffleEnabledAtUtc[key] = enabledAtMs;
                                    _settings.Save();
                                }
                                _settings.RaffleTerminalRounds.TryGetValue(key, out terminalRound);
                                _settings.RafflePendingRounds.TryGetValue(key, out pendingRound);
                            }
                            var dueAt = DateTimeOffset.FromUnixTimeMilliseconds(enabledAtMs)
                                .AddMinutes(lottery.CycleMinutes).Add(RolloverWait);

                            var retryPending = false;
                            if (pendingRound == round.Id)
                            {
                                retryPending = await TryJoinRoundAsync(lottery, jwt, round, key, requestProfileId, token);
                            }
                            else if (DateTimeOffset.UtcNow >= dueAt && round.StartAt >= dueAt && terminalRound != round.Id)
                            {
                                lock (_settings)
                                {
                                    _settings.RafflePendingRounds[key] = round.Id;
                                    _settings.Save();
                                }
                                retryPending = await TryJoinRoundAsync(lottery, jwt, round, key, profileId, token);
                            }

                            if (retryPending)
                            {
                                nextDelay = PollRetry;
                            }
                            else
                            {
                                var now = DateTimeOffset.UtcNow;
                                var rolloverAt = round.FinishAt.Add(RolloverWait);
                                nextDelay = now < rolloverAt ? rolloverAt - now : PollRetry;
                                if (now < dueAt && round.StartAt >= dueAt && dueAt < rolloverAt)
                                    nextDelay = dueAt - now;
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.Write("raffles", $"{lottery.Name}: ошибка состояния раунда — {ex.Message}; повтор через 5 секунд", "warning");
                    nextDelay = PollRetry;
                }

                if (nextDelay < TimeSpan.FromMilliseconds(250)) nextDelay = TimeSpan.FromMilliseconds(250);
                lock (_sync)
                {
                    if (ReferenceEquals(_raffleCts, source))
                        _raffleNext[lottery.Id] = DateTimeOffset.UtcNow.Add(nextDelay);
                }
                Publish();
                await Task.Delay(nextDelay, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { _logger.Write("raffles", $"{lottery.Name}: ошибка планировщика: {ex.Message}", "bad"); }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_raffleCts, source))
                    _raffleNext.Remove(lottery.Id);
            }
            Publish();
        }
    }

    private async Task<bool> TryJoinRoundAsync(Lottery lottery, string jwt, LotteryRound round, string key, string? profileId, CancellationToken token)
    {
        await _raffleQueue.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            _logger.Write("raffles", $"{lottery.Name}: отправка заявки для раунда {round.Id}", "info");
            var result = await _raffles.JoinAsync(lottery, jwt, token, profileId);
            if (result.Retryable) return true;

            lock (_settings)
            {
                _settings.RaffleTerminalRounds[key] = round.Id;
                _settings.RafflePendingRounds.Remove(key);
                _settings.Save();
            }
            if (!result.Success)
                _logger.Write("raffles", $"{lottery.Name}: раунд завершён без повторов — {result.Message}", "info");
            return false;
        }
        finally
        {
            _raffleQueue.Release();
        }
    }

    private static string RaffleKey(string profileId, int raffleId) => profileId + ":" + raffleId;

    private static DateTimeOffset NextMoscowThreeAm()
    {
        var mskNow = DateTimeOffset.UtcNow.AddHours(3);
        var target = new DateTime(mskNow.Year, mskNow.Month, mskNow.Day, 3, 0, 0, DateTimeKind.Unspecified);
        if (target <= mskNow.DateTime) target = target.AddDays(1);
        return new DateTimeOffset(target, TimeSpan.FromHours(3)).ToUniversalTime();
    }

    public static string Describe(DateTimeOffset? utc)
    {
        if (utc is null) return "Не запланировано";
        var msk = utc.Value.ToOffset(TimeSpan.FromHours(3));
        return $"Следующий запуск · {msk:dd.MM в HH:mm} МСК";
    }

    private void Publish() => StateChanged?.Invoke(Snapshot);

    public void Dispose()
    {
        StopFarm();
        StopRaffles(clearEnableTimes: false);
    }
}
