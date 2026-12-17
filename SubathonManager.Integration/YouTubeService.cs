using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SubathonManager.Core;
using SubathonManager.Core.Enums;
using SubathonManager.Core.Events;
using SubathonManager.Core.Interfaces;
using SubathonManager.Core.Models;
using SubathonManager.Services;
using YTLiveChat.Contracts;
using YTLiveChat.Contracts.Models;
using YTLiveChat.Contracts.Services;
using YTLiveChat.Services;

// ReSharper disable NullableWarningSuppressionIsUsed

namespace SubathonManager.Integration;

public class YouTubeService : IDisposable, IAppService {
    private readonly IConfig _config;
    private readonly HttpClient _httpClient;

    private readonly ILogger? _logger;
    private readonly int _pollTime = 1500;

    private readonly Utils.ServiceReconnectState _reconnectState =
        new(TimeSpan.FromSeconds(5), 100, TimeSpan.FromMinutes(2));

    private readonly IYTLiveChat _ytLiveChat;

    private int _canonicalLinkErrorCount;
    private bool _disposed;
    private string? _ytHandle;
    public bool Running;

    public YouTubeService(ILogger<YouTubeService>? logger, IConfig config, ILogger<YTHttpClient>? httpClientLogger,
        ILogger<YTLiveChat.Services.YTLiveChat>? chatLogger) {
#pragma warning disable CS0618

        _logger = logger;
        _config = config;
        var options = new YTLiveChatOptions {
            RequestFrequency = _pollTime,
            EnableContinuousLivestreamMonitor = true, // having upcoming streams will report as true
            LiveCheckFrequency = 10 * 1000
        };

        _httpClient ??= new HttpClient {
            BaseAddress = new Uri(options.YoutubeBaseUrl)
        };

        var ytHttpClient = new YTHttpClient(_httpClient, httpClientLogger);
        _ytLiveChat = new YTLiveChat.Services.YTLiveChat(options, ytHttpClient, chatLogger);

        _ytLiveChat.InitialPageLoaded += OnInitialPageLoaded;
        _ytLiveChat.ChatReceived += OnChatReceived;
        _ytLiveChat.ChatStopped += OnChatStopped;
        _ytLiveChat.ErrorOccurred += OnErrorOccurred;
        //_ytLiveChat.LivestreamStarted += OnStreamStart;
        _ytLiveChat.BannerAdded += OnBanner;
        _ytLiveChat.LivestreamEnded += OnStreamEnd;
        _ytLiveChat.GiftReceived += OnJewelsGift;

#pragma warning restore CS0618
    }

    public Task StartAsync(CancellationToken cancellationToken = default) {
        Start(null);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default) {
        Running = false;
        Dispose();
        return Task.CompletedTask;
    }

    [ExcludeFromCodeCoverage]
    public void Dispose() {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    public bool Start(string? handle) {
        Running = false;
        _reconnectState.Reset();

        _ytHandle = handle ?? _config.Get("YouTube", "Handle")!;
        bool configured = !string.IsNullOrWhiteSpace(_ytHandle) && _ytHandle.Trim() != "@";
        IntegrationEvents.RaiseConnectionUpdate(SubathonEventSource.YouTube, "Chat", Running, "None", configured);

        if (!configured) {
            _logger?.LogInformation("YouTube Service not connected to any channel. Not running.");
            return Running;
        }

        if (!_ytHandle.StartsWith('@')) _ytHandle = "@" + _ytHandle;
        _logger?.LogInformation("Youtube Service Starting for {Handle}", _ytHandle);

        IntegrationEvents.RaiseConnectionUpdate(SubathonEventSource.YouTube, "Chat", Running, _ytHandle!);
        _ytLiveChat.Start(_ytHandle, overwrite: true);
        return true;
    }

    // private void OnStreamStart(object? sender, LivestreamStartedEventArgs e)
    // {
    //     Console.WriteLine("----------------------YT Live Stream Started");
    // }

    [ExcludeFromCodeCoverage]
    private async void OnStreamEnd(object? sender, LivestreamEndedEventArgs e) {
        _logger?.LogDebug("YT Stream has ended");
        await Task.Delay(2000);
        if (_reconnectState.IsReconnecting() && _reconnectState.Retries < _reconnectState.MaxRetries) {
            _logger?.LogInformation("YT Cancelling reconnects. Stream verified as ended. Attempting last try.");
            _reconnectState.Retries = _reconnectState.MaxRetries - 1;
        }
    }

    private void OnInitialPageLoaded(object? sender, InitialPageLoadedEventArgs e) {
        Running = true;
        _reconnectState.Reset();
        _reconnectState.Cts?.Cancel();
        IntegrationEvents.RaiseConnectionUpdate(SubathonEventSource.YouTube, "Chat", Running, _ytHandle!);
        _logger?.LogInformation($"Successfully loaded YouTube Live ID: {e.LiveId}");
    }

    private void OnChatStopped(object? sender, ChatStoppedEventArgs e) {
        Running = false;
        _logger?.LogWarning("YT Chat stopped");
        IntegrationEvents.RaiseConnectionUpdate(SubathonEventSource.YouTube, "Chat", Running, _ytHandle!);
        TryReconnectLoop();
    }

    private void OnBanner(object? sender, BannerAddedEventArgs e) {
        if (e.Banner.BannerType != BannerType.CrossChannelRedirect ||
            e.Banner is not CrossChannelRedirectBannerItem banner) return;
        if (banner.RedirectType != CrossChannelRedirectType.Raid) return;

        string channel = banner.RedirectChannelHandle.Replace("@", "");

        var subathonEvent = new SubathonEvent {
            Source = SubathonEventSource.YouTube,
            EventType = SubathonEventType.YouTubeRedirect,
            Value = "",
            User = channel,
            Amount = 1
        };
        SubathonEvents.RaiseSubathonEventCreated(subathonEvent);
    }

    private void OnErrorOccurred(object? sender, ErrorOccurredEventArgs e) {
        Exception? ex = e.GetException();
        Running = false;

        if (ex?.Message.Contains("canonical link not found", StringComparison.OrdinalIgnoreCase) == true) {
            if (_canonicalLinkErrorCount == 0)
                _logger?.LogWarning(
                    "YouTube stream is offline? (canonical link not found)."
                );

            _canonicalLinkErrorCount++;
        }
        else {
            var msg = "YT Error Occured";
            if (ex != null && ex.Message.Contains("Initial Continuation token not found")) {
                msg += " - Initial Continuation token not found";
                _logger?.LogWarning(msg);
            }
            else {
                _logger?.LogWarning(ex, "YT Error Occurred");
            }
        }

        IntegrationEvents.RaiseConnectionUpdate(SubathonEventSource.YouTube, "Chat", Running, _ytHandle!);
    }
    
    private void OnJewelsGift(object? sender, GiftReceivedEventArgs e) {
        if (string.IsNullOrWhiteSpace(_ytHandle) || _ytHandle == "@")
            return;

        GiftItem gift = e.Gift;
        int amount = gift.JewelAmount ?? 0;
        if (amount <= 0) return;
        
        string user = gift.AuthorHandle.Replace("@", "");
        if (string.IsNullOrWhiteSpace(user)) return;

        string giftName = gift.GiftImageName ?? "Jewels";

        SubathonEvent subathonEvent = new() {
            User = user,
            Currency = "jewels",
            Value = $"{amount}",
            Source = SubathonEventSource.YouTube,
            EventType = SubathonEventType.YouTubeJewels,
            Id = Utils.CreateGuidFromUniqueString(gift.Id),
            SecondaryValue = giftName
        };
        
        SubathonEvents.RaiseSubathonEventCreated(subathonEvent);
    }

    private void OnChatReceived(object? sender, ChatReceivedEventArgs e) {
        if (string.IsNullOrWhiteSpace(_ytHandle) || _ytHandle == "@")
            return;

        if (!Running) {
            IntegrationEvents.RaiseConnectionUpdate(SubathonEventSource.YouTube, "Chat", true, _ytHandle!);
            _reconnectState.Cts?.Cancel();
            _reconnectState.Reset();
        }

        Running = true;
        _canonicalLinkErrorCount = 0;

        ChatItem item = e.ChatItem;

        if (item.Timestamp.DateTime.ToLocalTime() <
            DateTime.Now - TimeSpan.FromMinutes(3))
            // only if it's not older than 3 min,
            // to avoid reparsing old events that had new id's
            return;

        string user = item.Author.Name.Replace("@", "");
        if (item.Superchat != null) {
            if (item.IsTicker)
                return;
            string currency = string.IsNullOrWhiteSpace(item.Superchat.Currency) ? "USD" : item.Superchat.Currency.ToUpper().Trim();
            string raw = item.Superchat.AmountString.Trim();

            if (currency == "USD" && !raw.StartsWith('$')) // Parsed incorrectly
                currency = Utils.TryParseCurrency(raw);

            if (currency is "" or "???") {
                var message = $"Unknown currency detected: From: {user},  {item.Superchat.AmountString}";
                ErrorMessageEvents.RaiseErrorEvent("WARN", nameof(SubathonEventType.YouTubeSuperChat),
                    message, item.Timestamp.DateTime.ToLocalTime());
                _logger?.LogWarning(message);
            }

            SubathonEvent subathonEvent = new() {
                User = user,
                Currency = $"{currency}".Trim().ToUpper(),
                Value = string.Create(CultureInfo.InvariantCulture, $"{item.Superchat.AmountValue}"),
                Source = SubathonEventSource.YouTube,
                EventType = SubathonEventType.YouTubeSuperChat,
                Id = Utils.CreateGuidFromUniqueString(item.Id),
                EventTimestamp = item.Timestamp.DateTime.ToLocalTime()
            };
            SubathonEvents.RaiseSubathonEventCreated(subathonEvent);
            return;
        }

        if (item.MembershipDetails != null) {
            if (item.IsTicker)
                return;
            SubathonEvent subathonEvent = new() {
                Source = SubathonEventSource.YouTube,
                Id = Guid.TryParse(item.Id, out Guid gid) ? gid : Utils.CreateGuidFromUniqueString(item.Id),
                EventTimestamp = item.Timestamp.DateTime.ToLocalTime()
            };

            MembershipDetails? details = item.MembershipDetails;
            string tier = details.HeaderSubtext ?? details.LevelName;
            if (string.IsNullOrWhiteSpace(tier))
                tier = details.LevelName;
            subathonEvent.Value = tier;
            subathonEvent.Currency = "member";

            if (tier.Contains("new", StringComparison.CurrentCultureIgnoreCase) &&
                details.EventType == MembershipEventType.Unknown)
                details.EventType = MembershipEventType.New;

            switch (details.EventType) {
                case MembershipEventType.Milestone: // essentially a resub
                    subathonEvent.EventType = SubathonEventType.YouTubeMembership;
                    tier = details.LevelName;
                    if (tier.Equals("Member", StringComparison.OrdinalIgnoreCase))
                        tier = details.HeaderSubtext ?? "DEFAULT";
                    break;
                case MembershipEventType.GiftPurchase:
                    subathonEvent.EventType = SubathonEventType.YouTubeGiftMembership;
                    user = details.GifterUsername?.Replace("@", "") ?? user;
                    subathonEvent.Amount = details.GiftCount ?? 1;
                    // always based from a 4.99 tier is gifted? either way, is never provided options. Let user customize
                    tier = "DEFAULT";
                    break;
                case MembershipEventType.GiftRedemption:
                    // NEVER PROCESS THIS
                    return;
                case MembershipEventType.New:
                    subathonEvent.EventType = SubathonEventType.YouTubeMembership;
                    tier = details.LevelName;
                    break;
                default:
                    subathonEvent.EventType = SubathonEventType.YouTubeMembership;
                    break;
            }

            subathonEvent.User = user;

            if (tier.Equals("Member", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(tier))
                tier = "DEFAULT";
            if (tier.StartsWith("Upgraded membership to")) // upgrade type
            {
                // levelname might be correct here, but incredibly hard to test
                tier = tier.Replace("Upgraded membership to", "");
                tier = tier[..^1]; // remove end ! 
            }

            subathonEvent.Value = tier.Trim();
            subathonEvent.EventTypeMeta = tier.Trim();

            SubathonEvents.RaiseSubathonEventCreated(subathonEvent);
            return;
        }

        string messagePreview = string.Join("", item.Message.Select(p => p.ToString()));
        if (messagePreview.StartsWith('!'))
            CommandService.ChatCommandRequest(SubathonEventSource.YouTube, messagePreview, user,
                item.IsOwner, item.IsModerator, false,
                item.Timestamp.DateTime.ToLocalTime(), Utils.CreateGuidFromUniqueString(item.Id),
                userData: JsonSerializer.Serialize(new {
                    user_id = item.Author.ChannelId,
                    display_name = item.Author.Name,
                    avatar = item.Author.Thumbnail?.Url,
                    badge = item.Author.Badge?.Label,
                    is_member = item.IsMembership,
                    is_verified = item.IsVerified,
                    message_id = item.Id
                }));
        else if (user.Equals("blerp", StringComparison.OrdinalIgnoreCase)
                 && _config.GetBool("Extensions", "Blerp.Enabled", true))
            BlerpChatService.ParseMessage(messagePreview, SubathonEventSource.YouTube);
    }

    private void TryReconnectLoop() {
        if (string.IsNullOrWhiteSpace(_ytHandle) || _ytHandle.Trim() == "@")
            return;

        _ = Task.Run(ReconnectWithBackoffAsync);
    }

    [ExcludeFromCodeCoverage]
    private async Task ReconnectWithBackoffAsync() {
        if (string.IsNullOrWhiteSpace(_ytHandle) || _ytHandle.Trim() == "@")
            return;

        await _reconnectState.RunAsync("YT", SubathonEventSource.YouTube,
            () => !Running && _ytHandle?.Trim() != "@" && !string.IsNullOrWhiteSpace(_ytHandle),
            _ => {
                if (!Running && !string.IsNullOrWhiteSpace(_ytHandle))
                    _ytLiveChat.Start(_ytHandle, overwrite: true);
                return Task.CompletedTask;
            },
            _logger, "YouTube reconnect failed after maximum retries.");
    }

    [ExcludeFromCodeCoverage]
    protected virtual void Dispose(bool disposing) {
        if (_disposed) return;
        if (disposing) {
            _reconnectState.Dispose();
            _ytLiveChat.Stop();
            _ytLiveChat.InitialPageLoaded -= OnInitialPageLoaded;
            _ytLiveChat.GiftReceived -= OnJewelsGift;
            _ytLiveChat.ChatReceived -= OnChatReceived;
            _ytLiveChat.ChatStopped -= OnChatStopped;
            _ytLiveChat.BannerAdded -= OnBanner;
            _ytLiveChat.ErrorOccurred -= OnErrorOccurred;
            _ytLiveChat.Dispose();
            _httpClient.Dispose();
        }

        _disposed = true;
    }

    public static void SimulateSuperChat(string value = "10.00", string currency = "USD") {
        if (!Utils.TryParseAmount(value, out double val))
            return;

        var subathonEvent = new SubathonEvent {
            User = "SYSTEM",
            Currency = currency,
            Value = value,
            Source = SubathonEventSource.Simulated,
            EventType = SubathonEventType.YouTubeSuperChat
        };
        SubathonEvents.RaiseSubathonEventCreated(subathonEvent);
    }

    public static void SimulateJewels(int jewelsCount = 100) {
        var subathonEvent = new SubathonEvent {
            Source = SubathonEventSource.Simulated,
            EventType = SubathonEventType.YouTubeJewels,
            User = "SYSTEM",
            Currency = "jewels",
            Value = $"{jewelsCount}",
            SecondaryValue = "Jewels-Gift"
        };
        SubathonEvents.RaiseSubathonEventCreated(subathonEvent);
    }

    public static void SimulateMembership(string tier = "DEFAULT") {
        var subathonEvent = new SubathonEvent {
            Source = SubathonEventSource.Simulated,
            Currency = "member",
            EventType = SubathonEventType.YouTubeMembership,
            Value = tier,
            User = "SYSTEM"
        };
        SubathonEvents.RaiseSubathonEventCreated(subathonEvent);
    }

    public static void SimulateGiftMemberships(int amount) {
        var tier = "DEFAULT";
        var subathonEvent = new SubathonEvent {
            Source = SubathonEventSource.Simulated,
            Currency = "member",
            EventType = SubathonEventType.YouTubeGiftMembership,
            Value = tier,
            EventTypeMeta = tier,
            User = "SYSTEM",
            Amount = amount
        };
        SubathonEvents.RaiseSubathonEventCreated(subathonEvent);
    }

    public static void SimulateRaid() {
        var subathonEvent = new SubathonEvent {
            Source = SubathonEventSource.Simulated,
            Currency = "",
            EventType = SubathonEventType.YouTubeRedirect,
            Value = "",
            User = "SYSTEM",
            Amount = 1
        };
        SubathonEvents.RaiseSubathonEventCreated(subathonEvent);
    }
}