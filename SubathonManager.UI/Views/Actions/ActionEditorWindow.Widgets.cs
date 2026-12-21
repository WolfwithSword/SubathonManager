using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SubathonManager.Core;
using SubathonManager.Core.Enums;
using SubathonManager.Core.Models;
using SubathonManager.Core.Objects;
using SubathonManager.Data;
using SubathonManager.Data.Widgets;
using SubathonManager.UI.Controls;
// ReSharper disable NullableWarningSuppressionIsUsed

namespace SubathonManager.UI.Views.Actions;

public partial class ActionEditorWindow {
    private readonly List<(string Name, CheckBox? Send, TextBox Value)> _widgetRows = [];
    private List<WidgetCatalogEntry>? _installedWidgets;
    private List<Route>? _overlays;
    private WidgetChoice? _pickedWidget;
    private List<WidgetChoice> _filterWidgets = [];

    private string? _widgetPanelFor;

    private sealed record WidgetChoice(string Value, string Name);

    private void WireWidgetPanel() {
        WidgetPickButton.Click += async (_, _) => {
            try {
                await PickWidgetAsync();
            }
            catch (Exception ex) {
                _logger?.LogError(ex, "[ActionEditor] Picking a widget failed");
            }
        };
        OverlayPickBox.SelectionChanged += (_, _) => WriteWidgetStep();
        WidgetKeyBox.TextChanged += (_, _) => WriteWidgetStep();
        WidgetFilterButton.Click += async (_, _) => {
            try {
                await PickFilterWidgetsAsync();
            }
            catch (Exception ex) {
                _logger?.LogError(ex, "[ActionEditor] Picking widgets failed");
            }
        };
        OverlayFilter.SelectionChanged += (_, _) => WriteWidgetStep();
    }

    private async Task ShowWidgetStepAsync(ActionNode node) {
        _widgetPanelFor = null;
        ActionStep step = node.Step;
        ActionStepType type = step.Type;

        WidgetPickPanel.IsVisible = type is ActionStepType.AddWidget or ActionStepType.ModifyWidget;
        OverlayPickPanel.IsVisible = type == ActionStepType.AddWidget;
        WidgetKeyPanel.IsVisible = type != ActionStepType.RemoveActionWidgets;
        WidgetKeyBox.PlaceholderText = type == ActionStepType.AddWidget ? "random if blank" : "e.g. %widget%";
        WidgetFilterPanel.IsVisible = type == ActionStepType.RemoveActionWidgets;
        WidgetPropsPanel.IsVisible = WidgetPickPanel.IsVisible;

        _suppress++;
        try {
            WidgetKeyBox.Text = step.Key ?? "";
            WidgetPropRows.Children.Clear();
        }
        finally {
            _suppress--;
        }

        try {
            await LoadWidgetChoicesAsync();
        }
        catch (Exception ex) {
            _logger?.LogError(ex, "[ActionEditor] Loading installed widgets and overlays failed");
        }

        if (SelectedNode != node) return;

        List<WidgetChoice> widgets = (_installedWidgets ?? [])
            .Select(e => new WidgetChoice(e.PackId, $"{e.Name} ({e.Author})")).ToList();
        List<WidgetChoice> overlays = (_overlays ?? []).Select(r => new WidgetChoice($"{r.Id}", r.Name)).ToList();

        _suppress++;
        try {
            WidgetChoice? picked = widgets.FirstOrDefault(c => c.Value == step.Target)
                                   ?? widgets.FirstOrDefault(c => step.TargetName != null && c.Name == step.TargetName);
            bool missing = picked == null && !string.IsNullOrEmpty(step.Target);

            ShowPickedWidget(missing ? new WidgetChoice(step.Target, step.TargetName ?? step.Target) : picked, missing);
            FillChoices(OverlayPickBox, overlays, step.Scope, step.ScopeName);

            ShowFilterWidgets((step.Widgets ?? [])
                .Select(id => widgets.FirstOrDefault(c => c.Value.Equals(id, StringComparison.OrdinalIgnoreCase))
                              ?? new WidgetChoice(id, $"{id} (missing)"))
                .ToList());
            OverlayFilter.SetOptions(overlays.Select(c => new FilterOption { Label = c.Name, Value = c.Value }));
            OverlayFilter.SetSelected(step.Overlays ?? []);
        }
        finally {
            _suppress--;
        }

        await BuildWidgetRowsAsync(node);
    }

    private async Task LoadWidgetChoicesAsync() {
        if (_installedWidgets != null && _overlays != null) return;

        var factory = AppServices.Provider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        List<WidgetCatalogEntry> entries = await WidgetCatalog.RefreshAsync(factory);
        _installedWidgets = entries.Where(e => !string.IsNullOrWhiteSpace(e.PackId))
            .GroupBy(e => e.PackId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.MaxBy(e => e.Version, Comparer<string>.Create(WidgetPackPaths.CompareVersions))!)
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        await using AppDbContext db = await factory.CreateDbContextAsync();
        _overlays = (await db.Routes.AsNoTracking().ToListAsync())
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task PickWidgetAsync() {
        if (SelectedNode is not { } node) return;

        WidgetCatalogEntry? entry = await WidgetBrowserDialog.PickAsync(this);
        if (entry == null || SelectedNode != node) return;

        if (_installedWidgets?.Any(e => e.PackId == entry.PackId) != true) {
            _installedWidgets = null;
            await LoadWidgetChoicesAsync();
        }

        ShowPickedWidget(new WidgetChoice(entry.PackId, $"{entry.Name} ({entry.Author})"));
        WriteWidgetStep();
        await BuildWidgetRowsAsync(node);
    }

    private async Task PickFilterWidgetsAsync() {
        if (SelectedNode is not { } node) return;

        List<WidgetCatalogEntry>? entries =
            await WidgetBrowserDialog.PickManyAsync(this, _filterWidgets.Select(c => c.Value));
        if (entries == null || SelectedNode != node) return;

        ShowFilterWidgets(entries.DistinctBy(e => e.PackId, StringComparer.OrdinalIgnoreCase)
            .Select(e => new WidgetChoice(e.PackId, $"{e.Name} ({e.Author})")).ToList());
        WriteWidgetStep();
    }

    private void ShowFilterWidgets(List<WidgetChoice> choices) {
        _filterWidgets = choices;
        WidgetFilterButton.Content = choices.Count == 0 ? "All (no filter)" : string.Join(", ", choices.Select(c => c.Name));
    }

    private void ShowPickedWidget(WidgetChoice? choice, bool missing = false) {
        _pickedWidget = choice;
        WidgetPickButton.Content = choice == null ? "Pick a widget"
            : missing ? $"{choice.Name} (missing)" : choice.Name;
    }

    private static void FillChoices(ComboBox box, List<WidgetChoice> choices, string? picked, string? pickedName) {
        box.Items.Clear();
        foreach (WidgetChoice choice in choices) box.Items.Add(new ComboBoxItem { Content = choice.Name, Tag = choice });

        List<ComboBoxItem> items = box.Items.OfType<ComboBoxItem>().ToList();
        ComboBoxItem? selected = items.FirstOrDefault(i => ((WidgetChoice)i.Tag!).Value == (picked ?? ""))
                                 ?? items.FirstOrDefault(i => pickedName != null
                                                              && ((WidgetChoice)i.Tag!).Name == pickedName);

        if (selected == null && !string.IsNullOrEmpty(picked)) {
            selected = new ComboBoxItem {
                Content = $"{pickedName ?? picked} (missing)", Tag = new WidgetChoice(picked, pickedName ?? picked)
            };
            box.Items.Add(selected);
        }

        box.SelectedItem = selected;
    }

    private async Task BuildWidgetRowsAsync(ActionNode node) {
        _widgetPanelFor = null;
        if (!WidgetPropsPanel.IsVisible) {
            _widgetPanelFor = node.Id;
            return;
        }

        ActionStep step = node.Step;
        WidgetCatalogEntry? entry = _installedWidgets?.FirstOrDefault(e => e.PackId == step.Target);
        List<(string Name, string Default)> properties;

        try {
            properties = await Task.Run(() => WidgetPropertiesOf(entry));
        }
        catch (Exception ex) {
            _logger?.LogError(ex, "[ActionEditor] Reading the properties of {Widget} failed", entry?.Name);
            properties = WidgetPropertiesOf(null);
        }

        if (SelectedNode != node) return;

        Dictionary<string, string> sent = step.BodyArguments()
            .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.OrdinalIgnoreCase);
        properties.AddRange(sent.Keys
            .Where(name => properties.All(p => !p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            .Select(name => (name, "")));

        bool modify = step.Type == ActionStepType.ModifyWidget;
        WidgetPropRows.Children.Clear();
        _widgetRows.Clear();

        _suppress++;
        try {
            foreach ((string name, string fallback) in properties)
                WidgetPropRows.Children.Add(BuildWidgetRow(name, fallback, sent.GetValueOrDefault(name), modify));
        }
        finally {
            _suppress--;
        }

        _widgetPanelFor = node.Id;
    }

    private Grid BuildWidgetRow(string name, string fallback, string? value, bool modify) {
        var label = new TextBlock {
            Text = name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTip.SetTip(label, name);

        var box = new TextBox { Height = 30, Text = value ?? "", PlaceholderText = fallback };
        CheckBox? send = modify ? new CheckBox { IsChecked = value != null, MinWidth = 0 } : null;

        box.TextChanged += (_, _) => {
            if (_suppress > 0 || !box.IsKeyboardFocusWithin) return;
            if (send is { IsChecked: not true }) send.IsChecked = true;
            else WriteWidgetStep();
        };

        if (send != null) send.IsCheckedChanged += (_, _) => WriteWidgetStep();

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,110,*"), ColumnSpacing = 6 };
        if (send != null) row.Children.Add(send);
        Grid.SetColumn(label, 1);
        Grid.SetColumn(box, 2);
        row.Children.Add(label);
        row.Children.Add(box);

        _widgetRows.Add((name, send, box));
        return row;
    }

    private static List<(string Name, string Default)> WidgetPropertiesOf(WidgetCatalogEntry? entry) {
        WidgetPackInstaller.InstalledPack? pack = entry == null
            ? null
            : WidgetPackInstaller.MountInPlace(WidgetCatalog.ToAbsolutePath(entry.PackPath));
        WidgetMeta? meta = pack == null ? null : new WidgetEntityHelper(null, null).ExtractWidgetMetadataSync(pack.HtmlPath);

        // the toplevel common vars
        var defaults = new Dictionary<string, string> {
            ["name"] = pack?.Manifest.Name ?? "", ["x"] = "0", ["y"] = "0", ["visible"] = "true",
            ["width"] = meta == null ? "" : $"{meta.Width}", ["height"] = meta == null ? "" : $"{meta.Height}",
            ["scale_x"] = entry == null ? "" : $"{entry.ScaleX}", ["scale_y"] = entry == null ? "" : $"{entry.ScaleY}"
        };

        List<(string Name, string Default)> properties =
            Widget.ActionProperties.Select(p => (p, defaults.GetValueOrDefault(p, ""))).ToList();
        if (pack == null || meta == null) return properties;

        var probe = new Widget(pack.Manifest.Name, pack.HtmlPath);
        properties.AddRange(probe.ExtractCssVariablesFromFiles().Select(v => ($"css.{v.Name}", v.Value)));
        properties.AddRange(meta.Vars.Select(v => ($"js.{v.Key}", v.Value.ValueToString())));
        properties.AddRange(WidgetVariableTypeHelper.FontVariables.Select(font => ($"js.{font}s", "")));
        return properties;
    }

    private void WriteWidgetStep() {
        if (_suppress > 0 || SelectedNode is not { } node || _widgetPanelFor != node.Id
            || !node.Step.Type.IsWidgetStep()) return;

        ActionStep step = node.Step;
        step.Key = WidgetKeyPanel.IsVisible ? NullIfBlank(WidgetKeyBox.Text) : null;

        if (WidgetPickPanel.IsVisible) {
            WidgetChoice? widget = _pickedWidget;
            step.Target = widget?.Value ?? "";
            step.TargetName = string.IsNullOrEmpty(widget?.Value) ? null : widget.Name;

            step.Body = NullIfBlank(string.Join("\n", _widgetRows
                .Where(r => r.Send != null ? r.Send.IsChecked == true : !string.IsNullOrEmpty(r.Value.Text))
                .Select(r => $"{r.Name}={r.Value.Text}")));
        }

        if (OverlayPickPanel.IsVisible) {
            WidgetChoice? overlay = (OverlayPickBox.SelectedItem as ComboBoxItem)?.Tag as WidgetChoice;
            step.Scope = NullIfBlank(overlay?.Value);
            step.ScopeName = NullIfBlank(overlay?.Name);
        }

        if (WidgetFilterPanel.IsVisible) {
            List<string> widgets = _filterWidgets.Select(c => c.Value).ToList();
            List<string> overlays = OverlayFilter.SelectedOptions.Select(o => o.Value).ToList();
            step.Widgets = widgets.Count == 0 ? null : widgets;
            step.Overlays = overlays.Count == 0 ? null : overlays;
        }

        RefreshFieldVisibility(step);
        RefreshNodes();
        Validate();
        MarkDirty();
    }
}
