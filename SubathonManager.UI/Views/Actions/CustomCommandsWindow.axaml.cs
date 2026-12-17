using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SubathonManager.Core;
using SubathonManager.Core.Enums;
using SubathonManager.Core.Objects;
using SubathonManager.UI.Controls;
using SubathonManager.UI.Services;
using SubathonManager.UI.UiUtils;

namespace SubathonManager.UI.Views.Actions;

public partial class CustomCommandsWindow : Window {
    private static CustomCommandsWindow? _open;

    private static readonly List<SubathonEventSource> ChatSources = Enum.GetValues<SubathonEventSource>()
        .Where(s => s.GetChatRoles() != ChatRole.None)
        .OrderBy(SubathonEventSourceHelper.GetSourceOrder)
        .ToList();

    private static readonly (ChatRole Role, string Label)[] RoleLabels = [
        (ChatRole.Broadcaster, "Broadcaster"), (ChatRole.Moderator, "Mods"), (ChatRole.Vip, "VIPs"),
        (ChatRole.Viewer, "Everyone")
    ];

    private readonly ILogger? _logger = AppServices.Provider.GetService<ILogger<CustomCommandsWindow>>();
    private bool _closeConfirmed;
    private List<CustomCommand> _commands = [];
    private CustomCommand? _dragCommand;
    private int _dragTargetIndex = -1;
    private string _savedState = "";
    private CustomCommand? _selected;
    private int _suppress;

    public CustomCommandsWindow() {
        InitializeComponent();
        WindowIcons.Apply(this);

        foreach (CheckBox? check in ChatSources.Select(source => new CheckBox {
                     Content = source == SubathonEventSource.External ? "External" : source.GetDescription(),
                     Tag = source, Margin = new Thickness(0, 0, 16, 0)
                 })) {
            check.IsCheckedChanged += Field_Changed;
            SourcesPanel.Children.Add(check);
        }

        foreach ((ChatRole role, string label) in RoleLabels) {
            var check = new CheckBox { Content = label, Tag = role };
            check.IsCheckedChanged += Field_Changed;
            RolesPanel.Children.Add(check);
        }

        NameBox.TextChanged += Field_Changed;
        WhitelistBox.TextChanged += Field_Changed;

        LoadSaved(null);
        ServiceManager.Actions.CustomActionsChanged += OnActionsChanged;
        Closing += Window_Closing;
        Closed += (_, _) => {
            ServiceManager.Actions.CustomActionsChanged -= OnActionsChanged;
            _open = null;
        };
    }

    public static void Open(Window? anchor) {
        if (_open != null) {
            if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
            _open.Activate();
            return;
        }

        _open = new CustomCommandsWindow();
        UiHelpers.CenterOver(_open, anchor);
        _open.Show();
    }

    private string CurrentState => JsonSerializer.Serialize(_commands, ActionGraph.JsonOptions);

    private void LoadSaved(Guid? select) {
        _commands = ServiceManager.Actions.CustomCommands.Select(c => c.Clone()).ToList();
        _savedState = CurrentState;
        _selected = _commands.FirstOrDefault(c => c.Id == select) ?? _commands.FirstOrDefault();
        ShowSelected();
        Refresh();
    }

    private void OnActionsChanged() {
        Dispatcher.UIThread.Post(() => {
            Refresh();
            RefreshActions();
        });
    }

    private void Refresh() {
        string search = (SearchBox.Text ?? "").Trim().TrimStart('!');
        List<CustomCommand> shown = _commands
            .Where(c => c.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();

        _suppress++;
        try {
            if (!CommandList.Items.OfType<ListBoxItem>().Select(i => i.Tag as CustomCommand).SequenceEqual(shown)) {
                CommandList.Items.Clear();
                foreach (CustomCommand command in shown) CommandList.Items.Add(new ListBoxItem { Tag = command });
            }

            List<ListBoxItem> rows = CommandList.Items.OfType<ListBoxItem>().ToList();
            foreach (ListBoxItem row in rows) row.Content = BuildRow((CustomCommand)row.Tag!);
            CommandList.SelectedItem = rows.FirstOrDefault(i => ReferenceEquals(i.Tag, _selected));
        }
        finally {
            _suppress--;
        }

        UiHelpers.UpdateButtonPendingBorder(SaveBorder, CurrentState != _savedState);
    }

    private Control BuildRow(CustomCommand command) {
        IReadOnlyList<CustomAction> actions = ServiceManager.Actions.ActionsFor(command);
        string linked = string.Join(", ", actions.Take(2).Select(a => Shorten(a.Name, 16)))
                        + (actions.Count > 2 ? $" +{actions.Count - 2}" : "");

        var label = new StackPanel {
            Opacity = command.Enabled ? 1 : 0.5, VerticalAlignment = VerticalAlignment.Center,
            Children = {
                new TextBlock {
                    Text = $"!{command.Name}", FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                new TextBlock {
                    Text = linked, FontSize = 11, Foreground = Brushes.Gray, IsVisible = actions.Count > 0,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            }
        };

        var toggle = new Button {
            Classes = { "opaquesecondary", "iconbtn" }, Width = 24, Height = 24, Padding = new Thickness(2),
            Content = new SymIcon { Glyph = command.Enabled ? "ToggleRight16" : "ToggleLeft16" }
        };
        ToolTip.SetTip(toggle, command.Enabled ? "Disable" : "Enable");
        toggle.Click += (_, _) => ToggleEnabled(command);

        var delete = new Button {
            Classes = { "danger", "iconbtn" }, Width = 24, Height = 24, Padding = new Thickness(2),
            Content = new SymIcon { Glyph = "Delete16" }
        };
        ToolTip.SetTip(delete, "Delete");
        delete.Click += (_, _) => Delete(command);

        var buttons = new StackPanel {
            Classes = { "actions" }, Orientation = Orientation.Horizontal, Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Children = { toggle, delete }
        };

        Grid.SetColumn(label, 1);
        Grid.SetColumn(buttons, 1);

        return new Grid {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Children = { CreateDragGrip(command), label, buttons }
        };
    }

    private Border CreateDragGrip(CustomCommand command) {
        var grip = new Border {
            Width = 18, Margin = new Thickness(-6, 0, 4, 0), Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.SizeAll),
            Child = new SymIcon {
                Glyph = "ReOrderDotsVertical20", Opacity = 0.6,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
        ToolTip.SetTip(grip, "Drag to reorder");

        grip.PointerPressed += (_, e) => {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;

            _dragCommand = command;
            _dragTargetIndex = _commands.IndexOf(command);
            SetRowOpacity(command, 0.6);
            e.Pointer.Capture(grip);
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) => DragMove(e);
        grip.PointerReleased += (_, e) => {
            FinishDrag(true);
            e.Pointer.Capture(null);
        };
        grip.PointerCaptureLost += (_, _) => FinishDrag(false);
        return grip;
    }

    private void SetRowOpacity(CustomCommand command, double opacity) {
        if (CommandList.Items.OfType<ListBoxItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, command)) is { } row)
            row.Opacity = opacity;
    }

    private void DragMove(PointerEventArgs e) {
        if (_dragCommand == null) return;

        double y = e.GetPosition(CommandList).Y;

        if (CommandList.Scroll is { } scroll) {
            double furthest = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);

            if (y < 24) scroll.Offset = scroll.Offset.WithY(Math.Max(0, scroll.Offset.Y - 12));
            else if (y > CommandList.Bounds.Height - 24)
                scroll.Offset = scroll.Offset.WithY(Math.Min(furthest, scroll.Offset.Y + 12));
        }

        int from = _commands.IndexOf(_dragCommand);
        List<ListBoxItem> rows = CommandList.Items.OfType<ListBoxItem>().ToList();

        for (var i = 0; i < rows.Count; i++) {
            if (rows[i].TranslatePoint(default, CommandList) is not { } origin) continue;

            double bottom = origin.Y + rows[i].Bounds.Height;
            if (y > bottom && i < rows.Count - 1) continue;

            int target = _commands.IndexOf((CustomCommand)rows[i].Tag!);
            _dragTargetIndex = target;

            DropLine.IsVisible = target != from;
            DropLine.Margin = new Thickness(0, target < from ? Math.Max(0, origin.Y - 5) : bottom - 6, 0, 0);
            return;
        }
    }

    private void FinishDrag(bool apply) {
        if (_dragCommand is not { } moving) return;

        int from = _commands.IndexOf(moving);
        int to = _dragTargetIndex;
        _dragCommand = null;
        _dragTargetIndex = -1;
        DropLine.IsVisible = false;
        SetRowOpacity(moving, 1);

        if (!apply || from < 0 || to < 0 || to >= _commands.Count || from == to) return;

        _commands.RemoveAt(from);
        _commands.Insert(to, moving);
        Refresh();
    }

    private static string Shorten(string text, int length) {
        return text.Length > length ? $"{text[..(length - 3)]}..." : text;
    }

    private void ShowSelected() {
        DetailPanel.IsVisible = _selected != null;
        if (_selected is not { } command) return;

        _suppress++;
        try {
            NameBox.Text = command.Name;
            EnabledSwitch.IsChecked = command.Enabled;
            WhitelistBox.Text = command.Whitelist;

            foreach (CheckBox check in SourcesPanel.Children.OfType<CheckBox>())
                check.IsChecked = command.Sources.Contains((SubathonEventSource)check.Tag!);

            foreach (CheckBox check in RolesPanel.Children.OfType<CheckBox>())
                check.IsChecked = (ChatRole)check.Tag! == ChatRole.Broadcaster
                                  || command.Roles.HasFlag((ChatRole)check.Tag!);
        }
        finally {
            _suppress--;
        }

        RefreshRoles(command);
        RefreshActions();
    }

    private void RefreshRoles(CustomCommand command) {
        foreach (CheckBox check in RolesPanel.Children.OfType<CheckBox>()) {
            var role = (ChatRole)check.Tag!;
            string label = RoleLabels.First(r => r.Role == role).Label;

            if (role is ChatRole.Broadcaster or ChatRole.Viewer) {
                check.IsEnabled = role == ChatRole.Viewer;
                continue;
            }

            List<SubathonEventSource> supported = ChatSources
                .Where(s => s.GetChatRoles().HasFlag(role) && command.Sources.Contains(s)).ToList();
            check.IsEnabled = supported.Count > 0;
            check.Content = supported.Count > 0 ? $"{label} ({string.Join(", ", supported)})" : label;
        }
    }

    private void RefreshActions() {
        ActionsPanel.Children.Clear();
        if (_selected == null) return;

        foreach (CustomAction action in ServiceManager.Actions.ActionsFor(_selected)) {
            var open = new Button {
                Classes = { "opaquesecondary" }, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(10, 4),
                Opacity = action.Disabled ? 0.5 : 1,
                Content = new TextBlock { Text = Shorten(action.Name, 24) }
            };
            ToolTip.SetTip(open, action.Name);
            open.Click += (_, _) => OpenEditor(action.Id);
            ActionsPanel.Children.Add(open);
        }
    }

    private void OpenEditor(Guid id) {
        if (ServiceManager.Actions.GetCustomAction(id) is { } action)
            UiHelpers.CenterOver(ActionEditorWindow.Open(action), this);
    }

    private void CommandList_SelectionChanged(object? sender, SelectionChangedEventArgs e) {
        if (_suppress > 0) return;
        _selected = (CommandList.SelectedItem as ListBoxItem)?.Tag as CustomCommand;
        ShowSelected();
    }

    private void Field_Changed(object? sender, RoutedEventArgs e) {
        if (_suppress > 0 || _selected is not { } command) return;

        command.Name = (NameBox.Text ?? "").Trim().TrimStart('!');
        command.Enabled = EnabledSwitch.IsChecked == true;
        command.Whitelist = (WhitelistBox.Text ?? "").Trim();
        command.Sources = SourcesPanel.Children.OfType<CheckBox>().Where(c => c.IsChecked == true)
            .Select(c => (SubathonEventSource)c.Tag!).ToList();
        command.Roles = RolesPanel.Children.OfType<CheckBox>()
            .Where(c => c.IsChecked == true && (ChatRole)c.Tag! != ChatRole.Broadcaster)
            .Aggregate(ChatRole.None, (roles, check) => roles | (ChatRole)check.Tag!);

        StatusText.Text = "";
        RefreshRoles(command);
        Refresh();
    }

    private void SearchBox_TextChanged(object? sender, TextChangedEventArgs e) {
        Refresh();
    }

    private void Add_Click(object? sender, RoutedEventArgs e) {
        SearchBox.Text = "";
        _selected = new CustomCommand { Sources = ChatSources.Where(s => s != SubathonEventSource.External).ToList() };
        _commands.Add(_selected);
        ShowSelected();
        Refresh();
        NameBox.Focus();
    }

    private void Delete_Click(object? sender, RoutedEventArgs e) {
        if (_selected != null) Delete(_selected);
    }

    private void Delete(CustomCommand command) {
        _commands.Remove(command);
        StatusText.Text = "";

        if (ReferenceEquals(_selected, command)) {
            _selected = _commands.FirstOrDefault();
            ShowSelected();
        }

        Refresh();
    }

    private void ToggleEnabled(CustomCommand command) {
        command.Enabled = !command.Enabled;
        StatusText.Text = "";
        if (ReferenceEquals(_selected, command)) ShowSelected();
        Refresh();
    }

    private async void Save_Click(object? sender, RoutedEventArgs e) {
        await SaveAsync();
    }

    private async Task<bool> SaveAsync() {
        string? error;
        try {
            error = await ServiceManager.Actions.SaveCustomCommandsAsync(_commands);
        }
        catch (Exception ex) {
            _logger?.LogError(ex, "[Commands] Saving custom commands failed");
            error = $"Could not save: {ex.Message}";
        }

        StatusText.Text = error ?? "";
        if (error != null) return false;

        LoadSaved(_selected?.Id);
        return true;
    }

    private async void Link_Click(object? sender, RoutedEventArgs e) {
        if (!await SaveAsync() || _selected is not { } command) return;

        var menu = new MenuFlyout();
        var create = new MenuItem { Header = new TextBlock { Text = "New Action", FontWeight = FontWeight.SemiBold } };
        create.Click += async (_, _) => await LinkAsync(command, new CustomAction { Name = $"!{command.Name}" });
        menu.Items.Add(create);
        menu.Items.Add(new Separator());

        HashSet<Guid> linked = ServiceManager.Actions.ActionsFor(command).Select(a => a.Id).ToHashSet();
        foreach (CustomAction action in ServiceManager.Actions.CustomActions.Where(a => !linked.Contains(a.Id))) {
            var item = new MenuItem { Header = new TextBlock { Text = action.Name } };
            item.Click += async (_, _) => await LinkAsync(command, action);
            menu.Items.Add(item);
        }

        menu.ShowAt(LinkButton);
    }

    private async Task LinkAsync(CustomCommand command, CustomAction action) {
        if (ActionEditorWindow.IsOpen(action.Id)) {
            OpenEditor(action.Id);
            StatusText.Text = $"Close the editor for \"{action.Name}\" before linking it";
            return;
        }

        if (action.Graph.PlainStarts().Count > 0) {
            var dialog = new FAContentDialog {
                Title = "Link action",
                Content = new TextBlock {
                    Text = $"\"{action.Name}\" will start from !{command.Name}. Wheel items, prompts, Run Action steps, " +
                           "!runaction and Run Now will no longer run the steps after the trigger.",
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = "Link",
                CloseButtonText = "Cancel"
            };
            if (await dialog.ShowAsync(this) != FAContentDialogResult.Primary) return;
        }

        try {
            await ServiceManager.Actions.LinkCommandAsync(command, action);
        }
        catch (Exception ex) {
            _logger?.LogError(ex, "[Commands] Linking !{Command} to {Action} failed", command.Name, action.Name);
            StatusText.Text = $"Could not link \"{action.Name}\": {ex.Message}";
            return;
        }

        if (action.Graph.Nodes.Count == 0) OpenEditor(action.Id);
    }

    private async void Window_Closing(object? sender, WindowClosingEventArgs e) {
        if (_closeConfirmed || CurrentState == _savedState) return;
        e.Cancel = true;

        var dialog = new FAContentDialog {
            Title = "Unsaved changes",
            Content = "Save changes to your custom commands before closing?",
            PrimaryButtonText = "Save",
            SecondaryButtonText = "Discard",
            CloseButtonText = "Cancel"
        };
        FAContentDialogResult choice = await dialog.ShowAsync(this);
        if (choice == FAContentDialogResult.None) return;
        if (choice == FAContentDialogResult.Primary && !await SaveAsync()) return;

        _closeConfirmed = true;
        Close();
    }
}
