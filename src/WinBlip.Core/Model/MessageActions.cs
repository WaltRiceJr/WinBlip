namespace WinBlip.Core.Model;

/// <summary>What a bubble's menu may offer. The rules follow Blip's, which follow what the Mac tools were proven to do.</summary>
public static class MessageActions
{
    private const int QuoteLength = 200;

    /// <summary>The text a quote or a copy takes from a bubble: its words, else its link.</summary>
    public static string QuoteText(ThreadItem item)
    {
        if (item.Tombstone) return "";
        var text = TextUtil.OneLine(item.Text);
        return text.Length > 0 ? text : item.Link?.Url ?? "";
    }

    /// <summary>The draft with the bubble quoted above it. The user's own words are kept as they are.</summary>
    public static string QuotedDraft(ThreadItem item, string draft)
    {
        var text = QuoteText(item);
        if (text.Length == 0) return draft;
        var info = new System.Globalization.StringInfo(text);       // cut between characters, not inside an emoji
        var excerpt = info.LengthInTextElements > QuoteLength ? info.SubstringByTextElements(0, QuoteLength) + "…" : text;
        return $"> {excerpt}\n\n{draft}";
    }

    /// <summary>A message the Mac has, as opposed to a stamp, a tombstone or a bubble still on its way.</summary>
    public static bool IsSettled(ThreadItem item) =>
        !item.IsDivider && !item.Tombstone && item.Pending is null && !string.IsNullOrEmpty(item.Message?.Guid);

    /// <summary>Messages lets any settled message carry a tapback.</summary>
    public static bool CanReact(ThreadItem item) => IsSettled(item) && item.Message!.Scheduled != true;

    /// <summary>
    /// True when the Mac's imsg-reply would act on the bubble: plain text, or exactly one
    /// picture with no caption, in a one-to-one conversation.
    /// </summary>
    public static bool CanReply(ThreadItem item, bool group)
    {
        if (group || !IsSettled(item)) return false;
        var m = item.Message!;
        if (m.Audio == true || m.Scheduled == true || item.Link is not null) return false;
        var text = TextUtil.CleanBody(item.Text).Trim();
        if (item.Attachments.Count == 0) return text.Length > 0 && FirstUrl(text) is null;
        return item.Attachments.Count == 1 && text.Length == 0 && item.Attachments[0] is { IsSticker: false, IsImage: true };
    }

    public static bool CanUnsend(ThreadItem item, bool group, DateTime nowUtc)
    {
        if (!CanReply(item, group) || item.Message is not { FromMe: true, Service: "iMessage" } m
            || m.Error is > 0 || m.Attachments?.Count > 0 || m.Tapback == true
            || item.Text.Contains("://") || item.Text.Contains("www.", StringComparison.OrdinalIgnoreCase)
            || TextUtil.ParseTs(m.Ts) is not { } sent) return false;
        return (nowUtc - sent.ToUniversalTime()).TotalSeconds is > -60 and < 120;
    }

    /// <summary>The first link in a piece of text, for "Copy link".</summary>
    public static string? FirstUrl(string text) => TextUtil.Linkify(text).FirstOrDefault(s => s.Url is not null).Url;
}
