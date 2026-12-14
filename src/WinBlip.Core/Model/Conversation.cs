using WinBlip.Core.Bridge;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Model;

/// <summary>One row of the sidebar: a DM or a group, the way Messages would list it.</summary>
public sealed partial class Conversation
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^(\+?[0-9]{3,15}|[^@\s]+@[^@\s]+)$")]
    private static partial System.Text.RegularExpressions.Regex DirectHandle();

    public required string Id { get; init; }
    public IReadOnlyList<string> Aliases { get; init; } = [];
    public bool IsGroup { get; init; }
    public string Title { get; init; } = "";
    /// <summary>AppleScript chat GUID; a send to a group needs it. Empty for DMs.</summary>
    public string Guid { get; init; } = "";
    public string Service { get; init; } = "iMessage";
    public string Preview { get; init; } = "";
    public string LastTs { get; init; } = "";
    public bool LastFromMe { get; init; }
    public int Unread { get; init; }
    public bool Pinned { get; init; }
    public int PinOrder { get; init; }
    public bool Muted { get; init; }
    /// <summary>Put out of sight on this machine until its next message. Still found by a search.</summary>
    public bool Hidden { get; init; }
    public IReadOnlyList<string> Participants { get; init; } = [];
    /// <summary>handle to short display name, for sender labels in a group.</summary>
    public IReadOnlyDictionary<string, string> ParticipantNames { get; init; } = new Dictionary<string, string>();
    /// <summary>True for a conversation the user just started that the Mac has not listed yet.</summary>
    public bool IsDraft { get; init; }

    /// <summary>
    /// A one-to-one conversation with a plain phone number or address. Pin, Hide Alerts and
    /// Mark as Unread drive Messages on the Mac, which can only aim them at one of these.
    /// </summary>
    public bool IsDirect => !IsGroup && !IsDraft && DirectHandle().IsMatch(Id);

    public bool Matches(string? chat) =>
        chat is not null && (string.Equals(chat, Id, StringComparison.OrdinalIgnoreCase)
            || Aliases.Contains(chat, StringComparer.OrdinalIgnoreCase));

    /// <summary>Everything the sidebar draws; two snapshots with the same signature look the same.</summary>
    public string Signature => $"{Id}|{Title}|{Preview}|{LastTs}|{Unread}|{Pinned}|{PinOrder}|{Muted}|{Service}|{Hidden}";

    public static Conversation Draft(string handle, string? name) => new()
    {
        Id = handle,
        Title = string.IsNullOrWhiteSpace(name) ? TextUtil.PrettyHandle(handle) : name,
        IsDraft = true,
        LastTs = TextUtil.FormatTs(DateTime.UtcNow),
    };
}

/// <summary>What the user just asked for, shown at once while the Mac catches up.</summary>
public sealed record ChatOverride(bool? Pinned = null, bool? Muted = null);

public static class ConversationBuilder
{
    /// <summary>
    /// Fold the Mac's three views of the inbox (chats: every conversation with a preview;
    /// groups: names, members and send GUIDs; read-state: exact unread counts) into the sidebar.
    /// </summary>
    /// <param name="readMarks">chat id to the newest inbound stamp this machine has shown the user.
    /// Opening a conversation here clears its dot without telling the Mac, exactly like Blip.</param>
    /// <param name="knownNames">chat id to a contact name learned earlier; filled in as names are seen.</param>
    /// <param name="localUnread">chat ids the user marked unread on this machine.</param>
    /// <param name="overrides">pin and alert changes that are still on their way to the Mac.</param>
    /// <param name="hidden">chat id to the newest stamp it had when the user hid it here; a later message shows it again.</param>
    public static List<Conversation> Build(
        IReadOnlyList<WireChat> chats,
        IReadOnlyList<WireGroup>? groups,
        WireReadState? readState,
        IReadOnlyDictionary<string, string> readMarks,
        IDictionary<string, string> knownNames,
        IReadOnlySet<string>? localUnread = null,
        IReadOnlyDictionary<string, ChatOverride>? overrides = null,
        IReadOnlyDictionary<string, string>? hidden = null)
    {
        var groupById = new Dictionary<string, WireGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in groups ?? []) groupById[g.Chat] = g;

        var unreadById = new Dictionary<string, WireReadChat>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in readState?.Chats ?? [])
        {
            unreadById[r.Chat] = r;
            foreach (var a in r.Aliases ?? []) unreadById.TryAdd(a, r);
        }

        var list = new List<Conversation>(chats.Count);
        foreach (var c in chats)
        {
            if (string.IsNullOrEmpty(c.Id)) continue;
            var aliases = c.Aliases ?? [];
            var group = groupById.GetValueOrDefault(c.Id) ?? aliases.Select(groupById.GetValueOrDefault).FirstOrDefault(g => g is not null);
            var isGroup = group is not null || TextUtil.IsGroupId(c.Id);

            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (group is not null)
            {
                foreach (var h in group.Participants ?? [])
                {
                    var shortName = group.ParticipantShortNames?.GetValueOrDefault(h);
                    var full = group.ParticipantNames?.GetValueOrDefault(h);
                    names[h] = Display(shortName, full, h);
                }
            }

            string title;
            if (isGroup)
            {
                title = FirstNonEmpty(c.Name, group?.Name, c.PinName, TextUtil.JoinNames([.. names.Values]), "Group");
            }
            else
            {
                // In a DM every row's name is the other person: the bridge resolves an
                // outbound row (no handle) against the conversation itself.
                if (!string.IsNullOrWhiteSpace(c.LastName)) knownNames[c.Id] = c.LastName!;
                title = FirstNonEmpty(knownNames.TryGetValue(c.Id, out var known) ? known : null, c.PinName, TextUtil.PrettyHandle(c.Id));
            }

            var unread = 0;
            if (unreadById.TryGetValue(c.Id, out var rs) && rs.Unread > 0)
            {
                var mark = readMarks.GetValueOrDefault(c.Id);
                if (mark is null || string.CompareOrdinal(rs.Latest ?? "", mark) > 0) unread = rs.Unread;
            }
            if (unread == 0 && localUnread?.Contains(c.Id) == true) unread = 1;
            var wish = overrides?.GetValueOrDefault(c.Id);
            var pinned = wish?.Pinned ?? c.Pinned;
            var last = c.Last is null or "?" ? "" : c.Last;

            list.Add(new Conversation
            {
                Id = c.Id,
                Aliases = aliases,
                IsGroup = isGroup,
                Title = title,
                Guid = group?.Guid ?? "",
                Service = NormalizeService(c.Service),
                Preview = PreviewOf(c, isGroup),
                LastTs = last,
                LastFromMe = c.LastFromMe,
                Unread = unread,
                Pinned = pinned,
                PinOrder = pinned ? c.PinOrder ?? int.MaxValue : int.MaxValue,     // a new pin goes last
                Muted = wish?.Muted ?? c.Muted,
                Hidden = hidden is not null && hidden.TryGetValue(c.Id, out var hiddenAt) && string.CompareOrdinal(last, hiddenAt) <= 0,
                Participants = group?.Participants ?? [],
                ParticipantNames = names,
            });
        }

        // Pins first, in Messages' own order; then newest activity.
        list.Sort((a, b) =>
        {
            if (a.Pinned != b.Pinned) return a.Pinned ? -1 : 1;
            if (a.Pinned && a.PinOrder != b.PinOrder) return a.PinOrder.CompareTo(b.PinOrder);
            return string.CompareOrdinal(b.LastTs, a.LastTs);
        });
        return list;
    }

    private static string Display(string? shortName, string? full, string handle)
    {
        if (!string.IsNullOrWhiteSpace(shortName) && shortName != handle) return shortName!;
        if (!string.IsNullOrWhiteSpace(full) && full != handle) return TextUtil.FirstName(full);
        return TextUtil.PrettyHandle(handle);
    }

    private static string PreviewOf(WireChat c, bool isGroup)
    {
        var text = TextUtil.OneLine(c.LastText);
        if (text.Length == 0 && c.LastAttachment is { } a)
        {
            var mime = a.Mime ?? "";
            text = a.Sticker == true ? "Sticker"
                : mime.StartsWith("image/") ? "Photo"
                : mime.StartsWith("video/") ? "Video"
                : mime.StartsWith("audio/") ? "Audio message"
                : string.IsNullOrEmpty(a.Name) ? "Attachment" : a.Name!;
        }
        if (text.Length > 160) text = text[..160];
        if (isGroup && !c.LastFromMe && text.Length > 0)
        {
            var who = TextUtil.FirstName(c.LastName);
            if (who.Length > 0) text = $"{who}: {text}";
        }
        return text;
    }

    public static string NormalizeService(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "sms" => "SMS",
        "rcs" => "RCS",
        _ => "iMessage",
    };

    private static string FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";

    public static SendTarget TargetFor(Conversation c, string service) =>
        c.IsGroup ? new SendTarget(null, c.Guid) : new SendTarget(c.Id, null, service);
}
