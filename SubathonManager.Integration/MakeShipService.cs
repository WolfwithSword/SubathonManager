using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HttpCloak;
using Microsoft.Extensions.Logging;
using SubathonManager.Core;
using SubathonManager.Core.Enums;
using SubathonManager.Core.Events;
using SubathonManager.Core.Interfaces;
using SubathonManager.Core.Models;

namespace SubathonManager.Integration;

public partial class MakeShipService(
    ILogger<MakeShipService>? logger,
    IHttpClientFactory httpClientFactory,
    ITimerService? timerService,
    IConfig config) : IAppService {
    public const string ShowSupporterNamesKey = "ShowSupporterNames";
    private const string ConfigSection = nameof(SubathonEventSource.MakeShip);
    private const int SupporterFetchLimit = 50;
    private const int MaxQueuedSupporters = 100;

    // pledges and campaign sales must always end up as checked for by item count / quantity
    // because we poll and wrap up delta between (ignoring bootup or initial number)
    private const string PreProductApiBase = "https://api.preproduct.io/api/preproducts/";
    private const string PreProductShopQuery = "?shop=makeship-store.myshopify.com";
    private const string StorefrontBase = "https://storefront.makeship.com";

    private const string StorefrontDeprecated =
        "storefront.makeship.com count endpoints now return 401/403, parsing now via __NEXT_DATA__ and preproduct.io";

    private const string TimerKey = "makeship-poll";
    private const int InvalidAfterConsecutiveFailures = 3;

    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CampaignPollInterval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan BlockedPollInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StaggerDelay = TimeSpan.FromSeconds(2);
    private readonly Dictionary<Guid, int> _contentFailures = new();
    private readonly Dictionary<Guid, DateTime> _lastPolledUtc = new();
    private readonly Dictionary<Guid, HashSet<string>> _seenSupporters = new();
    private readonly Dictionary<Guid, Queue<(string Id, string Username)>> _supporterQueues = new();
    private readonly HashSet<Guid> _syncedSinceStart = [];
    private readonly Lock _syncLock = new();
    private bool _backedOff;
    private string _lastBroadcastName = "";
    private bool _lastBroadcastStatus;
    private int _pollSweepRunning;
    private bool _running;

    public bool Connected { get; private set; }

    public Task StartAsync(CancellationToken ct = default) {
        UnregisterTimers();
        lock (_syncLock) {
            _syncedSinceStart.Clear();
            _contentFailures.Clear();
            _lastPolledUtc.Clear();
            _seenSupporters.Clear();
            _supporterQueues.Clear();
        }

        List<MakeShipTracking> trackings = MakeShipTrackingRegistry.All();
        foreach (MakeShipTracking tracking in trackings) {
            MakeShipProductType classified = MakeShipTrackingRegistry.ClassifyUrl(tracking.Url);
            if (classified == MakeShipProductType.Invalid) continue;
            if (!string.IsNullOrEmpty(tracking.ShopifyProductId))
                tracking.ProductType = classified;
            else if (tracking.ProductType == MakeShipProductType.Invalid)
                tracking.ProductType = MakeShipProductType.Unknown;
        }

        if (trackings.Count == 0) {
            logger?.LogInformation("[MakeShip] No urls tracked. Integration inactive.");
            _running = false;
            BroadcastStatus(true);
            return Task.CompletedTask;
        }

        _running = true;
        _backedOff = false;

        timerService?.Register(TimerKey, PollInterval, PollTimerTick);
        logger?.LogInformation("[MakeShip] Tracking started ({Count} urls)", trackings.Count);

        _ = PollTimerTick(ct);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct = default) {
        UnregisterTimers();
        _running = false;
        Connected = false;
        BroadcastStatus(true);
        return Task.CompletedTask;
    }

    [GeneratedRegex("""<[^>]*id="preproduct-pledge"[^>]*data-id="(\d+)""", RegexOptions.IgnoreCase)]
    private static partial Regex PetitionPledgeIdRegex();

    [GeneratedRegex("""<[^>]*data-id="(\d+)"[^>]*id="preproduct-pledge""", RegexOptions.IgnoreCase)]
    private static partial Regex PetitionPledgeIdAltRegex();

    [GeneratedRegex(@"gid://shopify/Product/(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex CampaignProductIdRegex();

    [GeneratedRegex("""<script id="__NEXT_DATA__"[^>]*>(.*?)</script>""", RegexOptions.Singleline)]
    private static partial Regex NextDataRegex();

    public async Task RestartAsync() {
        await StopAsync();
        await StartAsync();
    }

    private void UnregisterTimers() {
        timerService?.Unregister(TimerKey);
    }

    [ExcludeFromCodeCoverage]
    private Task PollTimerTick(CancellationToken ct) {
        if (Interlocked.CompareExchange(ref _pollSweepRunning, 1, 0) != 0) return Task.CompletedTask;
        _ = Task.Run(async () => {
            try {
                await PollAllAsync(ct);
            }
            finally {
                Interlocked.Exchange(ref _pollSweepRunning, 0);
            }
        }, ct);
        return Task.CompletedTask;
    }

    [ExcludeFromCodeCoverage]
    private async Task PollAllAsync(CancellationToken ct) {
        var first = true;
        foreach (MakeShipTracking tracking in MakeShipTrackingRegistry.All()) {
            if (!_running || ct.IsCancellationRequested) return;
            if (!IsDueForPoll(tracking)) continue;

            if (!first)
                try {
                    await Task.Delay(StaggerDelay, ct);
                }
                catch (OperationCanceledException) {
                    return;
                }

            first = false;

            try {
                await PollTrackingAsync(tracking, ct);
            }
            catch (OperationCanceledException) {
                return;
            }
            catch (Exception ex) {
                logger?.LogWarning(ex, "[MakeShip] Failed to poll {Url}", tracking.Url);
            }
        }

        List<MakeShipTracking> trackings = MakeShipTrackingRegistry.All();
        Connected = trackings.Count > 0 && trackings.Any(IsTracked);
        UpdatePollInterval(trackings.Any(t => t.Blocked));
        BroadcastStatus();
    }

    private void UpdatePollInterval(bool blocked) {
        if (!_running || blocked == _backedOff) return;
        _backedOff = blocked;
        TimeSpan interval = blocked ? BlockedPollInterval : PollInterval;
        timerService?.Register(TimerKey, interval, PollTimerTick);
        if (blocked)
            logger?.LogWarning("[MakeShip] Requests are being blocked (403). Polling every {Interval} until it clears",
                interval);
        else
            logger?.LogInformation("[MakeShip] No longer blocked. Polling every {Interval}", interval);
    }

    // campaigns lag behind. Poll less frequently to be nice :)
    private bool IsDueForPoll(MakeShipTracking tracking) {
        DateTime now = DateTime.UtcNow;
        lock (_syncLock) {
            if (tracking.ProductType == MakeShipProductType.Campaign
                && _lastPolledUtc.TryGetValue(tracking.Id, out DateTime last)
                && now - last < CampaignPollInterval - TimeSpan.FromMinutes(1))
                return false;

            _lastPolledUtc[tracking.Id] = now;
            return true;
        }
    }

    private static bool IsTracked(MakeShipTracking t) {
        return t.ProductType is MakeShipProductType.Petition or MakeShipProductType.Campaign
               && !string.IsNullOrEmpty(t.ShopifyProductId);
    }

    internal async Task PollTrackingAsync(MakeShipTracking tracking, CancellationToken ct) {
        if (tracking.ProductType == MakeShipProductType.Invalid) return;
        tracking.Blocked = false;
        int previousPledges = tracking.Orders;
        int previousSales = tracking.Sales;
        bool refreshed = await RefreshFromPageAsync(tracking, ct);
        tracking.PollFailing = !refreshed;

        if (!refreshed) {
            logger?.LogWarning("[MakeShip] Poll failed for {Type} '{Name}' ({Url})",
                tracking.ProductType, tracking.Name, tracking.Url);
            MakeShipTrackingRegistry.RaiseTrackingUpdated(tracking);
            return;
        }

        await RefreshSupportersAsync(tracking, ct);

        bool firstSyncSinceStart;
        lock (_syncLock) {
            firstSyncSinceStart = _syncedSinceStart.Add(tracking.Id);
        }

        if (!firstSyncSinceStart) {
            (int previous, int current) = tracking.ProductType == MakeShipProductType.Petition
                ? (previousPledges, tracking.Orders)
                : (previousSales, tracking.Sales);
            if (current > previous)
                RaiseNewOrderEvents(tracking, previous, current);
        }

        MakeShipTrackingRegistry.RaiseTrackingUpdated(tracking);
    }

    private bool RegisterContentFailure(MakeShipTracking tracking) {
        int failures;
        lock (_syncLock) {
            failures = _contentFailures.GetValueOrDefault(tracking.Id) + 1;
            _contentFailures[tracking.Id] = failures;
        }

        if (failures < InvalidAfterConsecutiveFailures) {
            logger?.LogInformation("[MakeShip] Content failure {Count}/{Max} for {Url}; retrying next poll",
                failures, InvalidAfterConsecutiveFailures, tracking.Url);
            return false;
        }

        tracking.ProductType = MakeShipProductType.Invalid;
        return true;
    }

    private void ClearContentFailures(Guid trackingId) {
        lock (_syncLock) {
            _contentFailures.Remove(trackingId);
        }
    }

    private async Task<bool> RefreshFromPageAsync(MakeShipTracking tracking, CancellationToken ct) {
        if (MakeShipTrackingRegistry.ClassifyUrl(tracking.Url) == MakeShipProductType.Invalid) {
            tracking.ProductType = MakeShipProductType.Invalid;
            logger?.LogWarning("[MakeShip] Url is not a petition or product campaign: {Url}", tracking.Url);
            return false;
        }

        string? html = await GetStringAsync(tracking, tracking.Url, ct);
        if (html == null) return false;

        PageData? parsed = ParsePage(html);
        if (parsed is not { } page) {
            if (RegisterContentFailure(tracking))
                logger?.LogWarning("[MakeShip] No product data on page (not a trackable petition or campaign?): {Url}",
                    tracking.Url);
            return false;
        }

        ClearContentFailures(tracking.Id);
        tracking.ShopifyProductId = page.ProductId;
        tracking.ProductType = page.IsPetition ? MakeShipProductType.Petition : MakeShipProductType.Campaign;
        if (!string.IsNullOrWhiteSpace(page.Title)) tracking.Name = page.Title;
        if (page is { IsPetition: true, Pledges: { } pledges }) tracking.Orders = pledges;

        // petition url is now product, track it instead
        if (!page.IsPetition && !string.IsNullOrEmpty(page.Handle)
                             && MakeShipTrackingRegistry.ClassifyUrl(tracking.Url) == MakeShipProductType.Petition) {
            string productUrl = MakeShipTrackingRegistry.ProductUrlPrefix + page.Handle;
            logger?.LogInformation("[MakeShip] '{Name}' moved from petition to product, now tracking {Url}",
                tracking.Name, productUrl);
            tracking.Url = productUrl;
        }

        await RefreshPreProductSalesAsync(tracking, ct);
        // make sure sales is at minimum matching pledges, but can be higher
        // cause it can lag behind
        tracking.Sales = Math.Max(Math.Max(tracking.Sales, tracking.Orders), page.TotalSold ?? 0);
        return true;
    }

    private static PageData? ParsePage(string html) {
        Match match = NextDataRegex().Match(html);
        if (!match.Success) return null;

        try {
            using JsonDocument doc = JsonDocument.Parse(match.Groups[1].Value);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("props", out JsonElement props)
                || !props.TryGetProperty("pageProps", out JsonElement pageProps)
                || !pageProps.TryGetProperty("product", out JsonElement product)
                || product.ValueKind != JsonValueKind.Object
                || !product.TryGetProperty("id", out JsonElement idEl)
                || idEl.ValueKind != JsonValueKind.String)
                return null;

            string? productId = MatchFirst(idEl.GetString() ?? "", CampaignProductIdRegex());
            if (string.IsNullOrEmpty(productId)) return null;

            string? title = product.TryGetProperty("title", out JsonElement titleEl)
                            && titleEl.ValueKind == JsonValueKind.String
                ? titleEl.GetString()
                : null;

            bool isPetition = root.TryGetProperty("page", out JsonElement routeEl)
                              && routeEl.ValueKind == JsonValueKind.String
                              && routeEl.GetString()!.StartsWith("/petitions/", StringComparison.OrdinalIgnoreCase);

            int? pledges = pageProps.TryGetProperty("salesProgress", out JsonElement progress)
                           && progress.ValueKind == JsonValueKind.Object
                           && progress.TryGetProperty("totalInventory", out JsonElement inventoryEl)
                           && TryGetInt(inventoryEl, out int inventory)
                ? inventory
                : null;

            string? handle = pageProps.TryGetProperty("handle", out JsonElement handleEl)
                             && handleEl.ValueKind == JsonValueKind.String
                ? handleEl.GetString()
                : null;
            return new PageData(productId, title, isPetition, pledges, handle, ParseTotalSold(product));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) {
            return null;
        }
    }

    private async Task RefreshSupportersAsync(MakeShipTracking tracking, CancellationToken ct) {
        if (!config.GetBool(ConfigSection, ShowSupporterNamesKey, true)) {
            lock (_syncLock) {
                _seenSupporters.Remove(tracking.Id);
                _supporterQueues.Remove(tracking.Id);
            }

            return;
        }

        string productId = tracking.ShopifyProductId;
        string? json = await GetStringAsync(tracking,
            $"{StorefrontBase}/petitions/{productId}/supporters?externalProductId={productId}" +
            $"&direction=DESC&offset=0&limit={SupporterFetchLimit}", ct);
        if (string.IsNullOrWhiteSpace(json)) return;

        List<(string Id, string Username)>? supporters = ParseSupporters(json);
        if (supporters == null) {
            if (logger != null && logger.IsEnabled(LogLevel.Debug))
                logger?.LogDebug("[MakeShip] Unrecognized supporters response for '{Name}': {Body}",
                    tracking.Name, Truncate(json, 200));
            return;
        }

        lock (_syncLock) {
            if (!_seenSupporters.TryGetValue(tracking.Id, out HashSet<string>? seen)) {
                _seenSupporters[tracking.Id] = supporters.Select(s => s.Id).ToHashSet();
                _supporterQueues[tracking.Id] = new Queue<(string Id, string Username)>();
                return;
            }

            Queue<(string Id, string Username)> queue = _supporterQueues[tracking.Id];
            foreach ((string Id, string Username) supporter in Enumerable.Reverse(supporters)) {
                if (!seen.Add(supporter.Id)) continue;

                queue.Enqueue(supporter);
                if (queue.Count > MaxQueuedSupporters) queue.Dequeue();
            }
        }
    }

    private static List<(string Id, string Username)>? ParseSupporters(string json) {
        try {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            var supporters = new List<(string Id, string Username)>();
            foreach (JsonElement entry in doc.RootElement.EnumerateArray())
                if (entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                    && entry.TryGetProperty("username", out JsonElement nameEl)
                    && nameEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(idEl.GetString())
                    && !string.IsNullOrWhiteSpace(nameEl.GetString()))
                    supporters.Add((idEl.GetString()!, nameEl.GetString()!.Trim()));

            return supporters;
        }
        catch (JsonException) {
            return null;
        }
    }

    private List<(string Id, string Username)> TakeQueuedSupporters(Guid trackingId, int max) {
        var taken = new List<(string Id, string Username)>();
        lock (_syncLock) {
            if (!_supporterQueues.TryGetValue(trackingId, out Queue<(string Id, string Username)>? queue))
                return taken;

            while (taken.Count < max && queue.TryDequeue(out (string Id, string Username) supporter))
                taken.Add(supporter);
        }

        return taken;
    }

    private static int? ParseTotalSold(JsonElement product) {
        if (!product.TryGetProperty("metafields", out JsonElement metafields)
            || metafields.ValueKind != JsonValueKind.Array)
            return null;

        foreach (JsonElement field in metafields.EnumerateArray())
            if (field.ValueKind == JsonValueKind.Object
                && field.TryGetProperty("key", out JsonElement key) && key.ValueEquals("totalsold")
                && field.TryGetProperty("value", out JsonElement value) && TryGetInt(value, out int sold))
                return sold;

        return null;
    }

    private async Task<bool> RefreshPreProductSalesAsync(MakeShipTracking tracking, CancellationToken ct) {
        string? json = await GetStringAsync(tracking,
            $"{PreProductApiBase}{tracking.ShopifyProductId}.json{PreProductShopQuery}", ct);

        if (string.IsNullOrWhiteSpace(json)) return false;

        try {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (FindProperty(doc.RootElement, "name") is { ValueKind: JsonValueKind.String } nameEl) {
                string? name = nameEl.GetString();
                if (!string.IsNullOrWhiteSpace(name) && !tracking.Name.Equals(name)) tracking.Name = name;
            }

            if (FindProperty(doc.RootElement, "sales_actual") is { } salesEl && TryGetInt(salesEl, out int sales))
                tracking.Sales = sales;
        }
        catch (JsonException ex) {
            logger?.LogWarning(ex, "[MakeShip] Bad preproduct json for {Name}", tracking.Name);
            return false;
        }

        return true;
    }

    [Obsolete(StorefrontDeprecated)]
    private async Task<bool> ResolveTrackingAsync(MakeShipTracking tracking, CancellationToken ct) {
        MakeShipProductType type = MakeShipTrackingRegistry.ClassifyUrl(tracking.Url);
        if (type == MakeShipProductType.Invalid) {
            tracking.ProductType = MakeShipProductType.Invalid;
            logger?.LogWarning("[MakeShip] Url is not a petition or product campaign: {Url}", tracking.Url);
            return false;
        }

        string? html = await GetStringAsync(tracking, tracking.Url, ct);
        if (html == null) return false;

        string? productId = type == MakeShipProductType.Petition
            ? MatchFirst(html, PetitionPledgeIdRegex(), PetitionPledgeIdAltRegex())
            : MatchFirst(html, CampaignProductIdRegex());

        if (string.IsNullOrEmpty(productId)) {
            if (RegisterContentFailure(tracking))
                logger?.LogWarning("[MakeShip] Could not find a product id on page (not a trackable {Type}?): {Url}",
                    type, tracking.Url);
            return false;
        }

        ClearContentFailures(tracking.Id);
        tracking.ProductType = type;
        tracking.ShopifyProductId = productId;
        if (string.IsNullOrWhiteSpace(tracking.Name)
            || tracking.Name == MakeShipTrackingRegistry.GetSlug(tracking.Url))
            tracking.Name = MakeShipTrackingRegistry.GetDisplayNameFromSlug(tracking.Url);
        logger?.LogInformation("[MakeShip] Resolved {Type} '{Name}' -> product {Id}", type, tracking.Name, productId);
        return true;
    }

    [Obsolete(StorefrontDeprecated)]
    private async Task<bool> RefreshPetitionAsync(MakeShipTracking tracking, CancellationToken ct) {
        if (!await RefreshPreProductSalesAsync(tracking, ct)) return false;

        return await RefreshPledgeCountAsync(tracking,
            $"{StorefrontBase}/orders/petitions/{tracking.ShopifyProductId}/pledges/count", ct);
    }

    [Obsolete(StorefrontDeprecated)]
    private async Task<bool> RefreshCampaignAsync(MakeShipTracking tracking, CancellationToken ct) {
        string? json = await GetStringAsync(tracking,
            $"{StorefrontBase}/products/{tracking.ShopifyProductId}/sales-quantity", ct);
        if (json == null) {
            logger?.LogWarning("[MakeShip] No sales-quantity for product {Id} ({Url})",
                tracking.ShopifyProductId, tracking.Url);
            return false;
        }

        try {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (FindProperty(doc.RootElement, "quantity") is { } qtyEl && TryGetInt(qtyEl, out int quantity))
                tracking.Sales = quantity;
        }
        catch (JsonException ex) {
            logger?.LogWarning(ex, "[MakeShip] Bad sales-quantity json for {Name}", tracking.Name);
            return false;
        }

        return await RefreshPledgeCountAsync(tracking,
            $"{StorefrontBase}/orders/petitions/{tracking.ShopifyProductId}/pledges/count", ct);
    }

    [Obsolete(StorefrontDeprecated)]
    private async Task<bool> RefreshPledgeCountAsync(MakeShipTracking tracking, string url, CancellationToken ct) {
        string? body = await GetStringAsync(tracking, url, ct);
        if (body == null) {
            logger?.LogWarning("[MakeShip] Pledge count request failed for '{Name}' ({Url})", tracking.Name, url);
            return false;
        }

        string trimmed = body.Trim().Trim('"');
        if (!int.TryParse(trimmed, out int count))
            try {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (FindProperty(doc.RootElement, "count") is { } el && TryGetInt(el, out count)) {
                }
                else if (FindProperty(doc.RootElement, "quantity") is { } el2 && TryGetInt(el2, out count)) {
                }
                else {
                    logger?.LogWarning("[MakeShip] Unrecognized pledge count response for '{Name}': {Body}",
                        tracking.Name, Truncate(body, 200));
                    return false;
                }
            }
            catch (JsonException) {
                logger?.LogWarning("[MakeShip] Unrecognized pledge count response for '{Name}': {Body}",
                    tracking.Name, Truncate(body, 200));
                return false;
            }

        tracking.Orders = count;
        return true;
    }

    private static string Truncate(string value, int max) {
        return value.Length <= max ? value : value[..max] + "...";
    }

    // one unit each per supporter name
    private void RaiseNewOrderEvents(MakeShipTracking tracking, int fromCount, int toCount) {
        int delta = toCount - fromCount;
        List<(string Id, string Username)> named = TakeQueuedSupporters(tracking.Id, delta);
        foreach ((string supporterId, string username) in named)
            RaiseOrderEvent(tracking,
                Utils.CreateGuidFromUniqueString($"makeship-{tracking.Id}-supporter-{supporterId}"), username, 1);

        int remaining = delta - named.Count;
        if (remaining > 0) {
            string unit = UnitTypeFromTracking(tracking);
            RaiseOrderEvent(tracking,
                Utils.CreateGuidFromUniqueString($"makeship-{tracking.Id}-{fromCount + named.Count}-{toCount}"),
                $"New MakeShip {(remaining > 1 ? unit : unit.TrimEnd('s'))}!", remaining);
        }

        if (logger != null && logger.IsEnabled(LogLevel.Debug))
            logger?.LogDebug("[MakeShip] {Count} new {Unit} for '{Name}' ({From} -> {To}), {Named} named",
                delta, UnitTypeFromTracking(tracking), tracking.Name, fromCount, toCount, named.Count);
    }

    private static string UnitTypeFromTracking(MakeShipTracking tracking) {
        return tracking.ProductType == MakeShipProductType.Petition ? "pledges" : "sales";
    }

    private static void RaiseOrderEvent(MakeShipTracking tracking, Guid id, string user, int amount) {
        SubathonEvents.RaiseSubathonEventCreated(new SubathonEvent {
            Id = id,
            Source = SubathonEventSource.MakeShip,
            EventType = tracking.ProductType == MakeShipProductType.Petition
                ? SubathonEventType.MakeShipPledge
                : SubathonEventType.MakeShipSale,
            EventTypeMeta = tracking.Name,
            User = user,
            Currency = UnitTypeFromTracking(tracking),
            Value = $"{amount}",
            Amount = amount,
            TertiaryValue = tracking.Name,
            EventTimestamp = DateTime.Now
        });
    }

    public static void Simulate(string name, bool isPetition, int count) {
        if (string.IsNullOrWhiteSpace(name)) name = "Test Plush";
        if (count <= 0) count = 1;
        SubathonEventType eventType = isPetition ? SubathonEventType.MakeShipPledge : SubathonEventType.MakeShipSale;
        string unit = isPetition ? "pledges" : "sales";

        SubathonEvents.RaiseSubathonEventCreated(new SubathonEvent {
            Source = SubathonEventSource.Simulated,
            EventType = eventType,
            EventTypeMeta = name.Trim(),
            User = count > 1 ? $"New MakeShip {unit}!" : "MakeShip Supporter",
            Currency = unit,
            Value = $"{count}",
            Amount = count,
            TertiaryValue = name.Trim(),
            EventTimestamp = DateTime.Now
        });
    }

    private void BroadcastStatus(bool force = false) {
        List<MakeShipTracking> trackings = MakeShipTrackingRegistry.All();
        int tracked = trackings.Count(IsTracked);
        int blocked = trackings.Count(t => t.Blocked);
        bool status = _running && tracked > 0 && blocked == 0;
        string name = trackings.Count == 0 ? ""
            : blocked > 0 ? $"{tracked}/{trackings.Count} tracked, {blocked} errors"
            : $"{tracked}/{trackings.Count} tracked";

        if (!force && status == _lastBroadcastStatus && name == _lastBroadcastName) return;
        _lastBroadcastStatus = status;
        _lastBroadcastName = name;

        IntegrationEvents.RaiseConnectionUpdate(
            SubathonEventSource.MakeShip,
            nameof(SubathonEventSource.MakeShip),
            status,
            name,
            trackings.Count > 0);
    }

    private async Task<string?> GetStringAsync(MakeShipTracking tracking, string url, CancellationToken ct) {
        using HttpClient client = httpClientFactory.CreateClient(nameof(MakeShipService));
        client.Timeout = HttpTimeout;
        try {
            HttpResponseMessage response = await client.GetAsync(url, ct);
            if (response.StatusCode == HttpStatusCode.Forbidden) {
                tracking.Blocked = true;
                if (logger != null && logger.IsEnabled(LogLevel.Debug)) {
                    string headers = string.Join("; ", response.Headers.Concat(response.Content.Headers)
                        .Select(h => $"{h.Key}: {string.Join(",", h.Value)}"));
                    string body = await response.Content.ReadAsStringAsync(ct);
                    logger?.LogDebug("[MakeShip] Forbidden (403) from {Url}. Headers: {Headers}. Body: {Body}",
                        url, headers, Truncate(body, 500));
                }
                else {
                    logger?.LogWarning("[MakeShip] Forbidden (403) from {Url}", url);
                }

                return null;
            }

            if (!response.IsSuccessStatusCode) {
                logger?.LogDebug("[MakeShip] {Status} from {Url}", response.StatusCode, url);
                return null;
            }

            return await response.Content.ReadAsStringAsync(ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            logger?.LogDebug("[MakeShip] Timeout fetching {Url}", url);
            return null;
        }
        catch (HttpRequestException ex) {
            logger?.LogDebug(ex, "[MakeShip] Request failed for {Url}", url);
            return null;
        }
    }

    private static string? MatchFirst(string input, params Regex[] regexes) {
        return (from regex in regexes select regex.Match(input) 
            into match where match.Success select match.Groups[1].Value).FirstOrDefault();
    }

    private static JsonElement? FindProperty(JsonElement element, string name, int depth = 3) {
        if (element.ValueKind != JsonValueKind.Object || depth < 0) return null;
        if (element.TryGetProperty(name, out JsonElement direct)) return direct;
        foreach (JsonProperty child in element.EnumerateObject().Where(
                     child => child.Value.ValueKind == JsonValueKind.Object)) {
            if (FindProperty(child.Value, name, depth - 1) is { } found) return found;
        }

        return null;
    }

    private static bool TryGetInt(JsonElement element, out int value) {
        value = 0;
        return element.ValueKind switch {
            JsonValueKind.Number => element.TryGetInt32(out value),
            JsonValueKind.String => int.TryParse(element.GetString(), out value),
            _ => false
        };
    }

    private readonly record struct PageData(
        string ProductId,
        string? Title,
        bool IsPetition,
        int? Pledges,
        string? Handle,
        int? TotalSold);

    [ExcludeFromCodeCoverage]
    public sealed class FingerprintHandler : HttpMessageHandler {
        private readonly Session _session = new(
            OperatingSystem.IsWindows() ? Presets.ChromeLatestWindows
            : OperatingSystem.IsMacOS() ? Presets.ChromeLatestMacOS
            : OperatingSystem.IsLinux() ? Presets.ChromeLatestLinux
            : Presets.ChromeLatest);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken ct) {
            if (request.Method != HttpMethod.Get)
                throw new NotSupportedException($"{nameof(FingerprintHandler)} only sends GET requests");

            Response reply;
            try {
                reply = await _session.GetAsync(request.RequestUri!.ToString(), cancellationToken: ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) {
                throw new HttpRequestException(ex.Message, ex);
            }

            return new HttpResponseMessage((HttpStatusCode)reply.StatusCode) {
                Content = new StringContent(reply.Text ?? ""),
                RequestMessage = request
            };
        }

        protected override void Dispose(bool disposing) {
            if (disposing) _session.Dispose();
            base.Dispose(disposing);
        }
    }
}