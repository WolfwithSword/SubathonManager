using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SubathonManager.Core;
using SubathonManager.Core.Enums;
using SubathonManager.Core.Events;
using SubathonManager.Core.Interfaces;
using SubathonManager.Core.Models;
using SubathonManager.Services;

// ReSharper disable NullableWarningSuppressionIsUsed

namespace SubathonManager.Integration;

public static class ExternalEventService {
    public static void NotifySourceSeen(Dictionary<string, JsonElement> data) {
        if (data.TryGetValue("source", out JsonElement elemSrc) && elemSrc.ValueKind == JsonValueKind.String
                                                                && Enum.TryParse(elemSrc.GetString(), true,
                                                                    out SubathonEventSource source)
                                                                && source.IsExternalSource())
            IntegrationEvents.RaiseExternalSourceSeen(source);
    }

    public static bool ProcessExternalCommand(Dictionary<string, JsonElement> data) {
        data.TryGetValue("command", out JsonElement elemCmd);
        if (elemCmd.ValueKind == JsonValueKind.String) {
            string name = elemCmd.GetString()!.Trim();
            bool builtIn = Enum.TryParse(name, true, out SubathonCommandType cmd);
            var source = SubathonEventSource.External;
            if (data.TryGetValue("source", out JsonElement elemSrc) && elemSrc.ValueKind == JsonValueKind.String
                                                                    && Enum.TryParse(elemSrc.GetString(), true,
                                                                        out SubathonEventSource parsedSrc)
                                                                    && parsedSrc.IsExternalSource())
                source = parsedSrc;

            data.TryGetValue("user", out JsonElement elemUser);
            string? sentUser = elemUser.ValueKind == JsonValueKind.String ? elemUser.GetString() : null;
            string user = string.IsNullOrWhiteSpace(sentUser) ? "EXTERNAL" : sentUser;

            data.TryGetValue("message", out JsonElement elemMsg);
            string msg = elemMsg.ValueKind == JsonValueKind.String ? elemMsg.GetString()! : "";

            if (!builtIn) {
                var role = ChatRole.Broadcaster;
                if (data.TryGetValue("role", out JsonElement elemRole)
                    && (elemRole.ValueKind != JsonValueKind.String || !Enum.TryParse(elemRole.GetString(), true, out role)))
                    role = ChatRole.Viewer;

                string? extra = data.TryGetValue("data", out JsonElement elemData) ? elemData.GetRawText() : null;
                return AppServices.Provider?.GetService<ActionService>()
                    ?.RunCustomCommand(source, $"!{name.TrimStart('!')} {msg}", user, role, extra) ?? false;
            }

            return CommandService.ChatCommandRequest(source, msg, user, true,
                false, false, DateTime.Now, null, cmd);
        }

        return false;
    }

    public static bool ProcessExternalSub(Dictionary<string, JsonElement> data) {
        data.TryGetValue("type", out JsonElement elemType);
        string typeStr = elemType.GetString()!;
        Enum.TryParse<SubathonEventType>(typeStr, true, out SubathonEventType type);
        if (!((SubathonEventType?)type).IsSubscription()) return false;

        data.TryGetValue("user", out JsonElement elemUser);
        string user = string.IsNullOrWhiteSpace(elemUser.GetString()) ? "EXTERNAL" : elemUser.GetString()!;

        if (type.GetSource() == SubathonEventSource.KoFi && !string.Equals(user, "SYSTEM"))
            if (Utils.GetConnection(SubathonEventSource.KoFiTunnel,
                    nameof(SubathonEventSource.KoFiTunnel)).Status)
                return false;

        data.TryGetValue("value", out JsonElement elemValue);

        string value = elemValue.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(elemValue.GetString())
            ? elemValue.GetString()!
            : "DEFAULT";
        if (string.IsNullOrWhiteSpace(value)) value = "DEFAULT";

        data.TryGetValue("amount", out JsonElement elemAmount);

        var subathonEvent = new SubathonEvent {
            Currency = type == SubathonEventType.KoFiSub ? "member" : "sub",
            User = user,
            Value = $"{value}",
            EventTypeMeta = $"{value}"
        };
        if (type != SubathonEventType.KoFiSub) {
            data.TryGetValue("seconds", out JsonElement elemSeconds);
            data.TryGetValue("points", out JsonElement elemPoints);
            if (elemSeconds.ValueKind == JsonValueKind.Number) subathonEvent.SecondsValue = elemSeconds.GetDouble();
            if (elemPoints.ValueKind == JsonValueKind.Number) subathonEvent.PointsValue = elemPoints.GetInt16();
        }

        if (elemAmount.ValueKind == JsonValueKind.String) {
            subathonEvent.Amount = 1;
            if (int.TryParse(elemAmount.GetString(), out int amtInt) && amtInt > 0)
                subathonEvent.Amount = amtInt;
        }
        else {
            subathonEvent.Amount = elemAmount.ValueKind == JsonValueKind.Number ? elemAmount.GetInt16() : 1;
        }

        subathonEvent.Source =
            user == "SYSTEM" ? SubathonEventSource.Simulated : ((SubathonEventType?)type).GetSource();
        subathonEvent.EventType = type;

        data.TryGetValue("id", out JsonElement elemId);
        if (elemId.ValueKind == JsonValueKind.String && Guid.TryParse(elemId.GetString()!, out Guid id))
            subathonEvent.Id = id;

        SubathonEvents.RaiseSubathonEventCreated(subathonEvent);
        return true;
    }


    public static bool ProcessExternalOrder(Dictionary<string, JsonElement> data) {
        data.TryGetValue("type", out JsonElement elemType);
        if (elemType.ValueKind != JsonValueKind.String) return false;

        string typeStr = elemType.GetString()!;
        Enum.TryParse<SubathonEventType>(typeStr, true, out SubathonEventType type);

        string? goAffProMeta = null;
        if (type != SubathonEventType.GoAffProOrder &&
            GoAffProOrderHelper.TryGetStoreByOrderKey(typeStr, out GoAffProStore? keyStore)) {
            type = SubathonEventType.GoAffProOrder;
            goAffProMeta = keyStore.SiteId.ToString();
        }
        else if (type.GetLegacyGoAffProSiteId() > 0) {
            goAffProMeta = type.GetLegacyGoAffProSiteId().ToString();
            type = SubathonEventType.GoAffProOrder;
        }

        data.TryGetValue("user", out JsonElement elemUser);
        string user = string.IsNullOrWhiteSpace(elemUser.GetString()) ? "EXTERNAL" : elemUser.GetString()!;

        if (!((SubathonEventType?)type).IsOrder()) return false;
        if (type.GetSource() == SubathonEventSource.KoFi && !string.Equals(user, "SYSTEM"))
            if (Utils.GetConnection(SubathonEventSource.KoFiTunnel,
                    nameof(SubathonEventSource.KoFiTunnel)).Status)
                return false;

        data.TryGetValue("currency", out JsonElement elemCurrency);
        if (elemCurrency.ValueKind != JsonValueKind.String) return false;

        string currency = elemCurrency.GetString()!.ToUpper();

        data.TryGetValue("amount", out JsonElement elemValue);
        if (elemValue.ValueKind != JsonValueKind.String) return false;

        var amt = 1;
        if (data.TryGetValue("quantity", out JsonElement elemQuant)) {
            if (elemQuant.ValueKind == JsonValueKind.String) {
                if (!int.TryParse(elemQuant.GetString()!, out amt)) return false;
            }
            else if (elemQuant.ValueKind == JsonValueKind.Number) {
                amt = elemQuant.GetInt32();
            }
            else {
                return false;
            }
        }

        if (!Utils.TryParseAmount(elemValue.GetString(), out double value)) return false;

        string orderVal = value.ToString(CultureInfo.InvariantCulture);

        string moneyCurrency = currency;
        if (type != SubathonEventType.KoFiCommissionOrder) {
            var section = $"{type.GetSource()}";
            var modeKey = $"{type}";
            if (type == SubathonEventType.GoAffProOrder) {
                section = nameof(SubathonEventSource.GoAffPro);
                modeKey = GoAffProOrderHelper.TryGetStore(goAffProMeta, out GoAffProStore? store)
                    ? store.InternalName
                    : $"{type}";
            }

            var config = AppServices.Provider.GetRequiredService<IConfig>();
            OrderTypeModes mode = config.GetOrderTypeMode(section, modeKey, OrderTypeModes.Dollar);

            currency = mode switch {
                OrderTypeModes.Item => "items",
                OrderTypeModes.Order => "order",
                _ => currency
            };

            switch (mode) {
                case OrderTypeModes.Item:
                    orderVal = amt.ToString();
                    break;
                case OrderTypeModes.Order:
                    orderVal = "New";
                    break;
            }
        }

        var subathonEvent = new SubathonEvent {
            Currency = currency,
            User = user,
            Value = orderVal,
            Source = user == "SYSTEM" ? SubathonEventSource.Simulated : ((SubathonEventType?)type).GetSource(),
            EventType = type,
            EventTypeMeta = goAffProMeta,
            Amount = amt,
            SecondaryValue = $"{value.ToString(CultureInfo.InvariantCulture)}|{moneyCurrency}"
        };

        data.TryGetValue("id", out JsonElement elemId);
        if (elemId.ValueKind == JsonValueKind.String && Guid.TryParse(elemId.GetString()!, out Guid id))
            subathonEvent.Id = id;

        SubathonEvents.RaiseSubathonEventCreated(subathonEvent);

        return true;
    }

    public static bool ProcessExternalDonation(Dictionary<string, JsonElement> data) {
        data.TryGetValue("type", out JsonElement elemType);
        if (elemType.ValueKind != JsonValueKind.String) return false;

        string typeStr = elemType.GetString()!;
        Enum.TryParse<SubathonEventType>(typeStr, true, out SubathonEventType type);
        if (!((SubathonEventType?)type).IsCurrencyDonation()) return false;
        data.TryGetValue("user", out JsonElement elemUser);
        string user = string.IsNullOrWhiteSpace(elemUser.GetString()) ? "EXTERNAL" : elemUser.GetString()!;


        if (type.GetSource() == SubathonEventSource.KoFi && !string.Equals(user, "SYSTEM"))
            if (Utils.GetConnection(SubathonEventSource.KoFiTunnel,
                    nameof(SubathonEventSource.KoFiTunnel)).Status)
                return false;

        data.TryGetValue("currency", out JsonElement elemCurrency);
        if (elemCurrency.ValueKind != JsonValueKind.String) return false;

        string currency = elemCurrency.GetString()!.ToUpper();

        data.TryGetValue("amount", out JsonElement elemValue);
        if (elemValue.ValueKind != JsonValueKind.String) return false;

        if (!Utils.TryParseAmount(elemValue.GetString(), out double value)) return false;

        var subathonEvent = new SubathonEvent {
            Currency = currency,
            User = user,
            Value = value.ToString(CultureInfo.InvariantCulture),
            Source = user == "SYSTEM" ? SubathonEventSource.Simulated : ((SubathonEventType?)type).GetSource(),
            EventType = type
        };

        data.TryGetValue("id", out JsonElement elemId);
        if (elemId.ValueKind == JsonValueKind.String && Guid.TryParse(elemId.GetString()!, out Guid id))
            subathonEvent.Id = id;

        SubathonEvents.RaiseSubathonEventCreated(subathonEvent);

        return true;
    }
}