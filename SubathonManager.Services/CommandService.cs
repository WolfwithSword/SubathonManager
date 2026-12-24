using System.Globalization;
using IniParser.Model;
using Microsoft.Extensions.DependencyInjection;
using SubathonManager.Core;
using SubathonManager.Core.Enums;
using SubathonManager.Core.Events;
using SubathonManager.Core.Interfaces;
using SubathonManager.Core.Models;

// ReSharper disable NullableWarningSuppressionIsUsed

namespace SubathonManager.Services;

public static class CommandService {
    static CommandService() {
        AppConfig ??= AppServices.Provider?.GetRequiredService<IConfig>()!;
    }

    internal static IConfig? AppConfig { get; private set; }

    public static bool ChatCommandRequest(SubathonEventSource source, string message, string user,
        bool isBroadcaster, bool isModerator, bool isVip, DateTime? timestamp,
        Guid? overrideGuid = null,
        SubathonCommandType cmdOverride = SubathonCommandType.None,
        string? userData = null) {
        timestamp ??= DateTime.Now;

        if (source.IsExternalSource())
            message = $"EXTERNAL {message}";
        SubathonCommandType command = ValidateCommand(message, cmdOverride);
        if (command == SubathonCommandType.Unknown) {
            ChatRole role = (isBroadcaster ? ChatRole.Broadcaster : ChatRole.None)
                            | (isModerator ? ChatRole.Moderator : ChatRole.None)
                            | (isVip ? ChatRole.Vip : ChatRole.None);
            return AppServices.Provider?.GetService<ActionService>()
                ?.RunCustomCommand(source, message, user, role, userData) ?? false;
        }

        var subathonEvent = new SubathonEvent {
            Source = source,
            EventTimestamp = timestamp.Value,
            Command = command,
            EventType = SubathonEventType.Command
        };

        if (overrideGuid != null)
            subathonEvent.Id = overrideGuid.Value;

        bool validParams = ValidateParameters(subathonEvent, message);
        if (!validParams) return false;

        bool validUser = source.IsExternalSource() ||
                         ValidateUser(subathonEvent, user, isBroadcaster, isModerator, isVip);
        if (!validUser) return false;

        subathonEvent.User = user.Trim();
        Dispatch(subathonEvent);
        return true;
    }

    internal static bool RunCommand(SubathonEventSource source, SubathonCommandType command, string args,
        string user, string? meta = null) {
        // run from internally, skip perm checks
        var subathonEvent = new SubathonEvent {
            Source = source,
            EventTimestamp = DateTime.Now,
            Command = command,
            EventType = SubathonEventType.Command,
            User = user.Trim(),
            EventTypeMeta = meta
        };

        if (!ValidateParameters(subathonEvent, $"{command} {args}".Trim())) return false;
        Dispatch(subathonEvent);
        return true;
    }

    private static void Dispatch(SubathonEvent subathonEvent) {
        if (subathonEvent.Command == SubathonCommandType.RefreshOverlays)
            OverlayEvents.RaiseOverlayRefreshAllRequested();
        else
            SubathonEvents.RaiseSubathonEventCreated(subathonEvent);
    }

    internal static void SetConfig(IConfig config) {
        AppConfig = config;
    }

    private static bool ValidateUser(SubathonEvent subathonEvent, string user, bool isBroadcaster,
        bool isModerator, bool isVip) {
        if (isBroadcaster) return true;

        var configKey = $"Commands.{subathonEvent.Command}.permissions";
        if (isModerator && AppConfig!.GetBool("Chat", $"{configKey}.Mods"))
            return true;
        if (isVip && AppConfig!.GetBool("Chat", $"{configKey}.VIPs"))
            return true;

        string[] whitelist = AppConfig!.Get("Chat", $"{configKey}.Whitelist")!.ToLower()
            .Split(',').Select(s => s.Trim()).ToArray();

        if (whitelist.Contains(user.ToLower().Trim())) return true;

        return false;
    }

    private static SubathonCommandType ValidateCommand(string message, SubathonCommandType cmdOverride) {
        if (cmdOverride != SubathonCommandType.None && cmdOverride != SubathonCommandType.Unknown) return cmdOverride;
        string[] parts = message.Split(' ');
        return FindBuiltIn(parts[0][1..].Trim());
    }

    internal static bool IsBuiltIn(string name) {
        return AppConfig != null && FindBuiltIn(name) != SubathonCommandType.Unknown;
    }

    private static SubathonCommandType FindBuiltIn(string cmdName) {
        foreach (KeyData? keyData in AppConfig!.GetSection("Chat")!) {
            if (!keyData.KeyName.StartsWith("Commands.") || keyData.KeyName.Contains(".permissions.")) continue;

            if (!keyData.Value.Equals(cmdName, StringComparison.InvariantCultureIgnoreCase)) continue;
            if (Enum.TryParse(keyData.KeyName.Split('.')[1] ?? "Unknown",
                    out SubathonCommandType command))
                return command;
        }

        return SubathonCommandType.Unknown;
    }

    private static bool ValidateParameters(SubathonEvent subathonEvent, string message) {
        string[] parts = message.Split(' ');

        if (subathonEvent.Command.IsParametersRequired() && parts.Length <= 1) return false;
        if (!subathonEvent.Command.IsParametersRequired()) {
            subathonEvent.Value = $"{subathonEvent.Command}";
            return true;
        }

        var isValid = false;
        switch (subathonEvent.Command) {
            case SubathonCommandType.RunAction: {
                string name = string.Join(' ', parts[1..]).Trim();
                if (name.Length == 0) break;

                ActionService? actions = AppServices.Provider?.GetService<ActionService>();
                if (actions != null && actions.FindCustomAction(name) == null) break;

                subathonEvent.Value = $"{subathonEvent.Command} {name}";
                isValid = true;
                break;
            }
            case SubathonCommandType.AddMoney:
            case SubathonCommandType.SubtractMoney:
                if (parts.Length >= 3 && Utils.TryParseAmount(parts[1], out double value)) {
                    if (value <= 0) break;
                    var currencyService = AppServices.Provider.GetRequiredService<CurrencyService>();
                    string currency = parts[2];
                    if (!currencyService.IsValidCurrency(currency)) break;
                    subathonEvent.Value = value.ToString("F2", CultureInfo.InvariantCulture);
                    subathonEvent.Currency = currency.ToUpper().Trim();
                    // event service sets it from command to donation adjustment
                    isValid = true;
                }

                break;
            case SubathonCommandType.AddPoints:
            case SubathonCommandType.SubtractPoints:
            case SubathonCommandType.SetPoints:
                if (parts.Length >= 2 && int.TryParse(parts[1], out int parsedInt1)) {
                    subathonEvent.Value = $"{subathonEvent.Command} {parsedInt1}";
                    subathonEvent.PointsValue = parsedInt1;
                    subathonEvent.SecondsValue = 0;
                    isValid = (parsedInt1 > 0 && subathonEvent.Command != SubathonCommandType.SetPoints) ||
                              subathonEvent.Command == SubathonCommandType.SetPoints;
                }

                break;
            case SubathonCommandType.SetSpins:
            case SubathonCommandType.AddSpins:
            case SubathonCommandType.SubtractSpins:
                if (parts.Length >= 2 && int.TryParse(parts[1], out int parsedInt2)) {
                    subathonEvent.Value = $"{subathonEvent.Command} {parsedInt2}";
                    subathonEvent.Amount = parsedInt2;
                    subathonEvent.SecondsValue = 0;
                    isValid = (parsedInt2 > 0 && subathonEvent.Command != SubathonCommandType.SetSpins) ||
                              subathonEvent.Command == SubathonCommandType.SetSpins;
                }

                break;
            case SubathonCommandType.AddTime:
            case SubathonCommandType.SubtractTime:
            case SubathonCommandType.SetTime:
                string timeSetting = string.Join(' ', parts[1..]);
                TimeSpan time = Utils.ParseDurationString(timeSetting);
                if (time.Equals(TimeSpan.Zero)) return false;

                subathonEvent.Value = $"{subathonEvent.Command} {timeSetting}";
                subathonEvent.PointsValue = 0;
                subathonEvent.SecondsValue = time.TotalSeconds;
                isValid = true;
                break;
            case SubathonCommandType.SetMultiplier:
                var multiplier = double.MinValue;
                var applyTime = false;
                var applyPoints = false;
                var durationString = "";

                foreach (string part in parts) {
                    if (part.ToLower().Contains('x') && multiplier <= double.MinValue + 5) {
                        if (!Utils.TryParseAmount(part.ToLower().Split('x')[0], out multiplier)) {
                            multiplier = double.MinValue;
                            continue;
                        }

                        if (part.ToLower().Contains('p'))
                            applyPoints = true;
                        if (part.ToLower().Contains('t'))
                            applyTime = true;
                    }

                    if (!part.StartsWith('!') && !part.ToLower().Contains('x') && part.Any(c => char.IsDigit(c)))
                        durationString += part;
                }

                if ((!applyPoints && !applyTime) || multiplier.Equals(1) || !(multiplier > 0)) {
                    subathonEvent.Value = $"{SubathonCommandType.SetMultiplier} Failed";
                    subathonEvent.Command = SubathonCommandType.StopMultiplier;
                    isValid = true;
                }

                else {
                    if (multiplier <= double.MinValue + 5) return false;
                    TimeSpan duration = Utils.ParseDurationString(durationString);
                    durationString = duration == TimeSpan.Zero ? "x" : ((int)duration.TotalSeconds).ToString();
                    var dataStr =
                        $"{multiplier.ToString(CultureInfo.InvariantCulture)}|{durationString}s|{applyPoints}|{applyTime}";

                    subathonEvent.Value = dataStr;
                    isValid = true;
                }

                break;
        }

        return isValid;
    }
}