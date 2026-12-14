using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SubathonManager.Core;
using SubathonManager.Core.Enums;
using SubathonManager.Core.Events;
using SubathonManager.Core.Interfaces;
using SubathonManager.Core.Models;
using SubathonManager.Core.Objects;
using SubathonManager.Data;

// ReSharper disable NullableWarningSuppressionIsUsed

namespace SubathonManager.Services;

// We don't need one of these for Subathon updates, because those fire every second anyways

public class EventService : IDisposable, IAppService {
    private const int TotalsEveryEvents = 5;
    private readonly IConfig _config;
    private readonly CancellationTokenSource _cts = new();
    private readonly CurrencyService _currencyService;
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly Lock _lock = new();
    private readonly ILogger<EventService>? _logger;
    private readonly PriorityQueue<SubathonEvent, DateTime> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private int _eventsSinceTotals;
    private Task? _processingTask;
    private bool _totalsDirty;

    public EventService(IDbContextFactory<AppDbContext> factory, ILogger<EventService>? logger, IConfig config,
        CurrencyService currencyService) {
        _factory = factory;
        _logger = logger;
        _config = config;
        _currencyService = currencyService;
    }

    public Task StartAsync(CancellationToken ct = default) {
        SubathonEvents.SubathonEventCreated += AddSubathonEvent;
        SubathonEvents.SubathonEventCancelled += OnSubathonEventCancelled;
        _processingTask = Task.Run(LoopAsync, ct);
        _processingTask.ContinueWith(t =>
                _logger?.LogError("Event loop crashed: {AggregateException}", t.Exception),
            TaskContinuationOptions.OnlyOnFaulted);
        Task.Run(() => _currencyService.StartAsync(ct), ct);
        _logger?.LogInformation("EventService started");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct = default) {
        SubathonEvents.SubathonEventCreated -= AddSubathonEvent;
        SubathonEvents.SubathonEventCancelled -= OnSubathonEventCancelled;
        if (!_cts.IsCancellationRequested)
            _cts.Cancel();
        _signal.Release();
        if (_processingTask != null)
            await _processingTask;
    }

    [ExcludeFromCodeCoverage]
    public void Dispose() {
        if (!_cts.IsCancellationRequested)
            _cts.Cancel();
        _signal.Dispose();
        _cts.Dispose();
    }

    public List<string> ValidEventCurrencies() {
        return Task.Run(() => _currencyService.GetValidCurrenciesAsync()).Result;
    }


    [ExcludeFromCodeCoverage]
    public void ReInitCurrencyService() {
        Task.Run(() => _currencyService.StartAsync());
    }

    private void AddSubathonEvent(SubathonEvent subathonEvent) {
        lock (_lock) {
            _queue.Enqueue(subathonEvent, subathonEvent.EventTimestamp);
        }

        _signal.Release();
    }

    private async Task LoopAsync() {
        try {
            while (!_cts.Token.IsCancellationRequested) {
                await _signal.WaitAsync(_cts.Token);
                SubathonEvent? next = null;
                lock (_lock) {
                    if (_queue.TryDequeue(out SubathonEvent? item, out _)) next = item;
                }

                if (next == null) continue;
                try {
                    (bool wasEffective, bool dupeUneeded) = await ProcessSubathonEvent(next, true);
                    if (!dupeUneeded)
                        SubathonEvents.RaiseSubathonEventProcessed(next, wasEffective);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) {
                    _logger?.LogError(ex, "Failed to process {EventType} event {Id} from {Source}",
                        next.EventType, next.Id, next.Source);
                    ErrorMessageEvents.RaiseErrorEvent("ERROR", next.Source.ToString(),
                        $"Failed to process {next.EventType} event: {ex.Message}", DateTime.Now);
                }

                await FlushDeferredTotalsAsync();
            }
        }
        catch (OperationCanceledException ex) {
            _logger?.LogError($"Error in Event Loop: {ex.Message}", ex);
        }
    }

    private async Task FlushDeferredTotalsAsync() {
        bool queueEmpty;
        lock (_lock) {
            queueEmpty = _queue.Count == 0;
        }

        _eventsSinceTotals++;
        if (!queueEmpty && _eventsSinceTotals < TotalsEveryEvents) return;

        _eventsSinceTotals = 0;
        if (!_totalsDirty) return;

        _totalsDirty = false;
        try {
            await using AppDbContext db = await _factory.CreateDbContextAsync();
            await RaiseAllTotalsUpdatedAsync(db);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) {
            _logger?.LogError(ex, "Failed to recalculate subathon totals");
        }
    }

    // effective, dupe-was-processed. deferTotals leaves the totals recalc to the event loop
    public async Task<(bool, bool)> ProcessSubathonEvent(SubathonEvent ev, bool deferTotals = false) {
        await using AppDbContext db = await _factory.CreateDbContextAsync();
        SubathonData? subathon = await db.SubathonDatas.Include(s => s.Multiplier)
            .FirstOrDefaultAsync(s => s.IsActive);

        if (subathon == null) return (false, false);

        SubathonEvent? dupeCheck = await db.SubathonEvents.AsNoTracking().SingleOrDefaultAsync(s => s.Id == ev.Id
            && s.Source == ev.Source);
        if (dupeCheck is { ProcessedToSubathon: true }) return (false, true);

        SubathonGoalSet? goalSet = await db.SubathonGoalSets.Include(s => s.Goals).AsNoTracking()
            .FirstOrDefaultAsync(s => s.IsActive);

        double initialMoney = subathon!.GetRoundedMoneySumWithCents();
        long initialPoints = subathon?.Points ?? 0;
        if (goalSet?.Type == GoalsType.Money) initialPoints = (long)Math.Floor(initialMoney);

        if (subathon != null && ev.EventType == SubathonEventType.Command && ev.Command != SubathonCommandType.None) {
            (bool bool1, bool bool2, bool hasRun) = await HandleCommandEvent(ev, db, subathon, goalSet, initialPoints);
            if (hasRun) return (bool1, bool2);
        }

        bool processPointsIfLocked = _config.GetBool("App", "OtherValuesWhenLocked", true);
        if (subathon == null || (subathon.IsLocked && ev.EventType != SubathonEventType.TwitchHypeTrain &&
                                 !processPointsIfLocked)) // we only do math if it's unlocked, otherwise, only link
        {
            ev.ProcessedToSubathon = false;
            if (subathon != null) {
                ev.SubathonId = subathon.Id;
                ev.CurrentTime = (int)subathon.TimeRemaining().TotalSeconds;
                ev.CurrentPoints = subathon.Points;
            }

            try {
                db.Add(ev);
                await db.SaveChangesAsync();
            }
            catch (Exception ex) {
                _logger?.LogError(ex, "Error in Event Loop: {ExMessage}", ex.Message);
            }

            return (false, false);
        }

        ev.SubathonId = subathon.Id;
        ev.CurrentTime = (int)subathon.TimeRemaining().TotalSeconds;
        ev.CurrentPoints = subathon.Points;

        if (ev.EventType == SubathonEventType.TwitchHypeTrain) return await HandleHypeTrainEvent(ev, subathon, db);
        if (ev.EventType == SubathonEventType.ThroneCrowdGiftComplete || ev.EventType.IsEvent()) {
            ev.ProcessedToSubathon = true;
            db.Add(ev);
            await db.SaveChangesAsync();
            return (ev.ProcessedToSubathon, false);
        }

        ev.MultiplierSeconds = subathon.Multiplier.ApplyToSeconds ? subathon.Multiplier.Multiplier : 1;
        ev.MultiplierPoints = subathon.Multiplier.ApplyToPoints ? subathon.Multiplier.Multiplier : 1;
        ev.WasReversed = subathon.IsSubathonReversed();

        SubathonValue? subathonValue = null;
        if (ev.EventType != SubathonEventType.Command &&
            (ev.EventType != SubathonEventType.ExternalSub ||
             ev is { EventType: SubathonEventType.ExternalSub, SecondsValue: 0, PointsValue: 0 }) &&
            ev.EventType != SubathonEventType.DonationAdjustment) {
            subathonValue = await db.SubathonValues.FirstOrDefaultAsync(v =>
                v.EventType == ev.EventType &&
                ((ev.EventTypeMeta != null && v.Meta.ToLower() == ev.EventTypeMeta.ToLower()) ||
                 v.Meta.ToLower() == ev.Value.ToLower() ||
                 v.Meta == string.Empty));

            subathonValue ??= await db.SubathonValues.FirstOrDefaultAsync(v =>
                v.EventType == ev.EventType && v.Meta == "DEFAULT");

            if (subathonValue == null)
                return (false, false);
        }

        if (ev.EventType != SubathonEventType.Command &&
            (ev.EventType != SubathonEventType.ExternalSub ||
             ev is { EventType: SubathonEventType.ExternalSub, SecondsValue: 0, PointsValue: 0 }) &&
            ev.EventType != SubathonEventType.DonationAdjustment) {
            ///////////////////////////////////////////////////////////////
            ev.PointsValue = (int)Math.Floor(subathonValue!.Points);
            if (Utils.TryParseAmount(ev.Value, out double parsedValue)
                && ev.Currency != "viewers"
                && ev.Currency != "sub" && ev.Currency != "member" && ev.Currency != "order" // allow items from orders
                && !_currencyService.IsValidCurrency(ev.Currency)
                && !string.IsNullOrEmpty(ev.Value.Trim())) {
                ev.SecondsValue =
                    parsedValue * subathonValue.Seconds; // also handles tokens, but points overwritten later
                ev.PointsValue =
                    (int?)(parsedValue *
                           Math.Floor(subathonValue!
                               .Points)); // i went through 21k+ lines of changes to find this missing
            }
            else if (!string.IsNullOrEmpty(ev.Currency) &&
                     "sub,member,viewers,bits,beets,order".Split(",").Contains(ev.Currency.ToLower())) // flat orders 
            {
                ev.SecondsValue = subathonValue.Seconds;
            }
            else if (!string.IsNullOrEmpty(ev.Currency) && _currencyService.IsValidCurrency(ev.Currency)
                                                        && (ev.EventType.IsCurrencyDonation() ||
                                                            ev.EventType.IsOrder() ||
                                                            ev.EventType == SubathonEventType.PatreonPledge))
                // includes orders when parsed as money mode, and patreon pledges valued by amount
                // currency would be "member" if it was not added in currency mode
            {
                double rate = Task.Run(() =>
                    _currencyService.ConvertAsync(Utils.ParseAmount(ev.Value), ev.Currency)).Result;
                ev.SecondsValue = Math.Round(subathonValue.Seconds * rate, 2);
                ev.PointsValue = (int)Math.Floor(subathonValue!.Points * rate);
            }
            else {
                ev.SecondsValue = subathonValue.Seconds;
            }

            if (ev.EventType.IsRaid()) {
                // All raid types are always points per raid never viewer
                ev.PointsValue = (int)Math.Floor(subathonValue!.Points);
            }

            if (ev.EventType.IsCurrencyDonation() && (string.IsNullOrEmpty(ev.Currency) ||
                                                      !_currencyService.IsValidCurrency(ev.Currency))) {
                ev.PointsValue = 0;
                ev.SecondsValue = 0;
                ev.ProcessedToSubathon = false;
                if (string.IsNullOrEmpty(ev.Currency))
                    ev.Currency = "???";
            }

            if (ev.EventType.IsToken() && Utils.TryParseAmount(ev.Value, out double parsedBitsLikeValue))
                // seconds in sub value are stored as 0.12 so it is done above
                ev.PointsValue = (int)Math.Floor(parsedBitsLikeValue / 100 * subathonValue!.Points);
        }

        if (ev.EventType == SubathonEventType.DonationAdjustment) {
            ev.PointsValue = 0;
            ev.SecondsValue = 0;
        }

        if (ev.EventType == SubathonEventType.TwitchSub && ev.User != "SYSTEM") {
            DateTime cutoff = DateTime.Now.AddDays(-3);
            // find if same tier, user, and is processed in last 3d, if so, return. Will be diff id's.
            // we check this late in case they co-processed
            bool dupeTwitchSub = await db.SubathonEvents.AnyAsync(s =>
                s.Source == ev.Source && s.User == ev.User
                                      && s.Value == ev.Value
                                      && s.EventType == ev.EventType && s.ProcessedToSubathon
                                      && s.SubathonId == subathon.Id
                                      && s.EventTimestamp > cutoff);
            if (dupeTwitchSub) return (false, true);
        }

        if (ev.EventType.IsFollow() && ev.User != "SYSTEM") {
            bool dupeFollowType = await db.SubathonEvents.AnyAsync(s =>
                s.Source == ev.Source && s.User == ev.User
                                      && s.EventType == ev.EventType
                                      && s.ProcessedToSubathon
                                      && s.SubathonId == subathon.Id);
            if (dupeFollowType) return (false, true);
        }

        var affected = 0;
        if (processPointsIfLocked && subathon.IsLocked) ev.SecondsValue = 0;
        if (ev.SecondsValue != 0) {
            if (ev.WasReversed)
                affected += await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET MillisecondsCumulative = MillisecondsCumulative - {0} WHERE IsActive = 1 AND IsLocked = 0 AND Id = {1}",
                    (long)TimeSpan.FromSeconds(ev.GetFinalSecondsValueRaw()).TotalMilliseconds, subathon.Id);
            else
                affected += await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET MillisecondsCumulative = MillisecondsCumulative + {0} WHERE IsActive = 1 AND IsLocked = 0 AND Id = {1}",
                    (long)TimeSpan.FromSeconds(ev.GetFinalSecondsValueRaw()).TotalMilliseconds, subathon.Id);
        }

        if (ev.PointsValue != 0) {
            var lockVal = 0;
            if (subathon.IsLocked && processPointsIfLocked) lockVal = 1;
            affected += await db.Database.ExecuteSqlRawAsync(
                "UPDATE SubathonDatas SET Points = Points + {0} WHERE IsActive = 1 AND IsLocked = {2} AND Id = {1}",
                (int)ev.GetFinalPointsValue(), subathon.Id, lockVal);
        }

        if (ev is { PointsValue: 0, SecondsValue: 0 } && ev.Currency != "???") ev.ProcessedToSubathon = true;

        if (ev.EventType.IsCurrencyDonation() && !_currencyService.IsValidCurrency(ev.Currency)) {
            ev.ProcessedToSubathon = false;
            var msg = $"{ev.EventType} invalid currency donated. Amt: [{ev.Value}] Currency: [{ev.Currency}]";
            // discord push error donation
            ErrorMessageEvents.RaiseErrorEvent("WARN", ev.Source.ToString(), msg, ev.EventTimestamp);
            _logger?.LogWarning(msg);
        }

        if (affected > 0 || ev.EventType == SubathonEventType.DonationAdjustment ||
            (processPointsIfLocked && subathon.IsLocked && ev.EventType.IsCurrencyDonation() &&
             _currencyService.IsValidCurrency(ev.Currency)) ||
            (Utils.IsCommissionAsDonation(_config, ev)
             && !string.IsNullOrWhiteSpace(ev.SecondaryValue) && ev.SecondaryValue.Contains('|'))) {
            ev.ProcessedToSubathon = true;
            (bool asDono, double modifier) = Utils.GetAltCurrencyUseAsDonation(_config, ev.EventType);

            var lockVal = 0;
            if (subathon.IsLocked && processPointsIfLocked) lockVal = 1;

            if (Utils.IsCommissionAsDonation(_config, ev)
                && !string.IsNullOrWhiteSpace(ev.SecondaryValue) && ev.SecondaryValue.Contains('|')) {
                string value = ev.SecondaryValue.Split('|')[0];
                string currency = ev.SecondaryValue.Split('|')[1];
                if (_currencyService.IsValidCurrency(currency)) {
                    double added = await _currencyService.ConvertAsync(Utils.ParseAmount(value), currency,
                        _config.Get("Currency", "Primary", "USD"));
                    affected += await db.Database.ExecuteSqlRawAsync(
                        "UPDATE SubathonDatas SET MoneySum = MoneySum + {0} WHERE IsActive = 1 AND IsLocked = {2} AND Id = {1}",
                        added, subathon.Id, lockVal);
                }
            }
            else if (ev.EventType.IsCurrencyDonation() && ev.Currency != "???" &&
                     _currencyService.IsValidCurrency(ev.Currency) && !string.IsNullOrWhiteSpace(ev.Currency)) {
                string value = ev.Value;
                double added = await _currencyService.ConvertAsync(Utils.ParseAmount(value), ev.Currency,
                    _config.Get("Currency", "Primary", "USD"));

                affected += await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET MoneySum = MoneySum + {0} WHERE IsActive = 1 AND IsLocked = {2} AND Id = {1}",
                    added, subathon.Id, lockVal);
            }
            else if (asDono) {
                double added = await _currencyService.ConvertAsync(Utils.ParseAmount(ev.Value) * modifier / 100, "USD",
                    _config.Get("Currency", "Primary", "USD"));
                affected += await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET MoneySum = MoneySum + {0} WHERE IsActive = 1 AND IsLocked = {2} AND Id = {1}",
                    added, subathon.Id, lockVal);
            }

            await db.Entry(subathon.Multiplier).ReloadAsync();
            await db.Entry(subathon).ReloadAsync();

            long pts = subathon.Points;
            if (goalSet?.Type == GoalsType.Money) pts = subathon.GetRoundedMoneySum();
            await CheckForGoalChange(db, pts, initialPoints);
            db.Entry(subathon).State = EntityState.Detached;
            db.Entry(subathon.Multiplier).State = EntityState.Detached;
            SubathonEvents.RaiseSubathonDataUpdate(subathon, DateTime.Now);
        }

        if (dupeCheck != null)
            db.Update(ev);
        else
            db.Add(ev);

        await db.SaveChangesAsync();

        db.Entry(subathon).State = EntityState.Detached;

        if (affected > 0 || ev.ProcessedToSubathon) {
            if (deferTotals)
                _totalsDirty = true;
            else
                await RaiseAllTotalsUpdatedAsync(db);
        }

        return (affected > 0 || ev.ProcessedToSubathon, false);
    }

    private async Task<(bool, bool)> HandleHypeTrainEvent(SubathonEvent ev, SubathonData subathon, AppDbContext db) {
        if (_config.GetBool("Twitch", "HypeTrainMultiplier.Enabled") &&
            (!subathon.Multiplier.IsRunning() || subathon.Multiplier.FromHypeTrain)) {
            if (ev.Value is "start" or "progress") {
                TimeSpan? duration = null;
                bool applyPts = _config.GetBool("Twitch", "HypeTrainMultiplier.Points");
                bool applyTime = _config.GetBool("Twitch", "HypeTrainMultiplier.Time");
                Utils.TryParseAmount(_config.Get("Twitch", "HypeTrainMultiplier.Multiplier", "1"),
                    out double parsedAmt);
                if (!(subathon.Multiplier.IsRunning()
                      && !parsedAmt.Equals(1)
                      && (applyPts
                          || applyTime)))
                    if (applyTime || applyPts) {
                        ev.Value = $"start | x{parsedAmt}" + (applyPts ? " Points" : "") +
                                   (applyTime ? " Time" : "");

                        await db.Database.ExecuteSqlRawAsync(
                            "UPDATE MultiplierDatas SET Multiplier = {0}, Duration = {1}, Started = {2}, ApplyToSeconds = {3}, ApplyToPoints = {4}, FromHypeTrain = {6} WHERE SubathonId = {5}",
                            parsedAmt, duration!, DateTime.Now, applyTime, applyPts, subathon.Id, true);
                    }
            }
            else if (ev.Value == "end" && subathon.Multiplier.FromHypeTrain && subathon.Multiplier.IsRunning()) {
                // do multiplier end 
                await db.Database.ExecuteSqlRawAsync(
                    "UPDATE MultiplierDatas SET Multiplier = 1, Duration = null, ApplyToSeconds = {1}, ApplyToPoints = {2}, FromHypeTrain = {3} WHERE  SubathonId = {0}",
                    subathon.Id, false, false, false);
                await db.Entry(subathon.Multiplier).ReloadAsync();
                await db.Entry(subathon).ReloadAsync();
                db.Entry(subathon).State = EntityState.Detached;
                db.Entry(subathon.Multiplier).State = EntityState.Detached;
                SubathonEvents.RaiseSubathonDataUpdate(subathon, DateTime.Now);
            }
        }

        ev.ProcessedToSubathon = true;
        db.Add(ev);
        await db.SaveChangesAsync();
        return (ev.ProcessedToSubathon, false);
    }

    private async Task<(bool, bool, bool)> HandleCommandEvent(SubathonEvent ev, AppDbContext db, SubathonData subathon,
        SubathonGoalSet? goalSet, long initialPoints) {
        // we allow commands to add even if locked
        var ranCmd = int.MinValue;
        switch (ev.Command) {
            case SubathonCommandType.SetSpins:
                if (ev.Amount < 0) return (false, false, true);
                await StateValueHelper.SetAsync(_factory, StateKeys.WheelSpinsOwed, ev.Amount);
                WheelEvents.RaiseSpinsOwedUpdateFromEvent(ev.Amount);
                break;
            case SubathonCommandType.AddSpins:
                if (ev.Amount < 1) return (false, false, true);
                WheelEvents.RaiseSpinsOwedUpdateFromEvent(
                    await StateValueHelper.AddIntAsync(_factory, StateKeys.WheelSpinsOwed, ev.Amount));
                break;
            case SubathonCommandType.SubtractSpins:
                if (ev.Amount < 1) return (false, false, true);
                WheelEvents.RaiseSpinsOwedUpdateFromEvent(
                    await StateValueHelper.AddIntAsync(_factory, StateKeys.WheelSpinsOwed, -ev.Amount));
                break;
            case SubathonCommandType.SpinWheel:
                WheelEvents.RaiseWheelSpinRequested();
                break;
            case SubathonCommandType.RunAction:
                ActionEvents.RaiseCustomActionRunRequested(ev);
                break;
            case SubathonCommandType.AddMoney:
                ev.EventType = SubathonEventType.DonationAdjustment;
                break;
            case SubathonCommandType.SubtractMoney:
                ev.EventType = SubathonEventType.DonationAdjustment;
                Utils.TryParseAmount(ev.Value, out double moneyVal);
                if (moneyVal > 0) moneyVal *= -1;
                ev.Value = moneyVal.ToString("F2", CultureInfo.InvariantCulture);
                break;
            case SubathonCommandType.SetPoints:
                if (ev.PointsValue < 0) return (false, false, true);
                ranCmd = await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET Points = {1} WHERE IsActive = 1 AND Id = {0}",
                    subathon.Id, ev.PointsValue!);
                break;
            case SubathonCommandType.AddPoints:
                if (ev.PointsValue < 1) return (false, false, true);
                ranCmd = await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET Points = Points + {1} WHERE IsActive = 1 AND Id = {0}",
                    subathon.Id, ev.PointsValue!);
                break;
            case SubathonCommandType.SubtractPoints:
                if (ev.PointsValue < 1) return (false, false, true);
                ranCmd = await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET Points = Points - {1} WHERE IsActive = 1 AND Id = {0}",
                    subathon.Id, ev.PointsValue!);
                break;
            case SubathonCommandType.SetTime:
                if (subathon.IsSubathonReversed())
                    ranCmd = await db.Database.ExecuteSqlRawAsync(
                        "UPDATE SubathonDatas SET MillisecondsElapsed = {1} - MillisecondsCumulative WHERE IsActive = 1 AND Id = {0}",
                        subathon.Id, ev.SecondsValue! * 1000);
                else
                    ranCmd = await db.Database.ExecuteSqlRawAsync(
                        "UPDATE SubathonDatas SET MillisecondsCumulative = MillisecondsElapsed + {1} WHERE IsActive = 1 AND Id = {0}",
                        subathon.Id, ev.SecondsValue! * 1000);

                if (subathon.HasTimeCap() &&
                    subathon.MillisecondsElapsed + ev.SecondsValue! * 1000 > subathon.CapMilliseconds)
                    _logger?.LogWarning(
                        "Set Time goes past the max time cap, timer will show the capped time. Adjust the cap manually if this is not desired.");

                break;
            case SubathonCommandType.AddTime:
                ranCmd = await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET MillisecondsCumulative = MillisecondsCumulative + {1} WHERE IsActive = 1 AND Id = {0}",
                    subathon.Id, ev.SecondsValue! * 1000);
                break;
            case SubathonCommandType.SubtractTime:
                ranCmd = await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET MillisecondsCumulative = MillisecondsCumulative - {1} WHERE IsActive = 1 AND Id = {0}",
                    subathon.Id, ev.SecondsValue! * 1000);
                break;
            case SubathonCommandType.Unlock:
                ranCmd = await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET IsLocked = 0 WHERE IsActive = 1 AND Id = {0}",
                    subathon.Id);
                break;
            case SubathonCommandType.Lock:
                ranCmd = await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET IsLocked = 1 WHERE IsActive = 1 AND Id = {0}",
                    subathon.Id);
                break;
            case SubathonCommandType.Resume:
                ranCmd = await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET IsPaused = 0 WHERE IsActive = 1  AND Id = {0}",
                    subathon.Id);
                break;
            case SubathonCommandType.Pause:
                ranCmd = await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET IsPaused = 1 WHERE IsActive = 1  AND Id = {0}",
                    subathon.Id);
                break;
            case SubathonCommandType.StopMultiplier:
                ranCmd = await db.Database.ExecuteSqlRawAsync(
                    "UPDATE MultiplierDatas SET Multiplier = 1, Duration = null, ApplyToSeconds = {1}, ApplyToPoints = {2}, FromHypeTrain = {3} WHERE  SubathonId = {0}",
                    subathon.Id, false, false, false);

                if (string.IsNullOrEmpty(ev.Value))
                    ev.Value = $"{ev.Command}";
                break;
            case SubathonCommandType.SetMultiplier:
                // string dataStr = $"{parsedAmt}|{durationStr}s|{applyPts}|{applyTime}";
                string[] data = ev.Value.Split("|");
                if (data.Length < 4 || !Utils.TryParseAmount(data[0], out double parsedAmt))
                    return (false, false, true);
                TimeSpan? duration;
                if (data[1] == "xs")
                    duration = null;
                else
                    duration = Utils.ParseDurationString(data[1]);
                if (!bool.TryParse(data[2], out bool applyPts) || !bool.TryParse(data[3], out bool applyTime))
                    return (false, false, true);

                ev.Value = $"{ev.Command} {ev.Value}";
                ranCmd = await db.Database.ExecuteSqlRawAsync(
                    "UPDATE MultiplierDatas SET Multiplier = {0}, Duration = {1}, Started = {2}, ApplyToSeconds = {3}, ApplyToPoints = {4}, FromHypeTrain = {6} WHERE SubathonId = {5}",
                    parsedAmt, duration!, DateTime.Now, applyTime, applyPts, subathon.Id, false);
                break;
        }

        if (ranCmd < 0) return (false, false, false);

        await db.Entry(subathon.Multiplier).ReloadAsync();
        await db.Entry(subathon).ReloadAsync();
        db.Entry(subathon).State = EntityState.Detached;
        db.Entry(subathon.Multiplier).State = EntityState.Detached;
        SubathonEvents.RaiseSubathonDataUpdate(subathon, DateTime.Now);
        ev.ProcessedToSubathon = true;
        ev.SubathonId = subathon.Id;
        ev.CurrentTime = (int)subathon.TimeRemaining().TotalSeconds;
        ev.CurrentPoints = subathon.Points;

        db.Add(ev);
        await db.SaveChangesAsync();
        long pts = subathon.Points;
        if (goalSet?.Type == GoalsType.Money) pts = subathon.GetRoundedMoneySum();
        await CheckForGoalChange(db, pts, initialPoints);

        if (ev.Command is SubathonCommandType.AddMoney or SubathonCommandType.SubtractMoney or
            SubathonCommandType.AddPoints or SubathonCommandType.SubtractPoints or SubathonCommandType.SetPoints) {
            SubathonTotals? totals = await GetSubathonTotalsAsync(db);
            if (totals != null)
                SubathonEvents.RaiseSubathonTotalsUpdated(totals);
        }

        return (true, false, true);
    }

    private static async Task CheckForGoalChange(AppDbContext db, long newPoints, long initialPoints) {
        if (newPoints != initialPoints) {
            // look for last completed goal according to initial, and then reg points. If diff, push either completed update, or list update if undo
            SubathonGoalSet? goalSet = await db.SubathonGoalSets.AsNoTracking()
                .Include(g => g.Goals).FirstOrDefaultAsync(g => g.IsActive);
            if (goalSet != null) {
                SubathonGoal? prevCompletedGoal1 = goalSet.Goals
                    .OrderByDescending(g => g.Points)
                    .FirstOrDefault(g => g.Points <= initialPoints);

                SubathonGoal? prevCompletedGoal2 = goalSet.Goals
                    .OrderByDescending(g => g.Points)
                    .FirstOrDefault(g => g.Points <= newPoints);

                if (prevCompletedGoal2 != null &&
                    prevCompletedGoal1?.Id != prevCompletedGoal2.Id) {
                    if (prevCompletedGoal1 == null || prevCompletedGoal1.Points <= prevCompletedGoal2.Points)
                        RaiseGoalsCompletedBetween(goalSet, initialPoints, newPoints);
                    else
                        SubathonEvents.RaiseSubathonGoalListUpdated(goalSet.Goals, newPoints, (GoalsType)goalSet.Type!);
                }
                else if ((prevCompletedGoal2 == null && prevCompletedGoal1 == null) || newPoints < initialPoints) {
                    SubathonEvents.RaiseSubathonGoalListUpdated(goalSet.Goals, newPoints, (GoalsType)goalSet.Type!);
                }
            }
        }

        await Task.CompletedTask;
    }

    private static void RaiseGoalsCompletedBetween(SubathonGoalSet goalSet, long fromPoints, long toPoints) {
        foreach (SubathonGoal goal in goalSet.Goals
                     .Where(g => g.Points > fromPoints && g.Points <= toPoints)
                     .OrderBy(g => g.Points))
            SubathonEvents.RaiseSubathonGoalCompleted(goal, toPoints);
    }

    private void OnSubathonEventCancelled(Guid id, SubathonEventType type, string reference) {
        Task.Run(async () => {
            try {
                await DeleteCancelledEventAsync(id, type, reference);
            }
            catch (Exception ex) {
                _logger?.LogError(ex, "Failed to remove cancelled {EventType} {Reference}", type, reference);
            }
        });
    }

    public async Task<bool> DeleteCancelledEventAsync(Guid id, SubathonEventType type, string reference) {
        await using AppDbContext db = await _factory.CreateDbContextAsync();
        SubathonEvent? ev = await db.SubathonEvents.FirstOrDefaultAsync(e => e.Id == id && e.EventType == type);
        if (ev == null) {
            _logger?.LogDebug("Cancelled {EventType} {Reference} was never tracked, nothing to remove", type,
                reference);
            return false;
        }

        bool inActive = ev.SubathonId != null &&
                        await db.SubathonDatas.AnyAsync(s => s.IsActive && s.Id == ev.SubathonId);
        string label = ((SubathonEventType?)type).GetLabel();
        string msg = inActive
            ? $"{label} {reference} from {ev.User} was cancelled. Removed its event ({ev.Value} {ev.Currency})."
            : $"{label} {reference} from {ev.User} was cancelled, but it's from a past subathon, so it will be kept";
        _logger?.LogWarning("{Message}", msg);
        ErrorMessageEvents.RaiseErrorEvent("WARN", ev.Source.ToString(), msg, DateTime.Now);

        if (inActive) await DeleteSubathonEvent(db, ev);
        return inActive;
    }

    public async Task DeleteSubathonEvent(AppDbContext db, SubathonEvent ev) {
        if (ev.SubathonId == null) return;

        SubathonData? subathon = await db.SubathonDatas.Include(x => x.Multiplier).FirstOrDefaultAsync(s => s.IsActive);
        if (ev.SubathonId != subathon?.Id) return;
        SubathonGoalSet? goalSet = await db.SubathonGoalSets.AsNoTracking().Include(g => g.Goals)
            .FirstOrDefaultAsync(g => g.IsActive);

        long initialPoints = subathon?.Points ?? 0;
        if (goalSet?.Type == GoalsType.Money) initialPoints = subathon?.GetRoundedMoneySum() ?? 0;

        var msToRemove = (long)Math.Ceiling(ev.GetFinalSecondsValueRaw() * 1000);
        var pointsToRemove = (int)ev.GetFinalPointsValue();
        double moneyToRemove = 0;

        switch (ev.Command) {
            case SubathonCommandType.SubtractPoints:
                pointsToRemove = -pointsToRemove;
                break;
            case SubathonCommandType.SubtractTime:
                msToRemove = -msToRemove;
                break;
            case SubathonCommandType.SetPoints or SubathonCommandType.SetTime: {
                var msg = "Cannot delete SetTime or SetPoints events. Retaining event...";
                ErrorMessageEvents.RaiseErrorEvent("WARN", $"Delete {ev.Command} Event",
                    msg, DateTime.Now);
                _logger?.LogWarning(msg);
                return;
            }
        }

        if (ev.ProcessedToSubathon && Utils.IsCommissionAsDonation(_config, ev)
                                   && !string.IsNullOrWhiteSpace(ev.SecondaryValue) &&
                                   ev.SecondaryValue.Contains('|')) {
            string value = ev.SecondaryValue.Split('|')[0];
            string currency = ev.SecondaryValue.Split('|')[1];
            if (_currencyService.IsValidCurrency(currency))
                moneyToRemove += await _currencyService.ConvertAsync(Utils.ParseAmount(value), currency,
                    _config.Get("Currency", "Primary", "USD"));
        }
        else if (ev.EventType.IsCurrencyDonation() && _currencyService.IsValidCurrency(ev.Currency) &&
                 ev.ProcessedToSubathon) {
            moneyToRemove += await _currencyService.ConvertAsync(Utils.ParseAmount(ev.Value), ev.Currency!,
                _config.Get("Currency", "Primary", "USD"));
        }

        // edge case will happen if cheers as dono state was different than when this runs.
        // this is acceptable for now, as it can resync properly on toggle
        (bool asDono, double modifier) = Utils.GetAltCurrencyUseAsDonation(_config, ev.EventType);
        if (asDono)
            moneyToRemove += await _currencyService.ConvertAsync(
                Math.Round(Utils.ParseAmount(ev.Value) * modifier / 100, 2),
                "USD",
                _config.Get("Currency", "Primary", "USD"));

        if (!ev.ProcessedToSubathon) {
            msToRemove = 0;
            pointsToRemove = 0;
            moneyToRemove = 0;
        }

        if (ev is { WasReversed: true, Command: SubathonCommandType.None }) msToRemove *= -1;

        var affected = 0;
        if (msToRemove != 0)
            affected += await db.Database.ExecuteSqlRawAsync(
                "UPDATE SubathonDatas SET MillisecondsCumulative = MillisecondsCumulative - {0} WHERE IsActive = 1 AND Id = {1} "
                , msToRemove, ev.SubathonId);

        if (pointsToRemove != 0)
            affected += await db.Database.ExecuteSqlRawAsync(
                "UPDATE SubathonDatas SET Points = Points - {0} WHERE IsActive = 1 AND Id = {1} ",
                pointsToRemove, ev.SubathonId);

        if (moneyToRemove != 0)
            affected += await db.Database.ExecuteSqlRawAsync(
                "UPDATE SubathonDatas SET MoneySum = MoneySum - {0} WHERE IsActive = 1 AND Id = {1} ",
                moneyToRemove, ev.SubathonId);

        await db.Entry(ev).ReloadAsync();
        db.Remove(ev);
        await db.SaveChangesAsync();

        var events = new List<SubathonEvent>();
        events.Add(ev);
        SubathonEvents.RaiseSubathonEventsDeleted(events);

        await RaiseAllTotalsUpdatedAsync(db);

        if (affected > 0) {
            await db.Entry(subathon!).ReloadAsync();
            db.Entry(subathon!).State = EntityState.Detached;
            SubathonEvents.RaiseSubathonDataUpdate(subathon!, DateTime.Now);
            await DetectGoalStateChange(db, subathon!, goalSet, initialPoints);
        }
    }

    public async Task UndoSimulatedEvents(AppDbContext db, List<SubathonEvent> events, bool doAll = false) {
        // Remove simulated events from the active subathon only
        // idea - recent events in main page can have "remove" option each that invoke this with a list of 1 

        var pointsToRemove = 0;
        long msToRemove = 0;
        double moneyToRemove = 0;

        try {
            SubathonData? subathon = await db.SubathonDatas.Include(x => x.Multiplier)
                .FirstOrDefaultAsync(s => s.IsActive);
            if (subathon == null) return;

            SubathonGoalSet? goalSet = await db.SubathonGoalSets.AsNoTracking()
                .Include(s => s.Goals).FirstOrDefaultAsync(s => s.IsActive);

            long initialPoints = goalSet?.Type == GoalsType.Money ? subathon.GetRoundedMoneySum() : subathon.Points;

            if (doAll)
                // Do All for current subathon
                events = await db.SubathonEvents.Where(e => e.SubathonId == subathon.Id
                                                            && e.Source == SubathonEventSource.Simulated)
                    .ToListAsync();

            long bits = 0;
            foreach (SubathonEvent ev in events) {
                if (ev.SubathonId != subathon.Id) continue;
                if (!ev.ProcessedToSubathon) continue;
                var ms = (long)Math.Ceiling(ev.GetFinalSecondsValueRaw() * 1000);
                if (ev is { WasReversed: true, Command: SubathonCommandType.None })
                    ms *= -1;
                msToRemove += ms;
                pointsToRemove += (int)ev.GetFinalPointsValue();
                if (ev.EventType.IsCurrencyDonation()) {
                    moneyToRemove +=
                        await _currencyService.ConvertAsync(Utils.ParseAmount(ev.Value), ev.Currency!,
                            subathon.Currency!);
                }
                else if (Utils.IsCommissionAsDonation(_config, ev)
                         && !string.IsNullOrWhiteSpace(ev.SecondaryValue) &&
                         ev.SecondaryValue.Contains('|')) {
                    string value = ev.SecondaryValue.Split('|')[0];
                    string currency = ev.SecondaryValue.Split('|')[1];
                    if (_currencyService.IsValidCurrency(currency))
                        moneyToRemove +=
                            await _currencyService.ConvertAsync(Utils.ParseAmount(value), currency, subathon.Currency!);
                }

                (bool asDono, double modifier) = Utils.GetAltCurrencyUseAsDonation(_config, ev.EventType);
                if (asDono) bits += (long)(int.Parse(ev.Value) * modifier);
            }

            if (bits > 0) {
                double val = (double)bits / 100;
                moneyToRemove +=
                    await _currencyService.ConvertAsync(Math.Round(val, 2), "USD", subathon.Currency!);
            }

            var affected = 0;
            if (msToRemove != 0)
                affected += await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET MillisecondsCumulative = MillisecondsCumulative - {0} WHERE IsActive = 1 AND Id = {1} "
                    , msToRemove, subathon.Id);

            if (pointsToRemove != 0)
                affected += await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET Points = Points - {0} WHERE IsActive = 1 AND Id = {1} ",
                    pointsToRemove, subathon.Id);

            if (!moneyToRemove.Equals(0))
                affected += await db.Database.ExecuteSqlRawAsync(
                    "UPDATE SubathonDatas SET MoneySum = MoneySum - {0} WHERE IsActive = 1 AND Id = {1} ",
                    moneyToRemove, subathon.Id);

            // db.RemoveRange(events);
            // to avoid tracking issues in tests, we delete separate entities
            List<Guid> ids = events.Select(e => e.Id).ToList();

            List<SubathonEvent> trackedEvents = await db.SubathonEvents
                .Where(e => ids.Contains(e.Id))
                .ToListAsync();

            db.RemoveRange(trackedEvents);

            await db.SaveChangesAsync();
            SubathonEvents.RaiseSubathonEventsDeleted(events);

            if (affected > 0) await DetectGoalStateChange(db, subathon, goalSet, initialPoints);

            db.Entry(subathon).State = EntityState.Detached;
        }
        catch (Exception ex) {
            _logger?.LogError("UndoSimulatedEvents failed: {Message}", ex.Message);
        }
        finally {
            await RaiseAllTotalsUpdatedAsync(db);
        }
    }

    private async Task DetectGoalStateChange(AppDbContext db, SubathonData subathon, SubathonGoalSet? goalSet,
        long initialPoints) {
        await db.Entry(subathon).ReloadAsync();
        await db.Entry(subathon.Multiplier).ReloadAsync();
        db.Entry(subathon).State = EntityState.Detached;
        db.Entry(subathon.Multiplier).State = EntityState.Detached;
        SubathonEvents.RaiseSubathonDataUpdate(subathon, DateTime.Now);
        long pts = goalSet?.Type == GoalsType.Money ? subathon.GetRoundedMoneySum() : subathon.Points;
        if (pts != initialPoints)
            if (goalSet != null) {
                SubathonGoal? prevCompletedGoal1 = goalSet.Goals
                    .OrderByDescending(g => g.Points)
                    .FirstOrDefault(g => g.Points <= initialPoints);

                SubathonGoal? prevCompletedGoal2 = goalSet.Goals
                    .OrderByDescending(g => g.Points)
                    .FirstOrDefault(g => g.Points <= pts);

                if (prevCompletedGoal1 != null && prevCompletedGoal2 != null &&
                    prevCompletedGoal1.Id != prevCompletedGoal2.Id) {
                    // the else is for if we undid stuff
                    if (prevCompletedGoal1.Points <= prevCompletedGoal2.Points)
                        RaiseGoalsCompletedBetween(goalSet, initialPoints, pts);
                    else
                        SubathonEvents.RaiseSubathonGoalListUpdated(goalSet.Goals, pts, (GoalsType)goalSet.Type!);
                }
            }
    }

    public static async Task<SubathonTotals?> GetSubathonTotalsAsync(AppDbContext db) {
        var subathon = await db.SubathonDatas
            .AsNoTracking()
            .Select(x => new { x.Id, x.IsActive, x.MoneySum, x.Currency })
            .FirstOrDefaultAsync(x => x.IsActive);

        if (subathon == null) return new SubathonTotals();

        List<EventProjection> allEvents = await db.SubathonEvents
            .AsNoTracking()
            .Where(e =>
                e.SubathonId == subathon.Id &&
                e.ProcessedToSubathon &&
                e.EventType != SubathonEventType.Command)
            .Select(e => new EventProjection(
                e.EventType,
                e.Source,
                e.Amount,
                e.Value,
                e.Source == SubathonEventSource.Simulated ||
                e.User!.StartsWith("SIMULATED") ||
                e.User!.StartsWith("SYSTEM"),
                e.EventTypeMeta
            ))
            .ToListAsync();


        List<EventProjection> events = allEvents.Where(e => !e.IsSimulated).ToList();
        List<EventProjection> simEvents = allEvents.Where(e => e.IsSimulated).ToList();

        static SubathonSimulatedTotals BuildSimulated(List<EventProjection> src) {
            List<EventProjection> subLikeSim =
                src.Where(e => e.EventType.GetSubType() is SubathonEventSubType.SubLike).ToList();
            List<EventProjection> giftSubLikeSim =
                src.Where(e => e.EventType.GetSubType() is SubathonEventSubType.GiftSubLike).ToList();
            List<EventProjection> tokenLikeSim =
                src.Where(e => e.EventType.GetSubType() is SubathonEventSubType.TokenLike).ToList();
            List<EventProjection> orderLikeSim =
                src.Where(e => e.EventType.GetSubType() is SubathonEventSubType.OrderLike).ToList();
            List<EventProjection> followLikeSim =
                src.Where(e => e.EventType.GetSubType() is SubathonEventSubType.FollowLike).ToList();

            return new SubathonSimulatedTotals {
                SubLikeTotal = subLikeSim.Count + giftSubLikeSim.Sum(e => e.Amount),
                SubLikeByEvent = subLikeSim
                    .GroupBy(e => e.EventType!.Value)
                    .ToDictionary(g => g.Key, g => g.Count())
                    .Concat(giftSubLikeSim
                        .GroupBy(e => e.EventType!.Value)
                        .ToDictionary(g => g.Key, g => g.Sum(e => e.Amount)))
                    .ToDictionary(k => k.Key, v => v.Value),
                TokenLikeTotal = tokenLikeSim.Sum(e => long.TryParse(e.Value, out long v) ? v : 0),
                TokenLikeByEvent = tokenLikeSim.GroupBy(e => e.EventType!.Value).ToDictionary(g => g.Key,
                    g => g.Sum(e => long.TryParse(e.Value, out long v) ? v : 0)),
                OrderCountByType = orderLikeSim
                    .GroupBy(e => GoAffProOrderHelper.GetOrderKey(e.EventType, e.EventTypeMeta))
                    .ToDictionary(g => g.Key, g => g.Count()),
                OrderItemsCountByType = orderLikeSim
                    .GroupBy(e => GoAffProOrderHelper.GetOrderKey(e.EventType, e.EventTypeMeta))
                    .ToDictionary(g => g.Key, g => g.Sum(e => e.Amount)),
                FollowLikeTotal = followLikeSim.Count,
                FollowLikeByEvent = followLikeSim.GroupBy(e => e.EventType!.Value)
                    .ToDictionary(g => g.Key, g => g.Count())
            };
        }

        List<EventProjection> subLike = events
            .Where(e => e.EventType.GetSubType() is SubathonEventSubType.SubLike)
            .ToList();
        List<EventProjection> giftSubLike = events
            .Where(e => e.EventType.GetSubType() is SubathonEventSubType.GiftSubLike)
            .ToList();

        List<EventProjection> tokenLike = events
            .Where(e => e.EventType.GetSubType() is SubathonEventSubType.TokenLike)
            .ToList();

        List<EventProjection> orderLike = events
            .Where(e => e.EventType.GetSubType() is SubathonEventSubType.OrderLike)
            .ToList();

        List<EventProjection> followLike = events
            .Where(e => e.EventType.GetSubType() is SubathonEventSubType.FollowLike)
            .ToList();

        SubathonSimulatedTotals simData = BuildSimulated(simEvents);
        var totals = new SubathonTotals {
            MoneySum = subathon.MoneySum ?? 0,
            Currency = subathon.Currency,

            SubLikeTotal = subLike.Count + giftSubLike.Sum(e => e.Amount),
            SubLikeByEvent = subLike
                .GroupBy(e => e.EventType!.Value)
                .ToDictionary(g => g.Key, g => g.Count())
                .Concat(giftSubLike
                    .GroupBy(e => e.EventType!.Value)
                    .ToDictionary(g => g.Key, g => g.Sum(e => e.Amount)))
                .ToDictionary(k => k.Key, v => v.Value),

            TokenLikeTotal = tokenLike
                .Sum(e => long.TryParse(e.Value, out long v) ? v : 0),
            TokenLikeByEvent = tokenLike
                .GroupBy(e => e.EventType!.Value)
                .ToDictionary(
                    g => g.Key,
                    g => g.Sum(e => long.TryParse(e.Value, out long v) ? v : 0)),

            OrderCountByType = orderLike
                .GroupBy(e => GoAffProOrderHelper.GetOrderKey(e.EventType, e.EventTypeMeta))
                .ToDictionary(g => g.Key, g => g.Count()),

            OrderItemsCountByType = orderLike
                .GroupBy(e => GoAffProOrderHelper.GetOrderKey(e.EventType, e.EventTypeMeta))
                .ToDictionary(g => g.Key, g => g.Sum(e => e.Amount)),

            FollowLikeTotal = followLike.Count,
            FollowLikeByEvent = followLike
                .GroupBy(e => e.EventType!.Value)
                .ToDictionary(g => g.Key, g => g.Count()),

            Simulated = simData
        };
        return totals;
    }

    private static string GetSubTierKey(EventProjection e) {
        string? meta = !string.IsNullOrWhiteSpace(e.EventTypeMeta) ? e.EventTypeMeta
            : string.IsNullOrWhiteSpace(e.Value) ? "DEFAULT" : e.Value;
        return e.EventType == null ? meta : e.EventType.Value.TierMetaDisplayName(meta);
    }

    public static async Task<SubscriptionTotals?> GetSubscriptionTotalsAsync(AppDbContext db) {
        var subathon = await db.SubathonDatas
            .AsNoTracking()
            .Select(x => new { x.Id, x.IsActive })
            .FirstOrDefaultAsync(x => x.IsActive);

        if (subathon == null) return new SubscriptionTotals();

        List<SubathonEventType?> subEventTypes = SubathonEventSubTypeHelper.SubEventTypes
            .Select(t => (SubathonEventType?)t)
            .ToList();

        List<EventProjection> allEvents = await db.SubathonEvents
            .AsNoTracking()
            .Where(e =>
                e.SubathonId == subathon.Id &&
                e.ProcessedToSubathon &&
                subEventTypes.Contains(e.EventType))
            .Select(e => new EventProjection(
                e.EventType,
                e.Source,
                e.Amount,
                e.Value,
                e.Source == SubathonEventSource.Simulated ||
                e.User!.StartsWith("SIMULATED") ||
                e.User!.StartsWith("SYSTEM"),
                e.EventTypeMeta
            ))
            .ToListAsync();

        List<EventProjection> events = allEvents.Where(e => !e.IsSimulated).ToList();
        List<EventProjection> simEvents = allEvents.Where(e => e.IsSimulated).ToList();

        static Dictionary<SubathonEventType, int> ByEvent(List<EventProjection> src) {
            return src
                .GroupBy(e => e.EventType!.Value)
                .ToDictionary(g => g.Key, g => g.Sum(e => e.Amount));
        }

        static Dictionary<SubathonEventType, Dictionary<string, int>> ByEventTier(List<EventProjection> src) {
            return src
                .GroupBy(e => e.EventType!.Value)
                .ToDictionary(
                    g => g.Key,
                    g => g.GroupBy(GetSubTierKey)
                        .ToDictionary(t => t.Key, t => t.Sum(e => e.Amount)));
        }

        return new SubscriptionTotals {
            SubTotal = events.Sum(e => e.Amount),
            SubTotalByEvent = ByEvent(events),
            SubTotalByEventTier = ByEventTier(events),

            Simulated = new SubscriptionSimulatedTotals {
                SubTotal = simEvents.Sum(e => e.Amount),
                SubTotalByEvent = ByEvent(simEvents),
                SubTotalByEventTier = ByEventTier(simEvents)
            }
        };
    }

    public static async Task RaiseAllTotalsUpdatedAsync(AppDbContext db) {
        SubathonTotals? totals = await GetSubathonTotalsAsync(db);
        if (totals != null)
            SubathonEvents.RaiseSubathonTotalsUpdated(totals);

        SubscriptionTotals? subTotals = await GetSubscriptionTotalsAsync(db);
        if (subTotals != null)
            SubathonEvents.RaiseSubscriptionTotalsUpdated(subTotals);
    }

    private record EventProjection(
        SubathonEventType? EventType,
        SubathonEventSource Source,
        int Amount,
        string Value,
        bool IsSimulated,
        string? EventTypeMeta);
}