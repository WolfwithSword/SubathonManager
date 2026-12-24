using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using SubathonManager.Core.Enums;
using SubathonManager.Core.Models;
using SubathonManager.Core.Objects;
using SubathonManager.Data;

namespace SubathonManager.Services;

public partial class ActionService {
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);
    private static readonly string RepeatPadding = char.ConvertFromUtf32(0xE0000);

    private volatile IReadOnlyList<CustomCommand> _commands = [];

    public IReadOnlyList<CustomCommand> CustomCommands => _commands;

    private async Task LoadCustomCommandsAsync() {
        var json = await StateValueHelper.GetAsync<string>(factory, StateKeys.CustomCommands);
        if (json.Length == 0) return;

        try {
            _commands = JsonSerializer.Deserialize<List<CustomCommand>>(json, ActionGraph.JsonOptions) ?? [];
        }
        catch (JsonException ex) {
            logger?.LogError(ex, "[Commands] Could not read the saved custom commands");
        }
    }

    public async Task<string?> SaveCustomCommandsAsync(IEnumerable<CustomCommand> commands) {
        List<CustomCommand> next = commands.Select(c => c.Clone()).ToList();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (CustomCommand command in next) {
            command.Name = command.Name.Trim().TrimStart('!');
            if (command.Name.Length == 0) return "Every command needs a name";
            if (command.Name.Any(char.IsWhiteSpace)) return $"!{command.Name} can't have spaces";

            if (!taken.Add(command.Name)) return $"There is more than one !{command.Name}";
            if (CommandService.IsBuiltIn(command.Name)) return $"!{command.Name} is already a built-in command";
        }

        await StateValueHelper.SetAsync(factory, StateKeys.CustomCommands,
            JsonSerializer.Serialize(next, ActionGraph.JsonOptions));
        _commands = next;
        await RenameCommandTriggersAsync();
        return null;
    }

    private async Task RenameCommandTriggersAsync() {
        foreach (CustomAction action in CustomActions) {
            CustomAction copy = action.Clone();
            var renamed = false;

            foreach (ActionStep step in copy.Graph.Nodes.Select(n => n.Step)) {
                if (_commands.FirstOrDefault(c => IsTriggerFor(step, c)) is not { } command) continue;
                if (step.TargetName == command.Name) continue;

                step.TargetName = command.Name;
                renamed = true;
            }

            if (renamed) await SaveCustomActionAsync(copy);
        }
    }

    private static bool IsTriggerFor(ActionStep step, CustomCommand command) {
        return step is { Type: ActionStepType.Trigger, Trigger: SubathonTrigger.CustomCommand }
               && step.Target == $"{command.Id}";
    }

    public CustomCommand? ResolveCommand(ActionStep step) {
        if (step is not { Type: ActionStepType.Trigger, Trigger: SubathonTrigger.CustomCommand }) return null;
        return _commands.FirstOrDefault(c => IsTriggerFor(step, c))
               ?? _commands.FirstOrDefault(c => c.Name.Equals(step.TargetName, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<CustomAction> ActionsFor(CustomCommand command) {
        return TriggerSteps().Where(t => ResolveCommand(t.Node.Step)?.Id == command.Id)
            .Select(t => t.Action).DistinctBy(a => a.Id).ToList();
    }

    public async Task LinkCommandAsync(CustomCommand command, CustomAction action) {
        CustomAction copy = action.Clone();
        copy.Graph.AddTrigger(new ActionStep {
            Type = ActionStepType.Trigger, Trigger = SubathonTrigger.CustomCommand,
            Target = $"{command.Id}", TargetName = command.Name
        });
        await SaveCustomActionAsync(copy);
    }

    public bool RunCustomCommand(SubathonEventSource source, string message, string user, ChatRole role,
        string? data = null) {
        message = message.Replace(RepeatPadding, "").Trim();
        string[] words = message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || !words[0].StartsWith('!')) return false;

        string name = words[0][1..];
        CustomCommand? command = _commands.FirstOrDefault(c =>
            c.Enabled && c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (command == null || !command.Allows(source, user, role)) return false;

        role |= ChatRole.Viewer;
        var values = new Dictionary<string, string> {
            ["command"] = command.Name,
            ["message"] = message,
            ["args"] = message[words[0].Length..].Trim(),
            ["words"] = JsonSerializer.Serialize(words[1..]),
            ["user"] = user.Trim(),
            ["role"] = $"{Enum.GetValues<ChatRole>().Last(r => role.HasFlag(r))}".ToLowerInvariant(),
            ["source"] = $"{source}",
            ["data"] = data ?? "{}"
        };

        if (JsonSerializer.Serialize(values).Length > ActionRunProgress.MaxVariableLength) {
            logger?.LogWarning("[Commands] !{Name} from {Source} has too much data", command.Name, source);
            return false;
        }

        StartTriggered(SubathonTrigger.CustomCommand, step => ResolveCommand(step)?.Id == command.Id, values,
            new SubathonEvent { Source = source, User = user.Trim() });
        return true;
    }

    private bool RunRegex(ActionStep step, ActionStep original, ActionRunProgress progress) {
        if (string.IsNullOrEmpty(step.OutputVariable)) return false;

        var regex = new Regex(original.RegexPattern, RegexOptions.None, RegexTimeout);
        Match match;
        try {
            match = regex.Match(step.Scope ?? "");
        }
        catch (RegexMatchTimeoutException) {
            logger?.LogWarning("[Actions] \"{Step}\" took too long", original.Describe());
            return false;
        }

        string name = step.OutputVariable;
        List<string> groups = match.Groups.Cast<Group>().Skip(1).Select(g => g.Value).ToList();
        string value = groups.Count == 0 ? match.Value : string.Join(' ', groups.Where(g => g.Length > 0));

        progress.SetOutput(name, value, match.Success ? "true" : "false");
        for (var i = 1; i < match.Groups.Count; i++) progress.SetVariable($"{name}.{i}", match.Groups[i].Value);
        foreach (string group in regex.GetGroupNames().Where(g => !int.TryParse(g, out _)))
            progress.SetVariable($"{name}.{group}", match.Groups[group].Value);

        progress.SetVariable($"{name}{ActionRunProgress.MatchSuffix}", match.Value);
        return true;
    }
}