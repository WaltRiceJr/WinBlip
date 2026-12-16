using System.Globalization;
using System.Text;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Model;

public enum PendingState { None, Sending, Failed }

/// <summary>Something the user sent that the Mac has not shown back yet.</summary>
public sealed class PendingSend
{
    public required string LocalId { get; init; }
    public required string Text { get; init; }
    public string? FileName { get; init; }
    public string? FilePath { get; init; }
    public DateTime SentUtc { get; init; } = DateTime.UtcNow;
    public PendingState State { get; set; } = PendingState.Sending;
    public string? Error { get; set; }
    public string Service { get; init; } = "iMessage";
    /// <summary>GUID of the message this is an inline reply to, if any.</summary>
    public string? ReplyGuid { get; init; }
    /// <summary>Newest message id in the thread when this was sent; its echo has a larger one.</summary>
    public long BaselineId { get; init; }
    /// <summary>When the Mac accepted the send. The bubble stays until the Mac lists the real message.</summary>
    public DateTime? CompletedUtc { get; set; }
}

public sealed record TapbackSummary(string Emoji, int Count, bool Mine, string Who);

/// <summary>One row of the transcript: a centered stamp, or a bubble.</summary>
public sealed class ThreadItem
{
    public required string Key { get; init; }

    // ---- a divider
    public bool IsDivider { get; init; }
    public string DividerText { get; init; } = "";

    // ---- a bubble
    public WireMessage? Message { get; init; }
    public PendingSend? Pending { get; init; }
    public bool FromMe { get; init; }
    public string Text { get; init; } = "";
    /// <summary>1 to 3 when the message is nothing but that many emoji (drawn large, no bubble).</summary>
    public int BigEmoji { get; init; }
    public bool FirstInRun { get; init; }
    public bool LastInRun { get; init; }
    /// <summary>Sender name above the first bubble of someone else's run, in a group.</summary>
    public string SenderLabel { get; init; } = "";
    public string SenderHandle { get; init; } = "";
    /// <summary>"Delivered", "Read 4:42 PM", "Not Delivered", "Sending…", "Edited".</summary>
    public string Caption { get; init; } = "";
    public bool CaptionIsError { get; init; }
    public bool Tombstone { get; init; }
    public bool Sms { get; init; }
    public IReadOnlyList<TapbackSummary> Tapbacks { get; init; } = [];
    public IReadOnlyList<WireAttachment> Attachments { get; init; } = [];
    public IReadOnlyList<WireStickerOverlay> Stickers { get; init; } = [];
    public WireLink? Link { get; init; }
    public string ReplyQuote { get; init; } = "";
    public DateTime? Time { get; init; }

    /// <summary>Everything that is drawn. Equal signatures mean the row need not be touched.</summary>
    public string Signature { get; init; } = "";
}

public static class ThreadLayout
{
    private static readonly TimeSpan RunGap = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan StampGap = TimeSpan.FromMinutes(60);

    public static List<ThreadItem> Build(IReadOnlyList<WireMessage> messages, Conversation conversation,
        IReadOnlyList<PendingSend> pending, DateTime now)
    {
        var rows = messages.Where(m => m.Tapback != true).OrderBy(m => m.Scheduled == true ? 1 : 0)
            .ThenBy(m => m.Ts, StringComparer.Ordinal).ThenBy(m => m.Id).ToList();
        var items = new List<ThreadItem>(rows.Count + pending.Count + 8);

        // Receipts sit under the newest message of ours that reached them, like Messages.
        long receiptId = 0, lastOwnId = 0;
        foreach (var m in rows)
        {
            if (!m.FromMe || m.Scheduled == true || m.Retracted == true) continue;
            lastOwnId = m.Id;
            if (m.ReadAt is not null || m.Delivered == true) receiptId = m.Id;
        }

        DateTime? previous = null;
        for (var i = 0; i < rows.Count; i++)
        {
            var m = rows[i];
            var time = TextUtil.ParseTs(m.Ts);
            if (time is { } t && (previous is null || t - previous.Value > StampGap || t.Date != previous.Value.Date))
            {
                var label = m.Scheduled == true ? $"Send Later · {TextUtil.DividerTime(t, now)}" : TextUtil.DividerTime(t, now);
                items.Add(new ThreadItem { Key = $"d:{m.Id}", IsDivider = true, DividerText = label, Signature = label });
            }
            if (time is not null) previous = time;

            var first = i == 0 || !SameRun(rows[i - 1], m) || items[^1].IsDivider;
            var last = i == rows.Count - 1 || !SameRun(m, rows[i + 1]) || StartsNewStamp(m, rows[i + 1]);
            items.Add(Bubble(m, conversation, first, last, time, receiptId, lastOwnId));
        }

        foreach (var p in pending)
        {
            var caption = p.State == PendingState.Failed ? $"Not sent: {p.Error}. Click to retry." : "Sending…";
            var text = p.FileName is null ? p.Text : (p.Text.Length > 0 ? $"📎 {p.FileName}\n{p.Text}" : $"📎 {p.FileName}");
            items.Add(new ThreadItem
            {
                Key = $"p:{p.LocalId}",
                Pending = p,
                FromMe = true,
                Text = text,
                BigEmoji = p.FileName is null && TextUtil.EmojiOnlyCount(text) is var n and >= 1 and <= 3 ? n : 0,
                FirstInRun = true,
                LastInRun = true,
                Caption = caption,
                CaptionIsError = p.State == PendingState.Failed,
                Sms = p.Service != "iMessage",
                Time = p.SentUtc.ToLocalTime(),
                Signature = $"{text}|{caption}|{p.State}",
            });
        }
        return items;
    }

    private static bool SameRun(WireMessage a, WireMessage b)
    {
        if (a.FromMe != b.FromMe) return false;
        if (!a.FromMe && !string.Equals(a.Handle, b.Handle, StringComparison.OrdinalIgnoreCase)) return false;
        if (a.Retracted == true || b.Retracted == true) return false;
        var ta = TextUtil.ParseTs(a.Ts);
        var tb = TextUtil.ParseTs(b.Ts);
        return ta is null || tb is null || tb.Value - ta.Value <= RunGap;
    }

    private static bool StartsNewStamp(WireMessage a, WireMessage b)
    {
        var ta = TextUtil.ParseTs(a.Ts);
        var tb = TextUtil.ParseTs(b.Ts);
        return ta is { } x && tb is { } y && (y - x > StampGap || x.Date != y.Date);
    }

    private static ThreadItem Bubble(WireMessage m, Conversation c, bool first, bool last, DateTime? time, long receiptId, long lastOwnId)
    {
        var text = TextUtil.CleanBody(m.Text);
        var attachments = (m.Attachments ?? []).Where(a => !string.IsNullOrEmpty(a.Id) || a.IsSticker).ToList();
        var tombstone = m.Retracted == true;
        var sender = "";
        if (c.IsGroup && !m.FromMe)
        {
            sender = c.ParticipantNames.GetValueOrDefault(m.Handle ?? "")
                ?? (string.IsNullOrWhiteSpace(m.Name) ? TextUtil.PrettyHandle(m.Handle) : TextUtil.FirstName(m.Name));
        }

        if (tombstone)
        {
            var who = m.FromMe ? "You" : (sender.Length > 0 ? sender : TextUtil.FirstName(m.Name) is { Length: > 0 } n ? n : c.Title);
            text = $"{who} unsent a message";
            attachments = [];
        }

        // A URL sent on its own is drawn as its card; repeating the address above it is noise.
        var link = tombstone ? null : m.Link;
        if (link?.Url is { Length: > 0 } && TextUtil.SoleUrl(text) is not null) text = "";
        if (link is not null && string.IsNullOrEmpty(link.Url)) link = null;

        var (caption, isError) = CaptionFor(m, receiptId, lastOwnId);
        var tapbacks = Summarize(m.Tapbacks);
        var quote = "";
        if (m.ReplyTo is { } r)
        {
            quote = TextUtil.OneLine(r.Text);
            if (quote.Length == 0 && r.Attachment is { } ra) quote = ra.IsImage ? "Photo" : (ra.Name ?? "Attachment");
            if (quote.Length > 0) quote = (r.FromMe ? "You: " : "") + quote;
        }

        var stickers = tombstone ? [] : (m.Stickers ?? [])
            .Where(s => s.Attachment is { IsSticker: true })
            .DistinctBy(s => (s.Guid, s.Attachment!.Id)).Take(24).ToList();
        var big = !tombstone && attachments.Count == 0 && link is null ? TextUtil.EmojiOnlyCount(text) : 0;
        var sig = new StringBuilder()
            .Append(m.Id).Append('|').Append(text).Append('|').Append(first).Append(last).Append('|')
            .Append(sender).Append('|').Append(caption).Append('|').Append(quote).Append('|')
            .Append(string.Join(",", tapbacks.Select(t => $"{t.Emoji}{t.Count}{t.Mine}"))).Append('|')
            .Append(string.Join(",", attachments.Select(a => $"{a.Id}:{a.Mime}:{a.Sticker}"))).Append('|').Append(m.Audio)
            .Append(string.Join(",", stickers.Select(s => $"{s.Guid}:{s.Attachment!.Id}:{s.Part}:{s.Reaction}:{s.Placement}:{s.By}:{s.FromMe}:{s.Attachment.Sticker}")))
            .Append('|').Append(link?.Summary).Append('|')
            .Append(link?.Url).Append(link?.Title).Append(link?.ImageId).Append('|').Append(m.Service)
            .ToString();

        return new ThreadItem
        {
            Key = $"m:{m.Id}",
            Message = m,
            FromMe = m.FromMe,
            Text = text,
            BigEmoji = big is >= 1 and <= 3 ? big : 0,
            FirstInRun = first,
            LastInRun = last,
            SenderLabel = first ? sender : "",
            SenderHandle = m.Handle ?? "",
            Caption = caption,
            CaptionIsError = isError,
            Tombstone = tombstone,
            Sms = ConversationBuilder.NormalizeService(m.Service) == "SMS",
            Tapbacks = tapbacks,
            Attachments = attachments,
            Stickers = stickers,
            Link = link,
            ReplyQuote = quote,
            Time = time,
            Signature = sig,
        };
    }

    private static (string, bool) CaptionFor(WireMessage m, long receiptId, long lastOwnId)
    {
        var parts = new List<string>(2);
        if (m.FromMe && SendFailed(m)) return ("Not Delivered", true);
        if (m.Scheduled == true) parts.Add("Scheduled");
        if (m.Edited == true && m.Retracted != true) parts.Add("Edited");
        if (m.FromMe && m.Id == receiptId && m.Id == lastOwnId)
        {
            if (TextUtil.ParseTs(m.ReadAt) is { } read)
                parts.Add($"Read {(read.Date == DateTime.Now.Date ? read.ToString("t", CultureInfo.CurrentCulture) : read.ToString("g", CultureInfo.CurrentCulture))}");
            else if (m.Delivered == true) parts.Add("Delivered");
        }
        return (string.Join(" · ", parts), false);
    }

    /// <summary>
    /// A failed send of ours. chat.db also logs an error on relayed SMS/RCS that the
    /// iPhone went on to deliver, so a relayed row that was read is not a failure.
    /// </summary>
    public static bool SendFailed(WireMessage m)
    {
        if (!m.FromMe || m.Error is null or 0) return false;
        var relayed = !TextUtil.IsGroupId(m.Chat) && ConversationBuilder.NormalizeService(m.Service) != "iMessage";
        return !(relayed && m.ReadAt is not null);
    }

    private static List<TapbackSummary> Summarize(List<WireTapback>? tapbacks)
    {
        if (tapbacks is null || tapbacks.Count == 0) return [];
        return tapbacks.GroupBy(t => t.Emoji).Select(g => new TapbackSummary(
            g.Key, g.Count(), g.Any(t => t.FromMe),
            string.Join(", ", g.Select(t => t.FromMe ? "You" : (t.By ?? "Someone"))))).ToList();
    }

    /// <summary>
    /// Which service a DM's next send should go out on. Mirrors Blip's rules: a failed
    /// iMessage of ours to a phone number means they are not on iMessage; an iMessage of
    /// ours that provably arrived after their last text means they are; otherwise the way
    /// they last reached us; otherwise the way we last reached them; otherwise iMessage.
    /// </summary>
    public static string SendServiceFor(IReadOnlyList<WireMessage> messages, string chat)
    {
        var sorted = messages.Where(m => m.Tapback != true && m.Scheduled != true)
            .OrderBy(m => m.Ts, StringComparer.Ordinal).ThenBy(m => m.Id).ToList();
        if (sorted.Count == 0) return "iMessage";
        var service = Decide(sorted, chat);
        if (service == "iMessage" || TextUtil.IsPhone(chat)) return service;
        // An address that is not a phone number never gets SMS, and RCS only if it used RCS.
        var theyUseRcs = sorted.Any(m => !m.FromMe && ConversationBuilder.NormalizeService(m.Service) == "RCS");
        return service == "RCS" && theyUseRcs ? "RCS" : "iMessage";
    }

    private static string Decide(List<WireMessage> sorted, string chat)
    {
        static string Svc(WireMessage m) => ConversationBuilder.NormalizeService(m.Service);
        var lastInbound = sorted.LastOrDefault(m => !m.FromMe);
        var newest = sorted[^1];
        if (newest.FromMe && SendFailed(newest) && Svc(newest) == "iMessage" && TextUtil.IsPhone(chat))
        {
            var theirs = lastInbound is null ? "iMessage" : Svc(lastInbound);
            return theirs == "iMessage" ? "SMS" : theirs;
        }
        for (var i = sorted.Count - 1; i >= 0; i--)
        {
            var m = sorted[i];
            if (lastInbound is not null && string.CompareOrdinal(m.Ts, lastInbound.Ts) <= 0) break;
            if (!m.FromMe || SendFailed(m) || !(m.Delivered == true || m.ReadAt is not null)) continue;
            if (Svc(m) == "iMessage") return "iMessage";
        }
        if (lastInbound is not null) return Svc(lastInbound);
        var lastGood = sorted.LastOrDefault(m => m.FromMe && !SendFailed(m));
        return lastGood is null ? "iMessage" : Svc(lastGood);
    }
}
