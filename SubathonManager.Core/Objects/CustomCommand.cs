using SubathonManager.Core.Enums;

namespace SubathonManager.Core.Objects;

public sealed class CustomCommand {
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public List<SubathonEventSource> Sources { get; set; } = [];
    public ChatRole Roles { get; set; }

    // comma separated, "twitch:name" only matches if matching platform
    public string Whitelist { get; set; } = "";

    public CustomCommand Clone() {
        var copy = (CustomCommand)MemberwiseClone();
        copy.Sources = [..Sources];
        return copy;
    }

    public bool Allows(SubathonEventSource source, string user, ChatRole role) {
        // assume viewer is on everyone
        SubathonEventSource chat = source.GetChatSource();
        if (!Sources.Contains(chat)) return false;
        if (role.HasFlag(ChatRole.Broadcaster) || (Roles & (role | ChatRole.Viewer)) != ChatRole.None) return true;

        user = user.Trim().TrimStart('@');

        foreach (string entry in Whitelist.Split(',',
                     StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) {
            string name = entry;
            int split = entry.IndexOf(':');

            if (split > 0 && Enum.TryParse(entry[..split], true, out SubathonEventSource platform)
                          && platform.GetChatRoles() != ChatRole.None) {
                if (platform != chat) continue;
                name = entry[(split + 1)..].Trim();
            }

            if (name.TrimStart('@').Equals(user, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }
}
