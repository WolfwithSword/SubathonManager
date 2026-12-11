using DevTunnels.Client;
using DevTunnels.Client.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using SubathonManager.Core;
using SubathonManager.Core.Http;
using SubathonManager.Core.Interfaces;
using SubathonManager.Core.Security;
using SubathonManager.Core.Security.Interfaces;
using SubathonManager.Data;
using SubathonManager.Integration;
using SubathonManager.Server;
using SubathonManager.Services;

namespace SubathonManager.UI.Services;

public static class ServiceRegistration {
    public static void SetupInfrastructure(this IServiceCollection services) {
        services.AddLogging(ConfigureLogging);
        services.AddSingleton<IConfig, Config>();
        services.AddPooledDbContextFactory<AppDbContext>(ConfigureDatabase);
        services.AddSingleton<ServiceManager>();
    }

    public static void SetupCoreServices(this IServiceCollection services) {
        services.AddSingleton<TimerService>();
        services.AddSingleton<ITimerService>(sp => sp.GetRequiredService<TimerService>());
        services.AddHttpClient(nameof(CurrencyService)).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton(BuildCurrencyService);
        services.AddSingleton<EventService>();
        services.AddSingleton<WebServer>();
        services.AddSingleton<PromptOrchestratorService>();
        services.AddSingleton<WheelSpinTriggerService>();
        services.AddSingleton<SubathonTimerService>();
        services.AddSingleton<ActionService>();
        services.AddSingleton<TelemetryService>();

        services.AddHttpClient(nameof(OAuthService)).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<OAuthService>();

        if (OperatingSystem.IsWindows())
            services.AddSingleton<ISecureStorage, DpapiSecureStorage>();
        else
            services.AddSingleton<ISecureStorage, AesFileSecureStorage>();
    }

    public static void AddIntegrations(this IServiceCollection services) {
        // Platforms ///
        services.AddSingleton<TwitchService>();
        services.AddSingleton<YouTubeService>();
        services.AddSingleton<PicartoService>();

        // Auxiliary //
        services.AddSingleton<StreamElementsService>();
        services.AddSingleton<StreamLabsService>();

        // Order Sales //
        services.AddSingleton<GoAffProService>();
        services.AddHttpClient(nameof(MakeShipService)).SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new FingerprintHandler());
        services.AddSingleton<MakeShipService>();
        services.AddHttpClient(nameof(JuniperService)).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<JuniperService>();

        // Webhooks (shared tunnel infrastructure) //
        string wingetPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WinGet", "Links", "devtunnel.exe");
        if (File.Exists(wingetPath))
            services.Configure<DevTunnelsClientOptions>(opts => { opts.CliPathOverride = wingetPath; });

        services.AddDevTunnelsClient();
        services.AddSingleton<DevTunnelsService>();

        // Webhooks //
        services.AddHttpClient(nameof(KoFiService)).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<KoFiService>();
        services.AddSingleton<IWebhookIntegration>(sp => sp.GetRequiredService<KoFiService>());
        services.AddSingleton<FourthWallService>();
        services.AddSingleton<IWebhookIntegration>(sp => sp.GetRequiredService<FourthWallService>());
        services.AddHttpClient(nameof(PatreonService)).SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler(sp =>
                // logging handler is so client logs responses instead of null return
                new PatreonService.ErrorLoggingHandler(sp.GetService<ILogger<PatreonService>>()));
        services.AddSingleton<PatreonService>();
        services.AddSingleton<IWebhookIntegration>(sp => sp.GetRequiredService<PatreonService>());
        services.AddSingleton<ThroneService>();
        services.AddSingleton<IWebhookIntegration>(sp => sp.GetRequiredService<ThroneService>());

        // Stream Extensions //
        services.AddHttpClient(nameof(TipeeeStreamService)).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<TipeeeStreamService>();
        services.AddHttpClient(nameof(TangiaService)).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<TangiaService>();
        services.AddHttpClient(nameof(TreatStreamService)).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<TreatStreamService>();

        // Other //
        services.AddSingleton<PallyService>();
        services.AddSingleton<TiltifyService>();
        
        services.AddHttpClient(nameof(DiscordWebhookService)).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<DiscordWebhookService>();
        
        // External Software
        services.AddSingleton<OBSService>();
        services.AddSingleton<IActionStepRunner>(sp => sp.GetRequiredService<OBSService>());
        services.AddSingleton<VTSService>();
        services.AddSingleton<IActionStepRunner>(sp => sp.GetRequiredService<VTSService>());
        services.AddHttpClient(nameof(MixItUpService)).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<MixItUpService>();
        services.AddSingleton<IActionStepRunner>(sp => sp.GetRequiredService<MixItUpService>());
        services.AddHttpClient(nameof(StreamerBotService)).SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<StreamerBotService>();
        services.AddSingleton<IActionStepRunner>(sp => sp.GetRequiredService<StreamerBotService>());
    }

    private static void ConfigureLogging(ILoggingBuilder builder) {
        builder.ClearProviders();
        builder.AddProvider(new RotatingFileLoggerProvider("data/logs"));
        builder.AddSimpleConsole(options => {
            options.TimestampFormat = "yyyy-MM-dd HH:mm:ss.fff ";
            options.SingleLine = true;
            options.IncludeScopes = false;
        });
        builder.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Error);
        builder.AddFilter("StreamLabs.SocketClient", LogLevel.Warning);
        builder.AddFilter("Microsoft.Extensions.Http", LogLevel.Warning);
        builder.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
        builder.AddFilter("YTLiveChat", LogLevel.Warning);
        builder.AddFilter("YTLiveChat.Services.YTLiveChat", LogLevel.Error);
        builder.AddFilter<ConsoleLoggerProvider>(
            "YTLiveChat",
            LogLevel.Critical);
        builder.SetMinimumLevel(ServiceManager.AppVersion.Contains("dev") ? LogLevel.Debug : LogLevel.Information);
    }

    private static void ConfigureDatabase(IServiceProvider sp, DbContextOptionsBuilder options) {
        string dbPath = Config.DatabasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        options.UseAppSqlite(dbPath);
    }

    private static CurrencyService BuildCurrencyService(IServiceProvider sp) {
        return new CurrencyService(sp.GetRequiredService<ILogger<CurrencyService>>(),
            sp.GetRequiredService<IConfig>(),
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(CurrencyService)));
    }
}