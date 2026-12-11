using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SubathonManager.Core;
using SubathonManager.Core.Enums;
using SubathonManager.Core.Events;
using SubathonManager.Core.Interfaces;
using SubathonManager.Core.Models;
using SubathonManager.Core.Objects;
using SubathonManager.Data;
using SubathonManager.Integration;
using SubathonManager.UI.Services;
using SubathonManager.UI.Views.SettingsViews.Components;

namespace SubathonManager.UI.Views.SettingsViews.External;

public partial class MakeShipSettings : SettingsControl {
    private readonly ILogger? _logger = AppServices.Provider.GetRequiredService<ILogger<MakeShipSettings>>();

    public MakeShipSettings() {
        InitializeComponent();

        TrackingRows.KeyBoxWidth = 273;
        TrackingRows.KeyPlaceholder = MakeShipTrackingRegistry.PetitionUrlPrefix + "...";
        TrackingRows.KeyToolTip = "MakeShip petition or product campaign url";
        TrackingRows.SecondsToolTip = "Seconds per pledge/sale for this item. Blank = use the default above.";
        TrackingRows.PointsToolTip = "Points per pledge/sale for this item. Blank = use the default above.";
        TrackingRows.WireInput = WireControl;
        TrackingRows.RowAdded += DecorateRow;
        TrackingRows.RowDeleted += OnRowDeleted;

        SimNameBox.SelectionChanged += SimNameBox_SelectionChanged;
        SimNameBox.GotFocus += (_, _) => SimNameBox.IsDropDownOpen = true;

        Loaded += (_, _) => {
            IntegrationEvents.ConnectionUpdated += UpdateStatus;
            MakeShipTrackingRegistry.TrackingUpdated -= OnTrackingUpdated;
            MakeShipTrackingRegistry.TrackingUpdated += OnTrackingUpdated;
            RegisterUnsavedChangeHandlers();
            UpdateStatus(Utils.GetConnection(SubathonEventSource.MakeShip, nameof(SubathonEventSource.MakeShip)));
        };
        Unloaded += (_, _) => { IntegrationEvents.ConnectionUpdated -= UpdateStatus; };

        if (FeatureFlags.MakeShipMarkAsExperimental) {
            ExperimentalFlag.IsVisible = true;
            ExperimentalFlag.Foreground = Brushes.Orange;
        }
    }

    public override void Init(SettingsView host) {
        Host = host;
        Dispatcher.UIThread.Post(ReloadTrackingRows);
    }

    private void ReloadTrackingRows() {
        TrackingRows.ClearRows();

        List<SubathonValue> overrides;
        using (AppDbContext db = _factory.CreateDbContext()) {
            overrides = db.SubathonValues.AsNoTracking()
                .Where(sv => sv.EventType == SubathonEventType.MakeShipPledge ||
                             sv.EventType == SubathonEventType.MakeShipSale)
                .Where(sv => sv.Meta != "DEFAULT" && sv.Meta != "")
                .ToList();
        }

        foreach (MakeShipTracking tracking in MakeShipTrackingRegistry.All()
                     .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)) {
            SubathonValue? ov = overrides.FirstOrDefault(sv =>
                string.Equals(sv.Meta, tracking.Name, StringComparison.OrdinalIgnoreCase));
            TrackedValueRow row = TrackingRows.AddRow(tracking, tracking.Url,
                seconds: ov != null ? $"{ov.Seconds}" : "",
                points: ov != null ? $"{ov.Points}" : "");
            DecorateRow(row);
        }

        RefreshSimNameCombo();
    }

    private void RefreshSimNameCombo() {
        string current = SimNameBox.Text ?? "";
        var names = new List<string> { "DEFAULT" };
        names.AddRange(MakeShipTrackingRegistry.All()
            .Select(t => t.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        SimNameBox.ItemsSource = names;
        if (string.IsNullOrWhiteSpace(current))
            SimNameBox.Text = "DEFAULT";
        else
            SimNameBox.Text = current;
    }

    private void SimNameBox_SelectionChanged(object? sender, SelectionChangedEventArgs e) {
        if (SimNameBox.SelectedItem is not string name) return;
        MakeShipTracking? tracking = MakeShipTrackingRegistry.All().FirstOrDefault(t =>
            string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (tracking == null) return;
        SimTypeBox.SelectedIndex =
            MakeShipTrackingRegistry.ClassifyUrl(tracking.Url) == MakeShipProductType.Campaign ? 1 : 0;
    }

    internal override void UpdateStatus(IntegrationConnection? connection) {
        if (connection is not { Source: SubathonEventSource.MakeShip }) return;
        Host.UpdateConnectionStatus(connection.Status, MakeShipStatusText, null);
    }

    private void OnTrackingUpdated(MakeShipTracking tracking) {
        Dispatcher.UIThread.Post(() => {
            TrackedValueRow? row =
                TrackingRows.Rows.FirstOrDefault(r => (r.Item as MakeShipTracking)?.Id == tracking.Id);
            if (row == null) return;
            row.Item = tracking;

            string boxUrl = row.KeyBox.Text ?? "";
            if (boxUrl.Trim() != tracking.Url
                && MakeShipTrackingRegistry.GetSlug(boxUrl) == MakeShipTrackingRegistry.GetSlug(tracking.Url))
                row.KeyBox.Text = tracking.Url;

            RefreshRowStatus(row);
            RefreshSimNameCombo();
        });
    }

    private void TestMakeShip_Click(object? sender, RoutedEventArgs e) {
        bool isPetition = (SimTypeBox.SelectedItem as ComboBoxItem)?.Content?.ToString() != "Campaign";
        if (!int.TryParse(SimCountBox.Text, out int count) || count <= 0) count = 1;
        MakeShipService.Simulate(SimNameBox.Text ?? "", isPetition, count);
    }

    private void DecorateRow(TrackedValueRow row) {
        var salesText = new TextBlock {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Width = 92
        };
        ToolTip.SetTip(salesText, "Current sales quantity");
        var ordersText = new TextBlock {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Width = 96
        };
        ToolTip.SetTip(ordersText, "Current individual pledge/order count");
        var statusText = new TextBlock {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 260
        };

        row.InfoPanel.Children.Add(salesText);
        row.InfoPanel.Children.Add(ordersText);
        row.InfoPanel.Children.Add(statusText);
        row.HostState = new RowInfo { SalesText = salesText, OrdersText = ordersText, StatusText = statusText };
        RefreshRowStatus(row);
    }

    private void OnRowDeleted(TrackedValueRow row) {
        if (row.Item is not MakeShipTracking tracking) return;
        try {
            MakeShipTrackingRegistry.Remove(tracking.Id);
            using AppDbContext db = _factory.CreateDbContext();
            MakeShipTracking? dbRow = db.MakeShipTrackings.FirstOrDefault(t => t.Id == tracking.Id);
            if (dbRow != null) db.MakeShipTrackings.Remove(dbRow);
            if (!string.IsNullOrWhiteSpace(tracking.Name)) {
                List<SubathonValue> orphans = db.SubathonValues
                    .Where(sv => sv.EventType == SubathonEventType.MakeShipPledge ||
                                 sv.EventType == SubathonEventType.MakeShipSale)
                    .ToList()
                    .Where(sv => sv.Meta != "DEFAULT" &&
                                 string.Equals(sv.Meta, tracking.Name, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                db.SubathonValues.RemoveRange(orphans);
            }

            db.SaveChanges();
            _ = Task.Run(() => ServiceManager.MakeShip.RestartAsync());
        }
        catch (Exception ex) {
            _logger?.LogError(ex, "Failed to delete MakeShip Tracked Product");
        }

        RefreshSimNameCombo();
    }

    private static void RefreshRowStatus(TrackedValueRow row) {
        if (row.HostState is not RowInfo info) return;
        var tracking = row.Item as MakeShipTracking;
        bool tracked = tracking?.ProductType is MakeShipProductType.Petition or MakeShipProductType.Campaign;
        bool isPetition = tracking?.ProductType == MakeShipProductType.Petition;

        info.SalesText.Text = tracked ? $"Sales: {tracking!.Sales}" : "Sales: -";
        info.OrdersText.Text = tracked
            ? isPetition ? $"Pledges: {tracking!.Orders}" : $"Orders: {tracking!.Orders}"
            : "Orders: -";

        info.SalesText.FontWeight = tracked && !isPetition ? FontWeight.Bold : FontWeight.Thin;
        info.OrdersText.FontWeight = tracked && isPetition ? FontWeight.Bold : FontWeight.Thin;

        if (tracking == null) {
            info.StatusText.Text = "Not saved";
            info.StatusText.Foreground = Brushes.Gray;
            return;
        }

        if (tracking.Blocked) {
            info.StatusText.Text = "Blocked by MakeShip (403)";
            info.StatusText.Foreground = Brushes.IndianRed;
            ToolTip.SetTip(info.StatusText,
                "MakeShip is refusing requests from the app (403 Forbidden). Retrying in 10 minutes");
            return;
        }

        ToolTip.SetTip(info.StatusText, null);
        switch (tracking.ProductType) {
            case MakeShipProductType.Petition:
            case MakeShipProductType.Campaign:
                bool petition = tracking.ProductType == MakeShipProductType.Petition;
                info.StatusText.Text = $"{(petition ? "Petition" : "Campaign")}: {tracking.Name}";
                info.StatusText.Foreground = tracking.PollFailing ? Brushes.IndianRed : Brushes.Green;
                ToolTip.SetTip(info.StatusText, tracking.PollFailing
                    ? $"{tracking.Name} - last poll failed, retrying"
                    : tracking.Name);
                break;
            case MakeShipProductType.Invalid:
                info.StatusText.Text = "Invalid URL";
                info.StatusText.Foreground = Brushes.IndianRed;
                break;
            default:
                info.StatusText.Text = "Pending...";
                info.StatusText.Foreground = Brushes.Gray;
                break;
        }
    }

    protected internal override void LoadValues(AppDbContext db) {
        var config = AppServices.Provider.GetRequiredService<IConfig>();
        SuppressUnsavedChanges(() => SupporterNamesBox.IsChecked = config.GetBool(
            nameof(SubathonEventSource.MakeShip), MakeShipService.ShowSupporterNamesKey, true));
    }

    protected internal override bool UpdateConfigValueSettings() {
        var config = AppServices.Provider.GetRequiredService<IConfig>();
        return config.SetBool(nameof(SubathonEventSource.MakeShip), MakeShipService.ShowSupporterNamesKey,
            SupporterNamesBox.IsChecked ?? true);
    }

    public override bool UpdateValueSettings(AppDbContext db) {
        bool hasUpdated = SaveValue(db, SubathonEventType.MakeShipPledge, PledgeBox, PledgeBox2);
        hasUpdated |= SaveValue(db, SubathonEventType.MakeShipSale, OrderBox, OrderBox2);
        hasUpdated |= SaveTrackings(db);
        return hasUpdated;
    }

    private static bool SaveValue(AppDbContext db, SubathonEventType eventType, TextBox secondsBox, TextBox pointsBox) {
        var hasUpdated = false;
        SubathonValue? value = db.SubathonValues.FirstOrDefault(sv =>
            sv.EventType == eventType && (sv.Meta == "DEFAULT" || sv.Meta == ""));
        if (value == null) return false;
        if (value.Meta != "DEFAULT") {
            value.Meta = "DEFAULT";
            hasUpdated = true;
        }

        if (Utils.TryParseAmount(secondsBox.Text, out double seconds) && !seconds.Equals(value.Seconds)) {
            value.Seconds = seconds;
            hasUpdated = true;
        }

        if (Utils.TryParseAmount(pointsBox.Text, out double points) && !points.Equals(value.Points)) {
            value.Points = points;
            hasUpdated = true;
        }

        return hasUpdated;
    }

    private bool SaveTrackings(AppDbContext db) {
        var trackingsChanged = false;
        var valuesChanged = false;

        foreach (TrackedValueRow row in
                 TrackingRows.Rows.Where(r => string.IsNullOrWhiteSpace(r.KeyBox.Text)).ToList()) {
            trackingsChanged |= row.Item != null;
            TrackingRows.RemoveRow(row);
        }

        List<SubathonValue> makeShipValues = db.SubathonValues
            .Where(sv => sv.EventType == SubathonEventType.MakeShipPledge ||
                         sv.EventType == SubathonEventType.MakeShipSale)
            .ToList();
        var validMetas = new List<string> { "DEFAULT", "" };

        foreach (TrackedValueRow row in TrackingRows.Rows) {
            string url = (row.KeyBox.Text ?? "").Trim();

            if (row.Item is not MakeShipTracking tracking) {
                tracking = new MakeShipTracking {
                    Url = url,
                    Name = MakeShipTrackingRegistry.GetDisplayNameFromSlug(url)
                };
                db.MakeShipTrackings.Add(tracking);
                MakeShipTrackingRegistry.Upsert(tracking);
                row.Item = tracking;
                trackingsChanged = true;
            }
            else if (!string.Equals(tracking.Url, url, StringComparison.Ordinal)) {
                MakeShipTracking dbRow = db.MakeShipTrackings.FirstOrDefault(t => t.Id == tracking.Id) ?? tracking;
                dbRow.Url = url;
                dbRow.Name = MakeShipTrackingRegistry.GetDisplayNameFromSlug(url);
                dbRow.ShopifyProductId = "";
                dbRow.ProductType = MakeShipProductType.Unknown;
                dbRow.Sales = 0;
                dbRow.Orders = 0;
                tracking.Url = dbRow.Url;
                tracking.Name = dbRow.Name;
                tracking.ShopifyProductId = "";
                tracking.ProductType = MakeShipProductType.Unknown;
                tracking.Sales = 0;
                tracking.Orders = 0;
                MakeShipTrackingRegistry.Upsert(tracking);
                trackingsChanged = true;
            }

            validMetas.Add(tracking.Name);
            valuesChanged |= SaveOverride(db, makeShipValues, row, tracking);
            RefreshRowStatus(row);
        }

        foreach (SubathonValue orphan in makeShipValues
                     .Where(sv => !validMetas.Contains(sv.Meta, StringComparer.OrdinalIgnoreCase)).ToList()) {
            db.SubathonValues.Remove(orphan);
            valuesChanged = true;
        }

        if (trackingsChanged)
            _ = Task.Run(() => ServiceManager.MakeShip.RestartAsync());

        RefreshSimNameCombo();
        return trackingsChanged || valuesChanged;
    }

    private static bool SaveOverride(AppDbContext db, List<SubathonValue> makeShipValues,
        TrackedValueRow row, MakeShipTracking tracking) {
        if (string.IsNullOrWhiteSpace(tracking.Name)) return false;

        SubathonEventType desiredType =
            MakeShipTrackingRegistry.ClassifyUrl(tracking.Url) == MakeShipProductType.Campaign
                ? SubathonEventType.MakeShipSale
                : SubathonEventType.MakeShipPledge;

        List<SubathonValue> existing = makeShipValues
            .Where(sv => string.Equals(sv.Meta, tracking.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();

        string secondsText = (row.SecondsBox.Text ?? "").Trim();
        string pointsText = (row.PointsBox.Text ?? "").Trim();
        if (secondsText.Length == 0 && pointsText.Length == 0) {
            foreach (SubathonValue sv in existing) {
                db.SubathonValues.Remove(sv);
                makeShipValues.Remove(sv);
            }

            return existing.Count > 0;
        }

        double seconds = Utils.TryParseAmount(secondsText, out double s) ? s : 0;
        double points = Utils.TryParseAmount(pointsText, out double p) ? p : 0;

        var updated = false;
        SubathonValue? keep = existing.FirstOrDefault(sv => sv.EventType == desiredType);
        foreach (SubathonValue sv in existing.Where(sv => !ReferenceEquals(sv, keep))) {
            db.SubathonValues.Remove(sv);
            makeShipValues.Remove(sv);
            updated = true;
        }

        if (keep == null) {
            keep = new SubathonValue {
                EventType = desiredType, Meta = tracking.Name,
                Seconds = seconds, Points = points
            };
            db.SubathonValues.Add(keep);
            makeShipValues.Add(keep);
            return true;
        }

        if (!keep.Seconds.Equals(seconds)) {
            keep.Seconds = seconds;
            updated = true;
        }

        if (!keep.Points.Equals(points)) {
            keep.Points = points;
            updated = true;
        }

        if (!string.Equals(keep.Meta, tracking.Name, StringComparison.Ordinal)) {
            keep.Meta = tracking.Name;
            updated = true;
        }

        return updated;
    }

    public override void UpdateCurrencyBoxes(List<string> currencies, string selected) {
    }

    public override (string, string, TextBox?, TextBox?) GetValueBoxes(SubathonValue val) {
        var v = $"{val.Seconds}";
        var p = $"{val.Points}";
        if (val.Meta is not ("" or "DEFAULT")) return (v, p, null, null);
        return val.EventType switch {
            SubathonEventType.MakeShipPledge => (v, p, PledgeBox, PledgeBox2),
            SubathonEventType.MakeShipSale => (v, p, OrderBox, OrderBox2),
            _ => (v, p, null, null)
        };
    }

    private sealed class RowInfo {
        public required TextBlock SalesText { get; init; }
        public required TextBlock OrdersText { get; init; }
        public required TextBlock StatusText { get; init; }
    }
}