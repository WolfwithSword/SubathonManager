using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;

namespace SubathonManager.Core.Models;

[ExcludeFromCodeCoverage]
public class StateValue {
    [Key] public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string TypeName { get; set; } = "String";
}

public static class StateKeys {
    public const string WheelSpinsOwed = "WheelSpinsOwed";

    public const string WidgetBrowserCollapsed = "WidgetBrowserCollapsed";
    public const string WidgetBrowserSkipDeleteConfirm = "WidgetBrowserSkipDeleteConfirm";
    public const string WidgetBrowserAllVersions = "WidgetBrowserAllVersions";
    public const string EditorPreviewLightBg = "EditorPreviewLightBg";
    public const string ActionPaletteCollapsed = "ActionPaletteCollapsed";

    public const string GoalAutoIncrement = "GoalAutoIncrement";

    public const string ScheduleSkipDeleteConfirm = "ScheduleSkipDeleteConfirm";

    // json list
    public const string CustomCommands = "CustomCommands";

    // bigint bitmask of enums
    public const string RecentEventsHiddenTypes = "RecentEventsHiddenTypes";
}