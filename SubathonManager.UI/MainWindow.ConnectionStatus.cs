using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Logging;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using SubathonManager.Core;
using SubathonManager.Core.Enums;
using SubathonManager.Core.Events;
using SubathonManager.Core.Models;
using SubathonManager.Core.Objects;
using SubathonManager.UI.Services;

namespace SubathonManager.UI;

public partial class MainWindow {
    private static readonly IBrush StatusUpBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x3F, 0xB9, 0x50));
    private static readonly IBrush StatusDownBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xE8, 0x4A, 0x4A));
    private static readonly IBrush StatusMixedBrush = new ImmutableSolidColorBrush(Color.FromRgb(0xE8, 0xA3, 0x3D));
    private static readonly IBrush StatusNoneBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));

    private MenuFlyout? _statusFlyout;
    private FAContentDialog? _reauthDialog;
    private StackPanel? _reauthList;

    private void InitConnectionStatus() {
        IntegrationEvents.ConnectionUpdated += OnConnectionStatusChanged;
        Closed += (_, _) => IntegrationEvents.ConnectionUpdated -= OnConnectionStatusChanged;
        IntegrationEvents.ReauthRequired += OnReauthRequired;
        Closed += (_, _) => IntegrationEvents.ReauthRequired -= OnReauthRequired;
        UpdateConnectionStatusDot();
    }

    private void OnConnectionStatusChanged(IntegrationConnection _) {
        Dispatcher.UIThread.Post(() => {
            UpdateConnectionStatusDot();
            RefreshOpenConnectionStatusMenu();
        });
    }

    private void UpdateConnectionStatusDot() {
        List<IntegrationConnection> counted = Utils.GetAllConnections().Where(c => !IsAggregateExempt(c)).ToList();
        ConnectionStatusDot.Fill = GetAggregateBrush(counted);
        int up = counted.Count(c => c.Status);
        ToolTip.SetTip(ConnectionStatusBtn, counted.Count == 0
            ? "Connection Status"
            : $"Connection Status: {up}/{counted.Count} connected");
    }

    private static bool IsAggregateExempt(IntegrationConnection c) {
        return !c.Status && (!c.Configured
                             || c is { Source: SubathonEventSource.KoFi, Service: "Socket" }
                                 or { Source: SubathonEventSource.OBS, Service: "HelperScript" });
    }

    private static IBrush LeafBrush(IntegrationConnection? c) {
        return c is not { Status: true }
            ? c is { Configured: true } ? StatusDownBrush : StatusNoneBrush
            : StatusUpBrush;
    }

    private static IBrush GetAggregateBrush(IEnumerable<IntegrationConnection> connections) {
        List<IntegrationConnection> counted = connections.Where(c => !IsAggregateExempt(c)).ToList();
        if (counted.Count == 0) return StatusNoneBrush;
        int up = counted.Count(c => c.Status);
        if (up == counted.Count) return StatusUpBrush;
        return up == 0 ? StatusDownBrush : StatusMixedBrush;
    }

    private void ConnectionStatusBtn_Click(object? sender, RoutedEventArgs e) {
        var flyout = new MenuFlyout { Placement = PlacementMode.Bottom };
        FillConnectionStatusMenu(flyout.Items);
        flyout.Closed += (_, _) => {
            if (ReferenceEquals(_statusFlyout, flyout)) _statusFlyout = null;
        };
        _statusFlyout = flyout;
        flyout.ShowAt(ConnectionStatusBtn);
    }

    private void RefreshOpenConnectionStatusMenu() {
        if (_statusFlyout is not { } flyout) return;
        var fresh = new MenuFlyout();
        FillConnectionStatusMenu(fresh.Items);
        SyncMenuItems(flyout.Items, fresh.Items);
    }

    private static void SyncMenuItems(ItemCollection target, ItemCollection source) {
        if (target.Count != source.Count) {
            List<object> items = source.Cast<object>().ToList();
            source.Clear();
            target.Clear();
            foreach (object item in items) target.Add(item);
            return;
        }

        for (var i = 0; i < target.Count; i++) {
            if (target[i] is not MenuItem tgt || source[i] is not MenuItem src)
                continue;
            if (src.Header is string headerText) tgt.Header = headerText;
            ToolTip.SetTip(tgt, ToolTip.GetTip(src));
            tgt.IsEnabled = src.IsEnabled;
            if (src.Icon is Ellipse dot) tgt.Icon = MakeStatusDot(dot.Fill);
            SyncMenuItems(tgt.Items, src.Items);
        }
    }

    private void FillConnectionStatusMenu(ItemCollection items) {
        items.Clear();
        List<IntegrationConnection> connections = Utils.GetAllConnections().ToList();
        if (connections.Count == 0) {
            items.Add(new MenuItem { Header = "No integrations active", IsEnabled = false });
            return;
        }

        List<IGrouping<SubathonEventSource, IntegrationConnection>> bySource = connections
            .GroupBy(c => GetEffectiveSource(c.Source))
            .OrderBy(g => SubathonEventSourceHelper.GetSourceOrder(g.Key))
            .ToList();

        IOrderedEnumerable<IGrouping<SubathonSourceGroup, IGrouping<SubathonEventSource, IntegrationConnection>>>
            byGroup = bySource
                .GroupBy(g => g.Key.GetGroup())
                .OrderBy(gg => gg.Min(s => SubathonEventSourceHelper.GetSourceOrder(s.Key)));

        foreach (IGrouping<SubathonSourceGroup, IGrouping<SubathonEventSource, IntegrationConnection>> group in
                 byGroup) {
            var groupItem = new MenuItem {
                Icon = MakeStatusDot(GetAggregateBrush(group.SelectMany(s => s))),
                StaysOpenOnClick = true
            };
            SetParentHeader(groupItem, group.First().Key.GetGroupLabel());
            foreach (IGrouping<SubathonEventSource, IntegrationConnection> source in group)
                groupItem.Items.Add(BuildSourceItem(source.Key, source.ToList()));
            items.Add(groupItem);
        }
    }

    private MenuItem BuildSourceItem(SubathonEventSource source, List<IntegrationConnection> connections) {
        switch (source) {
            case SubathonEventSource.KoFi: return BuildKoFiItem(connections);
            case SubathonEventSource.PallyGG: return BuildPallyItem(connections);
            case SubathonEventSource.DevTunnels: return BuildDevTunnelsItem(connections);
            case SubathonEventSource.OBS: return BuildObsItem(connections);
            case SubathonEventSource.StreamerBot: return BuildStreamerBotItem(connections);
        }

        SubathonSourceGroup sourceGroup = source.GetGroup();
        if (sourceGroup is SubathonSourceGroup.StreamExtension or SubathonSourceGroup.ExternalSoftware
            || source is SubathonEventSource.FourthWall or SubathonEventSource.Throne
                or SubathonEventSource.MakeShip or SubathonEventSource.Patreon) {
            bool up = connections.Any(c => c.Status);
            IBrush brush = up
                ? StatusUpBrush
                : sourceGroup == SubathonSourceGroup.ExternalSoftware || connections.Any(c => c.Configured)
                    ? StatusDownBrush
                    : StatusNoneBrush;
            return MakeLeafItem(source.GetDescription(), brush, null, source);
        }

        var sourceItem = new MenuItem {
            Icon = MakeStatusDot(GetAggregateBrush(connections)),
            StaysOpenOnClick = true
        };
        SetParentHeader(sourceItem, source.GetDescription());
        IOrderedEnumerable<IntegrationConnection> ordered = connections
            .OrderBy(c => c.Service == c.Source.ToString() ? 0 : 1)
            .ThenBy(c => c.Service, StringComparer.OrdinalIgnoreCase);
        foreach (IntegrationConnection connection in ordered) {
            string label = connection.Service == connection.Source.ToString() ? "Account" : connection.Service;
            string? navDetail = null;
            if (connection.Source == SubathonEventSource.GoAffPro
                && GoAffProStoreRegistry.TryGetByInternalName(connection.Service, out GoAffProStore? store)) {
                label = store.StoreName;
                navDetail = store.InternalName;
            }

            string detail = ShowableDetail(connection);
            if (detail.Length > 0) label += $":  {detail}";
            sourceItem.Items.Add(MakeLeafItem(label, LeafBrush(connection), null, source, navDetail));
        }

        return sourceItem;
    }

    private MenuItem BuildKoFiItem(List<IntegrationConnection> connections) {
        IntegrationConnection? tunnel = connections.FirstOrDefault(c => c.Source == SubathonEventSource.KoFiTunnel);
        IntegrationConnection? socket =
            connections.FirstOrDefault(c => c is { Source: SubathonEventSource.KoFi, Service: "Socket" });
        bool up = tunnel?.Status == true || socket?.Status == true;

        var item = new MenuItem {
            Icon = MakeStatusDot(up ? StatusUpBrush : LeafBrush(tunnel)),
            StaysOpenOnClick = true
        };
        SetParentHeader(item, SubathonEventSource.KoFi.GetDescription());
        item.Items.Add(MakeLeafItem("Webhook Tunnel", LeafBrush(tunnel), null, SubathonEventSource.KoFi));

        bool socketUp = socket?.Status == true;
        MenuItem socketItem = MakeLeafItem("Socket (Legacy)",
            socketUp ? StatusUpBrush : StatusNoneBrush, null, SubathonEventSource.KoFi);
        socketItem.IsEnabled = socketUp;
        item.Items.Add(socketItem);
        return item;
    }

    private MenuItem BuildPallyItem(List<IntegrationConnection> connections) {
        IntegrationConnection socket = connections.FirstOrDefault(c => c.Service == "Socket") ?? connections.First();
        IBrush brush = LeafBrush(socket);
        var item = new MenuItem {
            Icon = MakeStatusDot(brush),
            StaysOpenOnClick = true
        };
        SetParentHeader(item, SubathonEventSource.PallyGG.GetDescription());
        string room = string.IsNullOrWhiteSpace(socket.Name) ? "All" : socket.Name;
        item.Items.Add(MakeLeafItem($"Room:  {room}", brush, null, SubathonEventSource.PallyGG));
        return item;
    }

    private MenuItem BuildDevTunnelsItem(List<IntegrationConnection> connections) {
        var item = new MenuItem {
            Icon = MakeStatusDot(GetAggregateBrush(connections)),
            StaysOpenOnClick = true
        };
        SetParentHeader(item, SubathonEventSource.DevTunnels.GetDescription());

        IntegrationConnection? cli = connections.FirstOrDefault(c => c.Service == "Cli");
        IntegrationConnection? login = connections.FirstOrDefault(c => c.Service == "Login");
        IntegrationConnection? tunnel = connections.FirstOrDefault(c => c.Service == "Tunnel");

        if (cli != null) {
            string label = cli.Status && !string.IsNullOrWhiteSpace(cli.Name) ? $"CLI:  v{cli.Name}" : "CLI";
            item.Items.Add(MakeLeafItem(label, LeafBrush(cli),
                cli.Status ? null : "Not Installed", SubathonEventSource.DevTunnels));
        }

        if (login != null) {
            string label = login.Status && !string.IsNullOrWhiteSpace(login.Detail)
                ? $"Login:  {login.Detail}"
                : "Login";
            item.Items.Add(MakeLeafItem(label, LeafBrush(login), null, SubathonEventSource.DevTunnels));
        }

        if (tunnel != null)
            item.Items.Add(MakeLeafItem("Tunnel", LeafBrush(tunnel), null, SubathonEventSource.DevTunnels));
        return item;
    }

    private MenuItem BuildObsItem(List<IntegrationConnection> connections) {
        IntegrationConnection? webSocket = connections.FirstOrDefault(c => c.Service == "OBS");
        IntegrationConnection? helper = connections.FirstOrDefault(c => c.Service == "HelperScript");

        var item = new MenuItem {
            Icon = MakeStatusDot(GetAggregateBrush(connections)),
            StaysOpenOnClick = true
        };
        SetParentHeader(item, SubathonEventSource.OBS.GetDescription());
        bool wsUp = webSocket?.Status == true;
        item.Items.Add(MakeLeafItem("WebSocket",
            wsUp ? StatusUpBrush : StatusDownBrush, null, SubathonEventSource.OBS));

        if (ServiceManager.OBS.NativeBlendMethod) return item;

        bool helperUp = helper?.Status == true;
        string helperLabel = helperUp && !string.IsNullOrWhiteSpace(helper!.Detail)
            ? $"Helper Script:  {helper.Detail}"
            : "Helper Script";
        item.Items.Add(MakeLeafItem(helperLabel,
            helperUp ? StatusUpBrush : StatusNoneBrush,
            helperUp ? null : "Not detected. Add via OBS Tools -> Scripts", SubathonEventSource.OBS));
        return item;
    }

    private MenuItem BuildStreamerBotItem(List<IntegrationConnection> connections) {
        IntegrationConnection? extension = connections.FirstOrDefault(c => c.Service == "Socket");
        IntegrationConnection? http = connections.FirstOrDefault(c => c.Service == "Http");

        var item = new MenuItem {
            Icon = MakeStatusDot(GetAggregateBrush(connections)),
            StaysOpenOnClick = true
        };
        SetParentHeader(item, SubathonEventSource.StreamerBot.GetDescription());
        item.Items.Add(MakeLeafItem("Extension",
            extension?.Status == true ? StatusUpBrush : StatusDownBrush, null, SubathonEventSource.StreamerBot));
        item.Items.Add(MakeLeafItem("HTTP API", LeafBrush(http),
            http is { Configured: true } ? null : "Not enabled", SubathonEventSource.StreamerBot));
        return item;
    }

    private static string ShowableDetail(IntegrationConnection connection) {
        if (string.IsNullOrWhiteSpace(connection.Name)) return "";
        if (string.Equals(connection.Name, "None", StringComparison.OrdinalIgnoreCase)) return "";
        if (connection.Name.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return "";
        return Truncate(connection.Name, 36);
    }

    private static SubathonEventSource GetEffectiveSource(SubathonEventSource source) {
        SubathonEventSource trueSource = EnumMetaCache.Get<EventSourceMetaAttribute>(source)?.TrueSource
                                         ?? SubathonEventSource.Unknown;
        return trueSource == SubathonEventSource.Unknown ? source : trueSource;
    }

    private MenuItem MakeLeafItem(string header, IBrush brush, string? toolTip,
        SubathonEventSource? navigateTo = null, string? navigateDetail = null) {
        var item = new MenuItem {
            Header = header,
            Icon = MakeStatusDot(brush),
            StaysOpenOnClick = navigateTo == null
        };
        if (toolTip != null) ToolTip.SetTip(item, toolTip);
        if (navigateTo is { } source)
            item.Click += (_, _) => NavigateToSourceSettings(source, navigateDetail);
        return item;
    }

    private void OnReauthRequired(SubathonEventSource source) {
        Dispatcher.UIThread.Post(async void () => {
            if (_reauthDialog != null) {
                AddReauthItem(source);
                return;
            }

            try {
                _reauthList = new StackPanel { Orientation = Orientation.Vertical, Spacing = 6 };
                _reauthDialog = new FAContentDialog {
                    Title = "Services Need Attention",
                    CloseButtonText = "Later",
                    Content = new StackPanel {
                        Width = 340,
                        Spacing = 12,
                        Margin = new Thickness(4),
                        Children = {
                            new TextBlock {
                                Text = "These services failed to connect on their own. " +
                                       "Please try to reconnect them.",
                                TextWrapping = TextWrapping.Wrap
                            },
                            _reauthList
                        }
                    }
                };
                AddReauthItem(source);
                await _reauthDialog.ShowAsync(this);
            }
            catch (Exception ex) {
                _logger?.LogWarning(ex, "Could not show reauth prompt for {Source}", source);
            }
            finally {
                _reauthDialog = null;
                _reauthList = null;
            }
        });
    }

    private void AddReauthItem(SubathonEventSource source) {
        if (_reauthList == null || _reauthList.Children.Any(c => Equals(c.Tag, source))) return;

        var button = new Button {
            Content = source.GetDescription(),
            Tag = source,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        button.Click += (_, _) => {
            _reauthDialog?.Hide();
            NavigateToSourceSettings(source);
        };
        _reauthList.Children.Add(button);
    }

    private void NavigateToSourceSettings(SubathonEventSource source, string? detail = null) {
        _statusFlyout?.Hide();
        MainWindowTabs.SelectedItem = SettingsTabItem;
        SettingsEvents.RaiseHotLinkToSourceRequest(source, detail);
    }

    private static void SetParentHeader(MenuItem item, string text) {
        item.Header = text;
    }

    private static Ellipse MakeStatusDot(IBrush? brush) {
        return new Ellipse {
            Width = 9,
            Height = 9,
            Fill = brush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static string Truncate(string value, int max) {
        return value.Length <= max ? value : value[..(max - 1)] + "...";
    }
}