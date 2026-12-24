using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SubathonManager.Core.Events;
using SubathonManager.Core.Models;
using SubathonManager.Data;
using SubathonManager.Data.Widgets;
using SubathonManager.Services;
using SubathonManager.UI.Controls;
using SubathonManager.UI.UiUtils;

namespace SubathonManager.UI.Views.Actions;

public partial class ActionsView {
    private void OnManagedWidgetUpserted(Widget widget, bool reload) {
        QueueManagedWidgetsRefresh();
    }

    private void OnManagedWidgetRemoved(Guid routeId, Guid widgetId) {
        QueueManagedWidgetsRefresh();
    }

    private void RefreshManagedWidgets_Click(object? sender, RoutedEventArgs e) {
        QueueManagedWidgetsRefresh();
    }

    private void QueueManagedWidgetsRefresh() {
        Dispatcher.UIThread.Post(async void () => {
            try {
                await RefreshManagedWidgetsAsync();
            }
            catch (Exception ex) {
                _logger?.LogError(ex, "[Actions] Listing managed widgets failed");
                ManagedWidgetsStatusText.Text = $"Could not list managed widgets: {ex.Message}";
            }
        });
    }

    private async Task RefreshManagedWidgetsAsync() {
        await WidgetCatalog.LoadIndexAsync(_factory);
        await using AppDbContext db = await _factory.CreateDbContextAsync();
        List<Widget> widgets = await db.Widgets.AsNoTracking().Where(w => w.ActionKey != null).ToListAsync();
        Dictionary<Guid, string> overlays = await db.Routes.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.Name);

        ManagedWidgetsPanel.Children.Clear();
        ManagedWidgetsStatusText.Text = widgets.Count == 0 ? "No widgets are managed by actions" : "";

        foreach (Widget widget in widgets
                     .OrderBy(w => overlays.GetValueOrDefault(w.RouteId, ""), StringComparer.OrdinalIgnoreCase)
                     .ThenByDescending(w => w.Z))
            ManagedWidgetsPanel.Children.Add(BuildManagedWidgetCard(widget,
                overlays.GetValueOrDefault(widget.RouteId, "(missing overlay)")));
    }

    private Border BuildManagedWidgetCard(Widget widget, string overlay) {
        WidgetCatalogEntry? entry = WidgetCatalog.EntryForWidget(widget.HtmlPath);
        string source = entry == null
            ? "Not an installed widget"
            : string.Join(" ", new[] {
                entry.Name, WidgetPackPaths.DisplayVersion(entry.Version),
                string.IsNullOrWhiteSpace(entry.Author) ? "" : $"by {entry.Author}"
            }.Where(part => part.Length > 0));
        if (!string.IsNullOrWhiteSpace(entry?.Group)) source += $" | Theme: {entry.Group}";

        var info = new StackPanel {
            Spacing = 2,
            Children = {
                new TextBlock { Text = widget.Name, FontWeight = FontWeight.SemiBold, FontSize = 14 },
                GrayLine(source),
                GrayLine($"Overlay: {overlay} | x {widget.X}, y {widget.Y} | {widget.Width} by {widget.Height}"
                         + $" | scale {widget.ScaleX}, {widget.ScaleY} | z {widget.Z}"),
                new SelectableTextBlock {
                    Text = $"Key: {widget.ActionKey} | ID: {widget.Id}", FontSize = 12, Foreground = Brushes.Gray
                }
            }
        };

        Button visible = IconButton(widget.Visibility ? "Eye20" : "EyeOff20", "Toggle Visibility");
        visible.Click += async (_, _) => {
            try {
                await SetManagedWidgetVisibleAsync(widget, !widget.Visibility);
                visible.Content = new SymIcon { Glyph = widget.Visibility ? "Eye20" : "EyeOff20" };
            }
            catch (Exception ex) {
                _logger?.LogError(ex, "[Actions] Toggling widget {Id} failed", widget.Id);
                ManagedWidgetsStatusText.Text = $"Could not change \"{widget.Name}\": {ex.Message}";
            }
        };

        Button copy = IconButton("Flash20", "Copy key");
        copy.Click += async (_, _) => await UiHelpers.TrySetClipboardTextAsync(widget.ActionKey ?? "");

        Button open = IconButton("Edit20", "Edit in the overlay editor");
        open.Click += async (_, _) => {
            try {
                await OpenManagedWidgetAsync(widget);
            }
            catch (Exception ex) {
                _logger?.LogError(ex, "[Actions] Opening widget {Id} failed", widget.Id);
            }
        };

        Button delete = IconButton("Delete20", "Delete");
        delete.Click += async (_, _) => {
            try {
                await DeleteManagedWidgetAsync(widget, overlay);
            }
            catch (Exception ex) {
                _logger?.LogError(ex, "[Actions] Deleting widget {Id} failed", widget.Id);
                ManagedWidgetsStatusText.Text = $"Could not delete \"{widget.Name}\": {ex.Message}";
            }
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto"), ColumnSpacing = 8 };
        grid.Children.Add(info);
        Control[] controls = [visible, copy, open, delete];
        for (var i = 0; i < controls.Length; i++) {
            Grid.SetColumn(controls[i], i + 1);
            grid.Children.Add(controls[i]);
        }

        var card = new Border {
            Padding = new Thickness(12, 8), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
            Child = grid, Opacity = widget.Visibility ? 1 : 0.6
        };
        card.SetDynamicResource(Border.BorderBrushProperty, "UiBrushBorder");
        card.SetDynamicResource(Border.BackgroundProperty, "UiBrushControlBackground");
        return card;
    }

    private static TextBlock GrayLine(string text) {
        return new TextBlock {
            Text = text, FontSize = 12, Foreground = Brushes.Gray, TextTrimming = TextTrimming.CharacterEllipsis
        };
    }

    private static Button IconButton(string glyph, string tip) {
        var button = new Button {
            Classes = { "opaquesecondary", "iconbtn" }, Width = 32, Height = 32, Padding = new Thickness(2),
            Content = new SymIcon { Glyph = glyph }, VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(button, tip);
        return button;
    }

    private async Task SetManagedWidgetVisibleAsync(Widget widget, bool show) {
        await using AppDbContext db = await _factory.CreateDbContextAsync();
        await db.Widgets.Where(w => w.Id == widget.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(w => w.Visibility, show));

        widget.Visibility = show;
        OverlayEvents.RaiseWidgetUpserted(widget, show);
    }

    private async Task OpenManagedWidgetAsync(Widget widget) {
        await using AppDbContext db = await _factory.CreateDbContextAsync();
        Route? route = await db.Routes.AsNoTracking().FirstOrDefaultAsync(r => r.Id == widget.RouteId);
        if (route != null) (TopLevel.GetTopLevel(this) as MainWindow)?.OpenRouteEditor(route, widget.Id);
    }

    private async Task DeleteManagedWidgetAsync(Widget widget, string overlay) {
        var dialog = new FAContentDialog {
            Title = "Delete widget",
            Content = $"Delete \"{widget.Name}\" from \"{overlay}\"?",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel"
        };
        if (await dialog.ShowAsync() != FAContentDialogResult.Primary) return;

        await using AppDbContext db = await _factory.CreateDbContextAsync();
        await ActionService.RemoveWidgetsAsync(db, await db.Widgets.Where(w => w.Id == widget.Id).ToListAsync());
    }
}
