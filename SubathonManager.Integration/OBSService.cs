using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using OBSWebsocketDotNet;
using OBSWebsocketDotNet.Communication;
using OBSWebsocketDotNet.Types;
using SubathonManager.Core;
using SubathonManager.Core.Enums;
using SubathonManager.Core.Events;
using SubathonManager.Core.Interfaces;
using SubathonManager.Core.Objects;
using SubathonManager.Core.Security;
using SubathonManager.Core.Security.Interfaces;

// ReSharper disable NullableWarningSuppressionIsUsed

namespace SubathonManager.Integration;

[ExcludeFromCodeCoverage]
public sealed record ObsBrowserSourceCard(
    string SceneName,
    string ScenePath,
    int SceneItemId,
    string SourceName,
    string Url,
    int Width,
    int Height,
    bool Visible,
    bool? SrgbOff,
    Guid? RouteId);

[ExcludeFromCodeCoverage]
public partial class OBSService : IAppService, IActionStepRunner {
    [GeneratedRegex("SCRIPT_VERSION\\s*=\\s*\"([^\"]+)\"")]
    private static partial Regex ScriptVersionRegex();

    private const string HelperHotkeyName = "subathonmanager_apply_tweaks";
    private const string HelperVersionHotkeyPrefix = "subathonmanager_version_";
    private const string ManagedMarkerKey = "subathon_managed";
    private const string ScriptFileName = "subathonmanager.lua";
    private const string ScriptResourceName = "SubathonManager.Integration.obs.subathonmanager.lua";
    private static readonly TimeSpan ScriptCheckMinInterval = TimeSpan.FromSeconds(5);

    private static readonly Lazy<string?> ExpectedScriptVersionLazy = new(ReadEmbeddedScriptVersion);
    private readonly IConfig _config;
    private readonly ILogger? _logger;
    private readonly OBSWebsocket _obs = new();

    private readonly Utils.ServiceReconnectState _reconnectState =
        new(TimeSpan.FromSeconds(3), 1000, TimeSpan.FromSeconds(10), true);

    private readonly Lock _scriptCheckLock = new();
    private readonly ISecureStorage _secureStorage;
    private DateTime _lastScriptCheckedAt = DateTime.MinValue;
    private Task? _scriptCheckTask;

    private int _startupRefreshDone;

    private volatile bool _stopRequested;

    public OBSService(ILogger<OBSService>? logger, IConfig config, ISecureStorage secureStorage) {
        _logger = logger;
        _config = config;
        _secureStorage = secureStorage;

        _obs.Connected += OnConnected;
        _obs.Disconnected += OnDisconnected;
    }

    public bool Connected => _obs.IsConnected;

    public bool HelperScriptActive { get; private set; }

    // obs-websocket 5.8.0+, lua script becomes deprecated
    public bool NativeBlendMethod { get; private set; }

    public bool CanSetBlendMethod => NativeBlendMethod || HelperScriptActive;

    public string? HelperScriptVersion { get; private set; }

    public bool HelperScriptOutdated =>
        HelperScriptActive
        && ExpectedHelperScriptVersion != null
        && !string.Equals(HelperScriptVersion, ExpectedHelperScriptVersion, StringComparison.Ordinal);

    public static string? ExpectedHelperScriptVersion => ExpectedScriptVersionLazy.Value;

    public static string ScriptPath => Path.GetFullPath(Path.Combine("obs", ScriptFileName));

    public Task StartAsync(CancellationToken cancellationToken = default) {
        EnsureScriptFileOnDisk();
        _ = Task.Run(TryConnect, cancellationToken);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default) {
        _stopRequested = true;
        _reconnectState.Cts?.Cancel();
        if (_obs.IsConnected) _obs.Disconnect();
        return Task.CompletedTask;
    }

    public event Action<bool>? HelperScriptStatusChanged;

    public event Action? BrowserSourcesChanged;

    public Dictionary<string, Dictionary<string, int>> GetCanvases() {
        var canvases = new Dictionary<string, Dictionary<string, int>>();
        if (!_obs.IsConnected) return canvases;

        ObsVideoSettings? currentCanvas = _obs.GetVideoSettings();

        canvases.Add("Default", new Dictionary<string, int> {
            { "Width", currentCanvas.BaseWidth },
            { "Height", currentCanvas.BaseHeight }
        });

        ObsVersion? v = _obs.GetVersion();

        if (v.AvailableRequests.Contains("GetCanvasList"))
            try {
                var count = 1;
                foreach (JObject canvas in _obs.GetCanvasList()) {
#pragma warning disable CS8600
                    // Converting null literal or possible null value to non-nullable type.
                    string canvasName = (string)canvas["canvasName"] ?? $"Canvas {count}";
                    count++;

                    JToken? videoSettings = canvas["canvasVideoSettings"];
                    JToken? flags = canvas["canvasFlags"];
                    if ((bool)(flags?["MAIN"] ?? false)) canvases.Remove("Default");
                    canvases.Add(canvasName, new Dictionary<string, int> {
                        { "Width", (int)(videoSettings?["baseWidth"] ?? 1920) },
                        { "Height", (int)(videoSettings?["baseHeight"] ?? 1080) }
                    });
#pragma warning restore CS8600
                    // Converting null literal or possible null value to non-nullable type.
                }
            }
            catch (Exception ex) {
                _logger?.LogWarning(ex, "[OBSService] GetCanvasList request failed");
            }

        if (canvases.Count == 0)
            canvases.Add("Default", new Dictionary<string, int> {
                { "Width", currentCanvas.BaseWidth },
                { "Height", currentCanvas.BaseHeight }
            });

        return canvases;
    }

    public List<string> GetScenes() {
        return _obs.GetSceneList().Scenes
            .Select(s => s.Name)
            .ToList();
    }

    public string GetCurrentScene() {
        return _obs.GetCurrentProgramScene();
    }

    public void TryConnect() {
        string host = _config.Get("OBS", "Host", "localhost")!;
        string port = _config.Get("OBS", "Port", "4455")!;
        string? password = _secureStorage.GetOrDefault(StorageKeys.OBSWebSocketPassword, string.Empty);

        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(port)) return;

        _stopRequested = false;
        try {
            var url = $"ws://{host}:{port}";
            _obs.ConnectAsync(url, password);
        }
        catch (Exception ex) {
            if (_reconnectState.Retries < 3)
                _logger?.LogWarning(ex, "[OBSService] Connection attempt failed");
            else
                _logger?.LogDebug(ex, "[OBSService] Connection attempt failed");
        }

        _ = Task.Run(VerifyConnectionOrRetryAsync);
    }

    private async Task VerifyConnectionOrRetryAsync() {
        await Task.Delay(TimeSpan.FromSeconds(3));
        if (_stopRequested || _obs.IsConnected) return;
        await ReconnectWithBackoffAsync();
    }

    private void OnConnected(object? sender, EventArgs e) {
        _logger?.LogInformation("[OBSService] Connected");
        _reconnectState.Reset();
        _reconnectState.Cts?.Cancel();

        IntegrationEvents.RaiseConnectionUpdate(SubathonEventSource.OBS, "OBS", true, "WebSocket");

        _ = Task.Run(async () => {
            NativeBlendMethod = AvailableRequests().Contains("SetSceneItemBlendMethod");
            if (NativeBlendMethod) {
                _logger?.LogInformation("[OBSService] Native blend method requests available, helper script is not needed");
                HelperScriptStatusChanged?.Invoke(true);
                BroadcastHelperScriptStatus();
            }
            else {
                await CheckHelperScriptAsync(true);
            }

            await RunStartupBrowserSourceRefreshAsync();
        });
    }

    private async Task RunStartupBrowserSourceRefreshAsync() {
        if (Interlocked.Exchange(ref _startupRefreshDone, 1) != 0) return;

        try {
            await Task.Delay(TimeSpan.FromSeconds(5));
            if (_stopRequested || !_obs.IsConnected) {
                Interlocked.Exchange(ref _startupRefreshDone, 0);
                return;
            }

            string serverPort = _config.Get("Server", "Port", "14040")!;
            List<ObsBrowserSourceCard> cards = await GetOverlayBrowserSourcesAsync(serverPort);

            var refreshed = 0;
            foreach (string sourceName in cards.Select(c => c.SourceName).Distinct(StringComparer.Ordinal)) {
                if (!_obs.IsConnected) break;
                RefreshBrowserSource(sourceName);
                refreshed++;
                await Task.Delay(100);
            }

            if (refreshed > 0)
                _logger?.LogInformation("[OBSService] Refreshed {Count} overlay browser source(s) on startup",
                    refreshed);
        }
        catch (Exception ex) {
            _logger?.LogWarning(ex, "[OBSService] Startup browser source refresh failed");
        }
    }

    private void OnDisconnected(object? sender, ObsDisconnectionInfo e) {
        NativeBlendMethod = false;

        if (HelperScriptActive) {
            HelperScriptActive = false;
            HelperScriptVersion = null;
            HelperScriptStatusChanged?.Invoke(false);
        }

        BroadcastHelperScriptStatus();

        IntegrationEvents.RaiseConnectionUpdate(SubathonEventSource.OBS, "OBS", false, "WebSocket");

        if (_reconnectState.Retries < 2) {
            _logger?.LogWarning("[OBSService] Disconnected: {Reason}", e.DisconnectReason ?? "Not Running?");
            _ = Task.Run(ReconnectWithBackoffAsync);
        }
    }

    [ExcludeFromCodeCoverage]
    private async Task ReconnectWithBackoffAsync() {
        string? host = _config.Get("OBS", "Host");
        string? port = _config.Get("OBS", "Port");
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(port)) return;

        await _reconnectState.RunAsync("OBSService", SubathonEventSource.OBS,
            () => !_obs.IsConnected,
            _ => {
                if (!_obs.IsConnected) TryConnect();
                return Task.CompletedTask;
            },
            _logger, attemptLogLevel: LogLevel.Debug);
    }

    public bool SaveConfig(string host, string port, string password, bool forceSave = false) {
        var hasUpdated = false;
        hasUpdated |= _config.Set("OBS", "Host", host);
        hasUpdated |= _config.Set("OBS", "Port", port);
        hasUpdated |= _secureStorage.Set(StorageKeys.OBSWebSocketPassword, password);
        if (hasUpdated && forceSave)
            _config.Save();
        return hasUpdated;
    }

    public (string host, string port, string password) GetConfig() {
        return (
            _config.Get("OBS", "Host", "localhost")!,
            _config.Get("OBS", "Port", "4455")!,
            _secureStorage.GetOrDefault(StorageKeys.OBSWebSocketPassword, string.Empty)!
        );
    }

    private Task CheckHelperScriptAsync(bool force = false) {
        if (NativeBlendMethod) return Task.CompletedTask;

        lock (_scriptCheckLock) {
            if (_scriptCheckTask is { IsCompleted: false } inFlight) return inFlight;
            if (!force && DateTime.UtcNow - _lastScriptCheckedAt < ScriptCheckMinInterval)
                return Task.CompletedTask;

            _scriptCheckTask = Task.Run(RunHelperScriptCheckAsync);
            return _scriptCheckTask;
        }
    }

    private async Task RunHelperScriptCheckAsync() {
        EnsureScriptFileOnDisk();
        await Task.Delay(250);
        if (!_obs.IsConnected) return;

        var active = false;
        string? version = null;
        var obsStillStarting = false;

        try {
            JObject? response = _obs.SendRequest("GetHotkeyList");
            var hotkeys = response?["hotkeys"] as JArray;
            List<string?>? names = hotkeys?.Select(h => h?.ToString()?.Trim()).ToList();
            active = names != null &&
                     names.Any(n => string.Equals(n, HelperHotkeyName, StringComparison.Ordinal));
            version = names?
                .FirstOrDefault(n => n != null && n.StartsWith(HelperVersionHotkeyPrefix, StringComparison.Ordinal))?
                [HelperVersionHotkeyPrefix.Length..];

            if (active) {
                if (version != null && !string.Equals(version, ExpectedHelperScriptVersion, StringComparison.Ordinal))
                    _logger?.LogWarning(
                        "[OBSService] Helper script detected but outdated (v{Loaded} loaded, v{Expected} available). Reload it in OBS Tools -> Scripts",
                        version, ExpectedHelperScriptVersion);
                else if (version == null && ExpectedHelperScriptVersion != null)
                    _logger?.LogWarning(
                        "[OBSService] Helper script detected but predates version reporting (v{Expected} available). Reload it in OBS Tools -> Scripts",
                        ExpectedHelperScriptVersion);
                else
                    _logger?.LogInformation("[OBSService] Helper script detected (v{Version})", version);
            }
            else {
                _logger?.LogWarning(
                    "[OBSService] Helper script not loaded in OBS ({Count} hotkeys reported). Add it once via OBS Tools -> Scripts: {Path}",
                    hotkeys?.Count ?? -1, ScriptPath);
                _logger?.LogDebug("[OBSService] Hotkeys reported by OBS: {Hotkeys}",
                    hotkeys != null ? string.Join(", ", hotkeys.Select(h => h?.ToString())) : "<none>");
            }
        }
        catch (ErrorResponseException ex) when (ex.ErrorCode == 201) {
            obsStillStarting = true;
            _logger?.LogDebug(ex, "[OBSService] Waiting for OBS to startup successfully before checking again");
        }
        catch (Exception ex) {
            _logger?.LogWarning(ex, "[OBSService] Helper script check failed");
        }
        finally {
            lock (_scriptCheckLock) {
                _lastScriptCheckedAt = DateTime.UtcNow;
            }
        }

        if (obsStillStarting) return;

        HelperScriptActive = active;
        HelperScriptVersion = active ? version : null;
        HelperScriptStatusChanged?.Invoke(active);
        BroadcastHelperScriptStatus();
    }

    private void BroadcastHelperScriptStatus() {
        IntegrationEvents.RaiseConnectionUpdate(
            SubathonEventSource.OBS,
            "HelperScript",
            HelperScriptActive,
            "Helper Script",
            detail: HelperScriptVersion != null ? $"v{HelperScriptVersion}" : "");
    }

    public void RecheckHelperScript() {
        if (!_obs.IsConnected) return;
        _ = CheckHelperScriptAsync();
    }

    private static string? ReadEmbeddedScriptContent() {
        using Stream? stream = typeof(OBSService).Assembly.GetManifestResourceStream(ScriptResourceName);
        if (stream == null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string? ReadEmbeddedScriptVersion() {
        string? content = ReadEmbeddedScriptContent();
        if (content == null) return null;
        Match match = ScriptVersionRegex().Match(content);
        return match.Success ? match.Groups[1].Value : null;
    }

    private void EnsureScriptFileOnDisk() {
        try {
            string? content = ReadEmbeddedScriptContent();
            if (content == null) {
                _logger?.LogWarning("[OBSService] Embedded helper script resource not found");
                return;
            }

            string path = ScriptPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!File.Exists(path) || File.ReadAllText(path) != content)
                File.WriteAllText(path, content);
        }
        catch (Exception ex) {
            _logger?.LogWarning(ex, "[OBSService] Failed to write helper script to disk");
        }
    }

    public async Task TryApplyHelperTweaksAsync() {
        if (!_obs.IsConnected || NativeBlendMethod) return;
        if (!HelperScriptActive) await CheckHelperScriptAsync();
        if (!HelperScriptActive) {
            _logger?.LogDebug("[OBSService] Skipping helper tweaks - script not loaded in OBS");
            return;
        }

        try {
            var request = new JObject {
                ["hotkeyName"] = HelperHotkeyName
            };
            _obs.SendRequest("TriggerHotkeyByName", request);
        }
        catch (Exception ex) {
            _logger?.LogWarning(ex, "[OBSService] TriggerHotkeyByName for helper script failed");
        }
    }

    public async Task<List<ObsBrowserSourceCard>> GetOverlayBrowserSourcesAsync(string serverPort) {
        var cards = new List<ObsBrowserSourceCard>();
        if (!_obs.IsConnected) return cards;

        if (HelperScriptActive) {
            await TryApplyHelperTweaksAsync();
            await Task.Delay(300);
        }

        bool adoptedAny = CollectBrowserSourceCards(serverPort, cards);

        if (adoptedAny && HelperScriptActive) {
            await TryApplyHelperTweaksAsync();
            await Task.Delay(300);
            cards.Clear();
            CollectBrowserSourceCards(serverPort, cards);
        }

        return cards;
    }

    private bool CollectBrowserSourceCards(string serverPort, List<ObsBrowserSourceCard> cards) {
        var adoptedAny = false;
        var settingsCache = new Dictionary<string, JObject?>();
        var seenItems = new HashSet<string>();

        foreach (string sceneName in GetScenes())
            adoptedAny |= CollectFromScene(sceneName, sceneName, false, serverPort,
                cards, settingsCache, seenItems);
        return adoptedAny;
    }

    private bool CollectFromScene(string sceneName, string scenePath, bool isGroup, string serverPort,
        List<ObsBrowserSourceCard> cards, Dictionary<string, JObject?> settingsCache,
        HashSet<string> seenItems) {
        var adoptedAny = false;
        JArray? items;
        try {
            JObject? response = _obs.SendRequest(isGroup ? "GetGroupSceneItemList" : "GetSceneItemList",
                new JObject { ["sceneName"] = sceneName });
            items = response?["sceneItems"] as JArray;
        }
        catch (Exception ex) {
            _logger?.LogDebug(ex, "[OBSService] Failed to list scene items for '{Scene}'", sceneName);
            return false;
        }

        if (items == null) return false;

        foreach (var item in items) {
            if (item?["isGroup"]?.Value<bool?>() == true) {
                var groupName = item["sourceName"]?.ToString();
                if (!string.IsNullOrEmpty(groupName))
                    adoptedAny |= CollectFromScene(groupName, $"{scenePath} / {groupName}", true,
                        serverPort, cards, settingsCache, seenItems);
                continue;
            }

            string inputKind = item?["inputKind"]?.ToString() ?? "";
            if (!inputKind.StartsWith("browser_source")) continue;

            var sourceName = item?["sourceName"]?.ToString();
            if (string.IsNullOrEmpty(sourceName)) continue;
            int itemId = item?["sceneItemId"]?.Value<int>() ?? -1;
            bool visible = item?["sceneItemEnabled"]?.Value<bool>() ?? true;

            if (!settingsCache.TryGetValue(sourceName, out JObject? settings)) {
                try {
                    JObject? response = _obs.SendRequest("GetInputSettings",
                        new JObject { ["inputName"] = sourceName });
                    settings = response?["inputSettings"] as JObject;
                }
                catch {
                    settings = null;
                }

                settingsCache[sourceName] = settings;
            }

            if (settings == null) continue;

            string url = settings["url"]?.ToString() ?? "";
            bool managed = settings[ManagedMarkerKey]?.Value<bool?>() ?? false;
            Guid? routeId = TryParseRouteId(url, serverPort, out bool urlMatchesServer);

            if (!managed && !urlMatchesServer) continue;

            if (!managed && urlMatchesServer)
                try {
                    _obs.SendRequest("SetInputSettings", new JObject {
                        ["inputName"] = sourceName,
                        ["inputSettings"] = new JObject { [ManagedMarkerKey] = true },
                        ["overlay"] = true
                    });
                    adoptedAny = true;
                }
                catch (Exception ex) {
                    _logger?.LogDebug(ex, "[OBSService] Failed to adopt source '{Source}'", sourceName);
                }

            bool? srgbOff = null;
            if (NativeBlendMethod) {
                var method = item?["sceneItemBlendMethod"]?.ToString();
                if (method != null) srgbOff = method == "OBS_BLEND_METHOD_SRGB_OFF";
            }
            else if (settings["subathon_blend_states"] is JObject states) {
                var state = states[$"{sceneName}|{itemId}"]?.ToString();
                if (state == "srgb_off") srgbOff = true;
                else if (state == "default") srgbOff = false;
            }

            int width = settings["width"]?.Value<int?>() ?? 800;
            int height = settings["height"]?.Value<int?>() ?? 600;

            if (!seenItems.Add($"{sceneName}|{itemId}")) continue;

            cards.Add(new ObsBrowserSourceCard(sceneName, scenePath, itemId, sourceName, url,
                width, height, visible, srgbOff, routeId));
        }

        return adoptedAny;
    }

    private static Guid? TryParseRouteId(string url, string serverPort, out bool urlMatchesServer) {
        urlMatchesServer = false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return null;
        if (uri.Port.ToString() != serverPort) return null;

        string path = uri.AbsolutePath;
        const string prefix = "/route/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;

        urlMatchesServer = true;
        string idPart = path[prefix.Length..].TrimEnd('/');
        return Guid.TryParse(idPart, out Guid id) ? id : null;
    }

    public void SetSceneItemVisible(string sceneName, int sceneItemId, bool visible) {
        if (!_obs.IsConnected) return;
        try {
            _obs.SendRequest("SetSceneItemEnabled", new JObject {
                ["sceneName"] = sceneName,
                ["sceneItemId"] = sceneItemId,
                ["sceneItemEnabled"] = visible
            });
        }
        catch (Exception ex) {
            _logger?.LogWarning(ex, "[OBSService] SetSceneItemEnabled failed for '{Scene}'/{Id}", sceneName,
                sceneItemId);
        }
    }

    public void RefreshBrowserSource(string sourceName) {
        if (!_obs.IsConnected) return;
        try {
            _obs.SendRequest("PressInputPropertiesButton", new JObject {
                ["inputName"] = sourceName,
                ["propertyName"] = "refreshnocache"
            });
        }
        catch (Exception ex) {
            _logger?.LogWarning(ex, "[OBSService] RefreshBrowserSource failed for '{Source}'", sourceName);
        }
    }

    public void RemoveBrowserSource(string sourceName) {
        if (!_obs.IsConnected) return;
        try {
            _obs.SendRequest("RemoveInput", new JObject { ["inputName"] = sourceName });
            BrowserSourcesChanged?.Invoke();
        }
        catch (Exception ex) {
            _logger?.LogWarning(ex, "[OBSService] RemoveInput failed for '{Source}'", sourceName);
        }
    }

    public void SetBrowserSourceSize(string sourceName, int width, int height) {
        if (!_obs.IsConnected) return;
        try {
            _obs.SendRequest("SetInputSettings", new JObject {
                ["inputName"] = sourceName,
                ["inputSettings"] = new JObject {
                    ["width"] = width,
                    ["height"] = height
                },
                ["overlay"] = true
            });
        }
        catch (Exception ex) {
            _logger?.LogWarning(ex, "[OBSService] SetBrowserSourceSize failed for '{Source}'", sourceName);
        }
    }

    public async Task RequestBlendMethodAsync(string sourceName, string sceneName, int sceneItemId, bool srgbOff) {
        if (!_obs.IsConnected) return;
        try {
            if (NativeBlendMethod) {
                SetSceneItemBlendMethod(sceneName, sceneItemId, srgbOff);
                return;
            }

            _obs.SendRequest("SetInputSettings", new JObject {
                ["inputName"] = sourceName,
                ["inputSettings"] = new JObject {
                    [ManagedMarkerKey] = true,
                    ["subathon_blend_request"] = new JObject {
                        ["method"] = srgbOff ? "srgb_off" : "default",
                        ["scene"] = sceneName,
                        ["item"] = sceneItemId
                    }
                },
                ["overlay"] = true
            });
            await TryApplyHelperTweaksAsync();
        }
        catch (Exception ex) {
            _logger?.LogWarning(ex, "[OBSService] RequestBlendMethod failed for '{Source}'", sourceName);
        }
    }

    private void SetSceneItemBlendMethod(string sceneName, int sceneItemId, bool srgbOff) {
        _obs.SendRequest("SetSceneItemBlendMethod", new JObject {
            ["sceneName"] = sceneName,
            ["sceneItemId"] = sceneItemId,
            ["sceneItemBlendMethod"] = srgbOff ? "OBS_BLEND_METHOD_SRGB_OFF" : "OBS_BLEND_METHOD_DEFAULT"
        });
    }

    public async Task AddBrowserSource(
        string sourceName, string url, int width, int height,
        string sceneName, bool fitToScreen = false) {
        if (!_obs.IsConnected)
            throw new InvalidOperationException("OBS is not connected");

        List<InputBasicInfo>? existingInputs = _obs.GetInputList();
        string finalName = sourceName;
        var count = 1;
        while (existingInputs.Any(i => i.InputName == finalName))
            finalName = $"{sourceName} ({count++})";

        var settings = new JObject {
            ["url"] = url,
            ["width"] = width,
            ["height"] = height,
            ["reroute_audio"] = false,
            ["restart_when_active"] = false,
            ["shutdown"] = false,
            ["is_local_file"] = false,
            ["css"] = "body { background-color: rgba(0, 0, 0, 0); margin: 0px auto; overflow: hidden; }",
            [ManagedMarkerKey] = true
        };
        if (!NativeBlendMethod)
            settings["subathon_blend_request"] = new JObject { ["method"] = "srgb_off" };

        int sceneItemId = _obs.CreateInput(sceneName, finalName, "browser_source", settings, true);
        if (NativeBlendMethod)
            try {
                SetSceneItemBlendMethod(sceneName, sceneItemId, true);
            }
            catch (Exception ex) {
                _logger?.LogWarning(ex, "[OBSService] SetSceneItemBlendMethod failed for '{Source}'", finalName);
            }

        await Task.Delay(500);
        if (fitToScreen)
            try {
                List<SceneItemDetails>? sceneItems = _obs.GetSceneItemList(sceneName);
                SceneItemDetails? item = sceneItems.FirstOrDefault(si => si.SourceName == finalName);
                if (item != null) {
                    ObsVideoSettings? videoSettings = _obs.GetVideoSettings();

                    var transformRequest = new JObject {
                        ["sceneName"] = sceneName,
                        ["sceneItemId"] = item.ItemId,
                        ["sceneItemTransform"] = new JObject {
                            ["boundsType"] = "OBS_BOUNDS_SCALE_INNER",
                            ["boundsWidth"] = (double)videoSettings.BaseWidth,
                            ["boundsHeight"] = (double)videoSettings.BaseHeight,
                            ["boundsAlignment"] = 0,
                            ["positionX"] = 0.0,
                            ["positionY"] = 0.0
                        }
                    };
                    _obs.SendRequest("SetSceneItemTransform", transformRequest);
                }
            }
            catch (Exception ex) {
                _logger?.LogWarning(ex, "[OBS] SetSceneItemTransform failed");
            }

        await TryApplyHelperTweaksAsync();
        BrowserSourcesChanged?.Invoke();
    }

    ////////////////////////// action steps
    
    public IReadOnlyCollection<ActionStepType> StepTypes { get; } = [
        ActionStepType.ObsSourceVisibility, 
        ActionStepType.ObsFilter,
        ActionStepType.ObsAudio,
        ActionStepType.ObsMedia,
        ActionStepType.ObsBrowserRefresh,
        ActionStepType.ObsRaw
    ];

    public Task<bool> RunStepAsync(ActionStep step, ActionContext ctx, ActionRunProgress progress,
        CancellationToken ct) {
        if (!_obs.IsConnected) return Task.FromResult(false);
        return Task.Run(() => {
            try {
                return RunStep(step, progress);
            }
            catch (Exception ex) {
                _logger?.LogWarning(ex, "[OBSService] Action \"{Step}\" failed", step.Describe());
                return false;
            }
        }, ct);
    }

    private bool RunStep(ActionStep step, ActionRunProgress progress) {
        switch (step.Type) {
            case ActionStepType.ObsSourceVisibility: {
                (string scene, int id)? item = FindSceneItem(step.Scope ?? "", step.Target, []);
                if (item == null) {
                    _logger?.LogWarning("[OBSService] Source \"{Source}\" not found in \"{Scene}\"", step.Target,
                        step.Scope);
                    return false;
                }

                bool visible = step.Operation switch {
                    ActionOperation.Show => true,
                    ActionOperation.Hide => false,
                    _ => !(_obs.SendRequest("GetSceneItemEnabled", new JObject {
                        ["sceneName"] = item.Value.scene, ["sceneItemId"] = item.Value.id
                    })?["sceneItemEnabled"]?.Value<bool>() ?? false)
                };
                _obs.SendRequest("SetSceneItemEnabled", new JObject {
                    ["sceneName"] = item.Value.scene, ["sceneItemId"] = item.Value.id, ["sceneItemEnabled"] = visible
                });
                return true;
            }

            case ActionStepType.ObsFilter: {
                var filter = new JObject { ["sourceName"] = step.Scope, ["filterName"] = step.Target };
                bool enabled = step.Operation switch {
                    ActionOperation.Enable => true,
                    ActionOperation.Disable => false,
                    _ => !(_obs.SendRequest("GetSourceFilter", filter)?["filterEnabled"]?.Value<bool>() ?? false)
                };
                filter["filterEnabled"] = enabled;
                _obs.SendRequest("SetSourceFilterEnabled", filter);
                return true;
            }

            case ActionStepType.ObsAudio:
                if (step.Operation == ActionOperation.Toggle)
                    _obs.SendRequest("ToggleInputMute", new JObject { ["inputName"] = step.Target });
                else
                    _obs.SendRequest("SetInputMute", new JObject {
                        ["inputName"] = step.Target, ["inputMuted"] = step.Operation == ActionOperation.Mute
                    });
                return true;

            case ActionStepType.ObsMedia:
                _obs.SendRequest("TriggerMediaInputAction", new JObject {
                    ["inputName"] = step.Target,
                    ["mediaAction"] = step.Operation switch {
                        ActionOperation.Pause => "OBS_WEBSOCKET_MEDIA_INPUT_ACTION_PAUSE",
                        ActionOperation.Restart => "OBS_WEBSOCKET_MEDIA_INPUT_ACTION_RESTART",
                        ActionOperation.Stop => "OBS_WEBSOCKET_MEDIA_INPUT_ACTION_STOP",
                        _ => "OBS_WEBSOCKET_MEDIA_INPUT_ACTION_PLAY"
                    }
                });
                return true;

            case ActionStepType.ObsBrowserRefresh:
                _obs.SendRequest("PressInputPropertiesButton", new JObject {
                    ["inputName"] = step.Target, ["propertyName"] = "refreshnocache"
                });
                return true;

            case ActionStepType.ObsRaw:
                return RunRawRequest(step, progress);

            default:
                return false;
        }
    }

    private bool RunRawRequest(ActionStep step, ActionRunProgress progress) {
        string? output = string.IsNullOrEmpty(step.OutputVariable) ? null : step.OutputVariable;
        try {
            JObject? data = string.IsNullOrWhiteSpace(step.Body) ? null : JObject.Parse(step.Body);
            JObject? response = _obs.SendRequest(step.Target.Trim(), data);
            if (output != null)
                progress.SetOutput(output, response?.ToString(Newtonsoft.Json.Formatting.None) ?? "{}", "200");
            return true;
        }
        catch (Exception ex) when (ex is ErrorResponseException or Newtonsoft.Json.JsonException) {
            if (output != null) progress.SetOutput(output, "", "0");
            _logger?.LogWarning("[OBSService] Raw request {Request} failed: {Message}", step.Target, ex.Message);
            return false;
        }
    }

    private List<string> AvailableRequests() {
        try {
            return (_obs.SendRequest("GetVersion")?["availableRequests"] as JArray)?
                .Select(r => r.ToString()).Order(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        }
        catch (Exception ex) {
            if (_logger?.IsEnabled(LogLevel.Debug) ?? false)
                _logger?.LogDebug(ex, "[OBSService] Listing request types failed");
            return [];
        }
    }

    private (string scene, int id)? FindSceneItem(string sceneName, string sourceName, HashSet<string> visited) {
        if (string.IsNullOrWhiteSpace(sceneName) || !visited.Add(sceneName)) return null;
        JArray? items = ListSceneItems(sceneName, visited.Count > 1);
        if (items == null) return null;

        foreach (JToken item in items)
            if (string.Equals(item["sourceName"]?.ToString(), sourceName, StringComparison.Ordinal))
                return (sceneName, item["sceneItemId"]?.Value<int>() ?? -1);

        foreach (JToken item in items.Where(i => i["isGroup"]?.Value<bool?>() == true))
            if (FindSceneItem(item["sourceName"]?.ToString() ?? "", sourceName, visited) is { } nested)
                return nested;

        return null;
    }

    private JArray? ListSceneItems(string sceneName, bool isGroup) {
        try {
            return _obs.SendRequest(isGroup ? "GetGroupSceneItemList" : "GetSceneItemList",
                new JObject { ["sceneName"] = sceneName })?["sceneItems"] as JArray;
        }
        catch (Exception ex) {
            if (_logger?.IsEnabled(LogLevel.Debug) ?? false)
                _logger?.LogDebug(ex, "[OBSService] Failed to list scene items for '{Scene}'", sceneName);
            return null;
        }
    }

    public (List<string> scopes, List<string> targets) GetActionTargets(ActionStepType type, string? scope) {
        if (!_obs.IsConnected) return ([], []);
        try {
            List<(string name, string kind)> inputs = _obs.GetInputList()
                .Select(i => (i.InputName, i.InputKind)).ToList();

            switch (type) {
                case ActionStepType.ObsSourceVisibility: {
                    List<string> scenes = GetScenes();
                    var sources = new List<string>();

                    if (!string.IsNullOrWhiteSpace(scope)) CollectSourceNames(scope, false, sources, []);

                    return (scenes, sources.Distinct().ToList());
                }
                case ActionStepType.ObsFilter: {
                    List<string> owners = inputs.Select(i => i.name).Concat(GetScenes()).Distinct().ToList();

                    if (string.IsNullOrWhiteSpace(scope)) return (owners, []);
                    var filters = _obs.SendRequest("GetSourceFilterList", new JObject { ["sourceName"] = scope })?
                        ["filters"] as JArray;

                    return (owners, filters?.Select(f => f["filterName"]?.ToString() ?? "")
                        .Where(n => n.Length > 0).ToList() ?? []);
                }
                case ActionStepType.ObsMedia:
                    return ([], inputs.Where(i => i.kind.Contains("ffmpeg") || i.kind.Contains("vlc"))
                        .Select(i => i.name).ToList());
                case ActionStepType.ObsBrowserRefresh:
                    return ([], inputs.Where(i => i.kind.StartsWith("browser_source", StringComparison.Ordinal))
                        .Select(i => i.name).ToList());
                case ActionStepType.ObsRaw:
                    return ([], AvailableRequests());
                default:
                    return ([], inputs.Select(i => i.name).ToList());
            }
        }
        catch (Exception ex) {
            if (_logger?.IsEnabled(LogLevel.Debug) ?? false)
                _logger?.LogDebug(ex, "[OBSService] Listing action targets failed");
            return ([], []);
        }
    }

    private void CollectSourceNames(string sceneName, bool isGroup, List<string> names, HashSet<string> visited) {
        if (!visited.Add(sceneName)) return;
        JArray? items = ListSceneItems(sceneName, isGroup);
        if (items == null) return;
        foreach (JToken item in items) {
            var name = item["sourceName"]?.ToString();
            if (string.IsNullOrEmpty(name)) continue;
            names.Add(name);
            if (item["isGroup"]?.Value<bool?>() == true) CollectSourceNames(name, true, names, visited);
        }
    }
}