using System.Diagnostics.CodeAnalysis;

namespace SubathonManager.Core.Enums;

public enum SubathonCommandType {
    [CommandMeta(Description = "Add Points", RequiresParameter = true)]
    AddPoints,

    [CommandMeta(Description = "Remove Points", RequiresParameter = true)]
    SubtractPoints,

    [CommandMeta(Description = "Set Points", RequiresParameter = true, IsControlType = true)]
    SetPoints,

    [CommandMeta(Description = "Add Time", RequiresParameter = true)]
    AddTime,

    [CommandMeta(Description = "Remove Time", RequiresParameter = true)]
    SubtractTime,

    [CommandMeta(Description = "Set Time", RequiresParameter = true, IsControlType = true)]
    SetTime,

    [CommandMeta(Description = "Lock", IsControlType = true)]
    Lock,

    [CommandMeta(Description = "Unlock", IsControlType = true)]
    Unlock,

    [CommandMeta(Description = "Pause Timer", IsControlType = true)]
    Pause,

    [CommandMeta(Description = "Resume Timer", IsControlType = true)]
    Resume,

    [CommandMeta(Description = "Set Multiplier", RequiresParameter = true, IsControlType = true)]
    SetMultiplier,

    [CommandMeta(Description = "Stop Multiplier", IsControlType = true)]
    StopMultiplier,
    [CommandMeta(Description = "None")] None,
    [CommandMeta(Description = "Unknown")] Unknown,

    [CommandMeta(Description = "Refresh Overlays", IsControlType = true)]
    RefreshOverlays,

    [CommandMeta(Description = "Add Money", RequiresParameter = true)]
    AddMoney,

    [CommandMeta(Description = "Remove Money", RequiresParameter = true)]
    SubtractMoney,

    [CommandMeta(Description = "Set Wheel Spins", RequiresParameter = true)]
    SetSpins,

    [CommandMeta(Description = "Add Wheel Spins", RequiresParameter = true)]
    AddSpins,

    [CommandMeta(Description = "Subtract Wheel Spins", RequiresParameter = true)]
    SubtractSpins,

    [CommandMeta(Description = "Spin the Wheel", IsControlType = true)]
    SpinWheel,

    // param is full action
    [CommandMeta(Description = "Run Custom Action", RequiresParameter = true, IsControlType = true)]
    RunAction
}

[Flags]
public enum ChatRole {
    None = 0,
    Viewer = 1,
    Vip = 2,
    Moderator = 4,
    Broadcaster = 8
}

[ExcludeFromCodeCoverage]
public static class SubathonCommandTypeHelper {
    private static CommandMetaAttribute? Meta(this SubathonCommandType value) {
        var meta = EnumMetaCache.Get<CommandMetaAttribute>(value);
        return meta;
    }

    public static bool IsParametersRequired(this SubathonCommandType command) {
        return command.Meta()?.RequiresParameter ?? false;
    }

    public static bool IsControlTypeCommand(this SubathonCommandType command) {
        return command.Meta()?.IsControlType ?? false;
    }
}