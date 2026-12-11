using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging;
using Moq;
using SubathonManager.Core.Enums;
using SubathonManager.Core.Events;
using SubathonManager.Core.Interfaces;
using SubathonManager.Core.Models;
using SubathonManager.Integration;
using SubathonManager.Tests.Utility;

namespace SubathonManager.Tests.IntegrationUnitTests;

[Collection("GlobalState")]
public class MakeShipServiceTests {
    private const string PetitionUrl = "https://www.makeship.com/petitions/cool-plush";
    private const string CampaignUrl = "https://www.makeship.com/products/cool-jumbo-plush";
    private const string PetitionProductId = "1234567890123";
    private const string CampaignProductId = "98765432111220";

    private const string PetitionRoute = "/petitions/[handle]";
    private const string CampaignRoute = "/products/[handle]";

    public MakeShipServiceTests() {
        typeof(IntegrationEvents)
            .GetField("ConnectionUpdated", BindingFlags.Static | BindingFlags.NonPublic)
            ?.SetValue(null, null);
        typeof(MakeShipTrackingRegistry)
            .GetField("TrackingUpdated", BindingFlags.Static | BindingFlags.NonPublic)
            ?.SetValue(null, null);
        MakeShipTrackingRegistry.Initialize([]);
    }

    private static MakeShipService MakeService(RoutedHttpHandler handler, bool showSupporterNames = true) {
        var logger = new Mock<ILogger<MakeShipService>>();
        var mock = new Mock<IHttpClientFactory>();
        mock.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler));
        IConfig config = MockConfig.MakeMockConfig(new Dictionary<(string, string), string> {
            { ("MakeShip", MakeShipService.ShowSupporterNamesKey), $"{showSupporterNames}" }
        });
        return new MakeShipService(logger.Object, mock.Object, null, config);
    }

    private static RoutedHttpHandler WithSupporters(RoutedHttpHandler handler, params string[] ids) {
        string entries = string.Join(",", ids.Select(id =>
            $$"""{"id":"{{id}}","username":"user-{{id}}","firstOrderTime":"2026-12-10T21:04:25Z"}"""));
        handler[$"https://storefront.makeship.com/petitions/{PetitionProductId}/supporters"] =
            (HttpStatusCode.OK, $"[{entries}]");
        return handler;
    }

    private static string PageHtml(string productId, string route, string title, int? pledges = null,
        string handle = "cool-plush", int? totalSold = null) {
        string progress = pledges is { } count
            ? $$""","salesProgress":{"totalInventory":{{count}},"moqMet":false}"""
            : "";
        string metafields = totalSold is { } sold
            ? $$""","metafields":[null,{"key":"moq","value":"200"},{"key":"totalsold","value":"{{sold}}"}]"""
            : "";
        return $$$"""<html><script id="__NEXT_DATA__" type="application/json">{"props":{"pageProps":{"handle":"{{{handle}}}","product":{"id":"gid://shopify/Product/{{{productId}}}","title":"{{{title}}}"{{{metafields}}} }{{{progress}}} } },"page":"{{{route}}}"}</script></html>""";
    }

    private static RoutedHttpHandler PetitionHandler(int sales, int pledges, string name = "Cool Plush!") {
        return new RoutedHttpHandler {
            [PetitionUrl] = (HttpStatusCode.OK, PageHtml(PetitionProductId, PetitionRoute, "Cool Plush", pledges)),
            [$"https://api.preproduct.io/api/preproducts/{PetitionProductId}.json"] =
                (HttpStatusCode.OK, $$"""{"preproduct":{"name":"{{name}}","sales_actual":{{sales}} } }""")
        };
    }

    private static RoutedHttpHandler CampaignHandler(int? sales) {
        var handler = new RoutedHttpHandler {
            [CampaignUrl] = (HttpStatusCode.OK,
                PageHtml(CampaignProductId, CampaignRoute, "Cool Jumbo Plush", 0, "cool-jumbo-plush"))
        };
        handler[$"https://api.preproduct.io/api/preproducts/{CampaignProductId}.json"] = sales is { } count
            ? (HttpStatusCode.OK, $$"""{"sales_actual":{{count}}}""")
            : (HttpStatusCode.NoContent, null);
        return handler;
    }

    private static async Task<List<SubathonEvent>> CaptureEventsFromPoll(MakeShipService service,
        MakeShipTracking tracking) {
        typeof(SubathonEvents)
            .GetField("SubathonEventCreated", BindingFlags.Static | BindingFlags.NonPublic)
            ?.SetValue(null, null);

        var captured = new List<SubathonEvent>();

        void Handler(SubathonEvent e) {
            captured.Add(e);
        }

        SubathonEvents.SubathonEventCreated += Handler;
        try {
            await service.PollTrackingAsync(tracking, CancellationToken.None);
            return captured;
        }
        finally {
            SubathonEvents.SubathonEventCreated -= Handler;
        }
    }

    [Theory]
    [InlineData(PetitionUrl, MakeShipProductType.Petition)]
    [InlineData(CampaignUrl, MakeShipProductType.Campaign)]
    [InlineData("https://www.makeship.com/shop/some-plush", MakeShipProductType.Invalid)]
    [InlineData("https://example.com/petitions/whatever", MakeShipProductType.Invalid)]
    [InlineData("https://www.makeship.com/petitions/", MakeShipProductType.Invalid)]
    [InlineData("", MakeShipProductType.Invalid)]
    [InlineData(null, MakeShipProductType.Invalid)]
    public void ClassifyUrl_ReturnsExpectedType(string? url, MakeShipProductType expected) {
        Assert.Equal(expected, MakeShipTrackingRegistry.ClassifyUrl(url));
    }

    [Theory]
    [InlineData(PetitionUrl, "cool-plush")]
    [InlineData(PetitionUrl + "/", "cool-plush")]
    [InlineData(PetitionUrl + "?utm_source=x", "cool-plush")]
    [InlineData("", "")]
    public void GetSlug_ExtractsLastSegment(string url, string expected) {
        Assert.Equal(expected, MakeShipTrackingRegistry.GetSlug(url));
    }

    [Fact]
    public void GetDisplayNameFromSlug_TitleCasesSlug() {
        Assert.Equal("Cool Jumbo Plush", MakeShipTrackingRegistry.GetDisplayNameFromSlug(CampaignUrl));
        Assert.Equal("Cool Plush", MakeShipTrackingRegistry.GetDisplayNameFromSlug(PetitionUrl));
    }

    [Fact]
    public async Task Petition_FirstSync_ResolvesAndBaselinesWithoutEvents() {
        var tracking = new MakeShipTracking { Url = PetitionUrl };
        MakeShipTrackingRegistry.Upsert(tracking);
        MakeShipService service = MakeService(PetitionHandler(190, 190));

        List<SubathonEvent> events = await CaptureEventsFromPoll(service, tracking);

        Assert.Empty(events);
        Assert.Equal(MakeShipProductType.Petition, tracking.ProductType);
        Assert.Equal(PetitionProductId, tracking.ShopifyProductId);
        Assert.Equal("Cool Plush!", tracking.Name);
        Assert.Equal(190, tracking.Sales);
        Assert.Equal(190, tracking.Orders);
    }

    [Fact]
    public async Task Petition_ObservedPledgeIncrease_RaisesSingleEventWithDelta() {
        var tracking = new MakeShipTracking { Url = PetitionUrl };
        MakeShipTrackingRegistry.Upsert(tracking);
        MakeShipService service = MakeService(PetitionHandler(190, 190));

        await service.PollTrackingAsync(tracking, CancellationToken.None);

        List<SubathonEvent> events = await CaptureEventsFromPoll(
            MakeServiceReusingSync(service, PetitionHandler(191, 197)), tracking);

        SubathonEvent ev = Assert.Single(events);
        Assert.Equal(SubathonEventType.MakeShipPledge, ev.EventType);
        Assert.Equal(SubathonEventSource.MakeShip, ev.Source);
        Assert.Equal("7", ev.Value);
        Assert.Equal(7, ev.Amount);
        Assert.Equal("pledges", ev.Currency);
        Assert.Equal("Cool Plush!", ev.EventTypeMeta);
        Assert.Equal("Cool Plush!", ev.TertiaryValue);
        Assert.Equal(197, tracking.Orders);
        Assert.Equal(197, tracking.Sales);
    }

    [Fact]
    public async Task Petition_NoChange_RaisesNothing() {
        var tracking = new MakeShipTracking { Url = PetitionUrl };
        MakeShipTrackingRegistry.Upsert(tracking);
        MakeShipService service = MakeService(PetitionHandler(190, 190));

        await service.PollTrackingAsync(tracking, CancellationToken.None);
        List<SubathonEvent> events = await CaptureEventsFromPoll(service, tracking);

        Assert.Empty(events);
    }

    [Fact]
    public async Task Petition_AlreadyResolvedFromDb_FirstSyncIsStillBaseline() {
        var tracking = new MakeShipTracking {
            Url = PetitionUrl,
            Name = "Cool Plush!",
            ShopifyProductId = PetitionProductId,
            ProductType = MakeShipProductType.Petition,
            Sales = 150,
            Orders = 150
        };
        MakeShipTrackingRegistry.Upsert(tracking);
        MakeShipService service = MakeService(PetitionHandler(190, 197));

        List<SubathonEvent> events = await CaptureEventsFromPoll(service, tracking);

        Assert.Empty(events);
        Assert.Equal(197, tracking.Orders);

        List<SubathonEvent> second = await CaptureEventsFromPoll(
            MakeServiceReusingSync(service, PetitionHandler(190, 199)), tracking);
        SubathonEvent ev = Assert.Single(second);
        Assert.Equal(2, ev.Amount);
    }

    [Fact]
    public async Task Supporters_FirstSyncBaselines_ThenNewNamesOneEachAndRemainderBulk() {
        var tracking = new MakeShipTracking { Url = PetitionUrl };
        MakeShipTrackingRegistry.Upsert(tracking);
        MakeShipService service = MakeService(WithSupporters(PetitionHandler(190, 190), "b", "a"));

        List<SubathonEvent> first = await CaptureEventsFromPoll(service, tracking);
        Assert.Empty(first);

        List<SubathonEvent> events = await CaptureEventsFromPoll(
            MakeServiceReusingSync(service, WithSupporters(PetitionHandler(193, 193), "d", "c", "b", "a")), tracking);

        Assert.Equal(3, events.Count);
        Assert.Equal(["user-c", "user-d", "New MakeShip pledge!"], events.Select(e => e.User));
        Assert.All(events, e => Assert.Equal(1, e.Amount));
        Assert.All(events, e => Assert.Equal(SubathonEventType.MakeShipPledge, e.EventType));
        Assert.Equal(3, events.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public async Task Supporters_MoreNamesThanDelta_CarryToNextIncrease() {
        var tracking = new MakeShipTracking { Url = PetitionUrl };
        MakeShipTrackingRegistry.Upsert(tracking);
        MakeShipService service = MakeService(WithSupporters(PetitionHandler(190, 190), "a"));
        await service.PollTrackingAsync(tracking, CancellationToken.None);

        List<SubathonEvent> second = await CaptureEventsFromPoll(
            MakeServiceReusingSync(service, WithSupporters(PetitionHandler(191, 191), "c", "b", "a")), tracking);
        SubathonEvent named = Assert.Single(second);
        Assert.Equal("user-b", named.User);

        List<SubathonEvent> third = await CaptureEventsFromPoll(
            MakeServiceReusingSync(service, WithSupporters(PetitionHandler(192, 192), "c", "b", "a")), tracking);
        SubathonEvent carried = Assert.Single(third);
        Assert.Equal("user-c", carried.User);
    }

    [Fact]
    public async Task Supporters_Disabled_RaisesSingleBulkEvent() {
        var tracking = new MakeShipTracking { Url = PetitionUrl };
        MakeShipTrackingRegistry.Upsert(tracking);
        MakeShipService service = MakeService(WithSupporters(PetitionHandler(190, 190), "a"),
            showSupporterNames: false);
        await service.PollTrackingAsync(tracking, CancellationToken.None);

        RoutedHttpHandler handler = WithSupporters(PetitionHandler(192, 192), "c", "b", "a");
        List<SubathonEvent> events = await CaptureEventsFromPoll(MakeServiceReusingSync(service, handler), tracking);

        SubathonEvent ev = Assert.Single(events);
        Assert.Equal(2, ev.Amount);
        Assert.Equal("New MakeShip pledges!", ev.User);
        Assert.DoesNotContain(handler.Requests, url => url.Contains("/supporters"));
    }

    [Fact]
    public async Task Campaign_FirstSync_ResolvesAndBaselines() {
        var tracking = new MakeShipTracking { Url = CampaignUrl };
        MakeShipTrackingRegistry.Upsert(tracking);
        MakeShipService service = MakeService(CampaignHandler(800));

        List<SubathonEvent> events = await CaptureEventsFromPoll(service, tracking);

        Assert.Empty(events);
        Assert.Equal(MakeShipProductType.Campaign, tracking.ProductType);
        Assert.Equal(CampaignProductId, tracking.ShopifyProductId);
        Assert.Equal("Cool Jumbo Plush", tracking.Name);
        Assert.Equal(800, tracking.Sales);
        Assert.Equal(0, tracking.Orders);
    }

    [Fact]
    public async Task Campaign_SalesIncrease_RaisesOrderEventWithDelta() {
        var tracking = new MakeShipTracking { Url = CampaignUrl };
        MakeShipTrackingRegistry.Upsert(tracking);
        MakeShipService service = MakeService(CampaignHandler(800));
        await service.PollTrackingAsync(tracking, CancellationToken.None);

        List<SubathonEvent> events = await CaptureEventsFromPoll(
            MakeServiceReusingSync(service, CampaignHandler(805)), tracking);

        SubathonEvent ev = Assert.Single(events);
        Assert.Equal(SubathonEventType.MakeShipSale, ev.EventType);
        Assert.Equal("5", ev.Value);
        Assert.Equal(5, ev.Amount);
        Assert.Equal("sales", ev.Currency);
        Assert.Equal(805, tracking.Sales);
    }

    [Fact]
    public async Task Campaign_NoPreProduct_KeepsPledgesAndRaisesSalesToMatch() {
        var tracking = new MakeShipTracking { Url = CampaignUrl, Orders = 42, Sales = 10 };
        MakeShipTrackingRegistry.Upsert(tracking);
        MakeShipService service = MakeService(CampaignHandler(null));

        List<SubathonEvent> events = await CaptureEventsFromPoll(service, tracking);

        Assert.Empty(events);
        Assert.False(tracking.PollFailing);
        Assert.Equal(42, tracking.Orders);
        Assert.Equal(42, tracking.Sales);
    }

    [Fact]
    public async Task PetitionUrl_PageNowCampaign_SwitchesToCampaignAndProductUrl() {
        var tracking = new MakeShipTracking { Url = PetitionUrl, Orders = 200, Sales = 200 };
        MakeShipTrackingRegistry.Upsert(tracking);
        MakeShipService service = MakeService(new RoutedHttpHandler {
            [PetitionUrl] = (HttpStatusCode.OK,
                PageHtml(PetitionProductId, CampaignRoute, "Cool Plush", totalSold: 220))
        });

        await service.PollTrackingAsync(tracking, CancellationToken.None);

        Assert.Equal(MakeShipProductType.Campaign, tracking.ProductType);
        Assert.Equal(PetitionProductId, tracking.ShopifyProductId);
        Assert.Equal("https://www.makeship.com/products/cool-plush", tracking.Url);
        Assert.Equal(200, tracking.Orders);
        Assert.Equal(220, tracking.Sales);
    }

    [Fact]
    public async Task Campaign_Forbidden_MarksBlockedAndClearsOnRecovery() {
        var tracking = new MakeShipTracking { Url = CampaignUrl };
        MakeShipTrackingRegistry.Upsert(tracking);
        MakeShipService service = MakeService(new RoutedHttpHandler {
            [CampaignUrl] = (HttpStatusCode.Forbidden, null)
        });

        await service.PollTrackingAsync(tracking, CancellationToken.None);

        Assert.True(tracking.Blocked);
        Assert.True(tracking.PollFailing);

        await MakeServiceReusingSync(service, CampaignHandler(800))
            .PollTrackingAsync(tracking, CancellationToken.None);

        Assert.False(tracking.Blocked);
        Assert.False(tracking.PollFailing);
        Assert.Equal(800, tracking.Sales);
    }

    [Fact]
    public async Task Petition_ForbiddenOnPageResolve_MarksBlocked() {
        var tracking = new MakeShipTracking { Url = PetitionUrl };
        MakeShipTrackingRegistry.Upsert(tracking);
        MakeShipService service = MakeService(new RoutedHttpHandler {
            [PetitionUrl] = (HttpStatusCode.Forbidden, null)
        });

        await service.PollTrackingAsync(tracking, CancellationToken.None);

        Assert.True(tracking.Blocked);
        Assert.True(string.IsNullOrEmpty(tracking.ShopifyProductId));
    }

    [Fact]
    public async Task InvalidUrl_MarkedInvalidWithoutAnyHttpRequests() {
        var tracking = new MakeShipTracking { Url = "https://www.makeship.com/about" };
        MakeShipTrackingRegistry.Upsert(tracking);
        var handler = new RoutedHttpHandler();
        MakeShipService service = MakeService(handler);

        List<SubathonEvent> events = await CaptureEventsFromPoll(service, tracking);

        Assert.Empty(events);
        Assert.Equal(MakeShipProductType.Invalid, tracking.ProductType);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task PetitionPage_WithoutNextData_MarkedInvalidAfterConsecutiveFailures() {
        var tracking = new MakeShipTracking { Url = PetitionUrl };
        MakeShipTrackingRegistry.Upsert(tracking);
        var handler = new RoutedHttpHandler {
            [PetitionUrl] = (HttpStatusCode.OK, "<html><body>nope</body></html>")
        };
        MakeShipService service = MakeService(handler);

        await service.PollTrackingAsync(tracking, CancellationToken.None);
        Assert.Equal(MakeShipProductType.Unknown, tracking.ProductType);
        await service.PollTrackingAsync(tracking, CancellationToken.None);
        Assert.Equal(MakeShipProductType.Unknown, tracking.ProductType);

        await service.PollTrackingAsync(tracking, CancellationToken.None);
        Assert.Equal(MakeShipProductType.Invalid, tracking.ProductType);
    }

    [Fact]
    public void Simulate_Pledge_RaisesSimulatedEventWithQuantity() {
        SubathonEvent? ev =
            EventUtil.SubathonEventCapture.CaptureRequired(() => MakeShipService.Simulate("Test 123", true, 7));

        Assert.NotNull(ev);
        Assert.Equal(SubathonEventSource.Simulated, ev!.Source);
        Assert.Equal(SubathonEventType.MakeShipPledge, ev.EventType);
        Assert.Equal("7", ev.Value);
        Assert.Equal(7, ev.Amount);
        Assert.Equal("pledges", ev.Currency);
        Assert.Equal("Test 123", ev.EventTypeMeta);
        Assert.Equal("Test 123", ev.TertiaryValue);
    }

    [Fact]
    public void Simulate_Campaign_DefaultsNameAndClampsCount() {
        SubathonEvent? ev =
            EventUtil.SubathonEventCapture.CaptureRequired(() => MakeShipService.Simulate("  ", false, 0));

        Assert.NotNull(ev);
        Assert.Equal(SubathonEventType.MakeShipSale, ev!.EventType);
        Assert.Equal("1", ev.Value);
        Assert.Equal(1, ev.Amount);
        Assert.Equal("sales", ev.Currency);
        Assert.Equal("Test Plush", ev.EventTypeMeta);
        Assert.Equal("MakeShip Supporter", ev.User);
    }

    private static MakeShipService MakeServiceReusingSync(MakeShipService service, RoutedHttpHandler handler) {
        FieldInfo factoryField = typeof(MakeShipService)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .First(f => f.FieldType == typeof(IHttpClientFactory));
        var mock = new Mock<IHttpClientFactory>();
        mock.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler));
        factoryField.SetValue(service, mock.Object);
        return service;
    }

    private sealed class RoutedHttpHandler : HttpMessageHandler {
        private readonly Dictionary<string, (HttpStatusCode Status, string? Body)> _routes = new();
        public List<string> Requests { get; } = new();

        public (HttpStatusCode, string?) this[string urlPrefix] {
            set => _routes[urlPrefix] = value;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            var url = request.RequestUri!.ToString();
            Requests.Add(url);

            KeyValuePair<string, (HttpStatusCode Status, string? Body)> match =
                _routes.FirstOrDefault(r => url.StartsWith(r.Key, StringComparison.OrdinalIgnoreCase));
            if (match.Key == null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var response = new HttpResponseMessage(match.Value.Status);
            if (match.Value.Body != null)
                response.Content = new StringContent(match.Value.Body, Encoding.UTF8, "application/json");
            return Task.FromResult(response);
        }
    }
}