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
    private readonly FarmService _farm;
    private readonly RaffleService _raffles;
    private readonly AppLogger _logger;
    private readonly SemaphoreSlim _raffleQueue = new(1, 1);
    private readonly object _sync = new();
    private CancellationTokenSource? _farmCts;
    private CancellationTokenSource? _raffleCts;
    private DateTimeOffset? _farmNext;
    private readonly Dictionary<int, DateTimeOffset> _raffleNext = new();

    public event Action<AutomationSnapshot>? StateChanged;

    public AutomationCoordinator(FarmService farm, RaffleService raffles, AppLogger logger)
    {
        _farm = farm;
        _raffles = raffles;
        _logger = logger;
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
        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            _farmCts = cts;
            _farmNext = NextMoscowThreeAm();
        }
        _logger.Write("farm", "Автоматизация включена · ежедневная проверка в 03:00 МСК", "ok");
        Publish();
        _ = FarmLoopAsync(jwtProvider, sellProvider, cts);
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
        StopRaffles();
        var selectedIds = raffleIds is null
            ? Catalog.Lotteries.Select(x => x.Id).ToHashSet()
            : raffleIds.ToHashSet();
        var selected = Catalog.Lotteries.Where(x => selectedIds.Contains(x.Id)).ToArray();
        if (selected.Length == 0) return;

        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            _raffleCts = cts;
            _raffleNext.Clear();
            var startAt = DateTimeOffset.UtcNow;
            for (var i = 0; i < selected.Length; i++)
                _raffleNext[selected[i].Id] = startAt.AddSeconds(i * 3);
        }
        _logger.Write("raffles", $"Автоучастие включено · запущено {selected.Length} расписаний", "ok");
        Publish();
        var tasks = selected.Select((item, index) =>
            RaffleLoopAsync(item, jwtProvider, TimeSpan.FromSeconds(index * 3), cts)).ToArray();
        _ = Task.WhenAll(tasks).ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
    }

    public void StopRaffles()
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            cts = _raffleCts;
            _raffleCts = null;
            _raffleNext.Clear();
        }
        cts?.Cancel();
        if (cts is not null) _logger.Write("raffles", "Автоучастие остановлено", "info");
        Publish();
    }

    private async Task FarmLoopAsync(Func<string?> jwtProvider, Func<bool> sellProvider, CancellationTokenSource source)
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

                var jwt = jwtProvider();
                if (string.IsNullOrWhiteSpace(jwt))
                {
                    _logger.Write("farm", "Плановая проверка пропущена: аккаунт не подключён", "warning");
                }
                else
                {
                    _logger.Write("farm", "Запущена плановая проверка ежедневного яйца", "info");
                    await _farm.ClaimOpenDailyEggAsync(jwt, sellProvider(), token);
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

    private async Task RaffleLoopAsync(Lottery lottery, Func<string?> jwtProvider, TimeSpan stagger, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            // Catch up immediately after enabling; stagger requests to avoid a burst.
            if (stagger > TimeSpan.Zero)
                await Task.Delay(stagger, token);

            while (!token.IsCancellationRequested)
            {
                var nextDelay = TimeSpan.FromMinutes(Math.Max(1, lottery.CycleMinutes));
                try
                {
                    var jwt = jwtProvider();
                    if (string.IsNullOrWhiteSpace(jwt))
                    {
                        _logger.Write("raffles", $"{lottery.Name}: запуск пропущен — аккаунт не подключён; повтор через 5 минут", "warning");
                        nextDelay = TimeSpan.FromMinutes(5);
                    }
                    else
                    {
                        await _raffleQueue.WaitAsync(token);
                        try
                        {
                            _logger.Write("raffles", $"Плановое участие: {lottery.Name}", "info");
                            var result = await _raffles.JoinAsync(lottery, jwt, token);
                            if (result.Retryable)
                                nextDelay = TimeSpan.FromMinutes(5);
                            await Task.Delay(TimeSpan.FromMilliseconds(500), token);
                        }
                        finally
                        {
                            _raffleQueue.Release();
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // A single transient failure must not permanently kill this raffle's schedule.
                    _logger.Write("raffles", $"{lottery.Name}: временный сбой, повтор через несколько минут: {ex.Message}", "bad");
                    nextDelay = TimeSpan.FromMinutes(Math.Min(5, Math.Max(1, lottery.CycleMinutes)));
                }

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
        catch (Exception ex)
        {
            _logger.Write("raffles", $"{lottery.Name}: ошибка планировщика: {ex.Message}", "bad");
        }
        finally
        {
            // A cancelled, older run must not erase the next run's schedule after a restart.
            lock (_sync)
            {
                if (ReferenceEquals(_raffleCts, source))
                    _raffleNext.Remove(lottery.Id);
            }
            Publish();
        }
    }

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
        StopRaffles();
    }
}
