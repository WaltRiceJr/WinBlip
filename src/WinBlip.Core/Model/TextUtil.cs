using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WinBlip.Core.Model;

public static partial class TextUtil
{
    [GeneratedRegex(@"^chat\d+$|^[0-9a-f]{32}$", RegexOptions.IgnoreCase)]
    private static partial Regex GroupIdRx();

    [GeneratedRegex(@"^\+?[0-9]{3,15}$")]
    private static partial Regex PhoneRx();

    [GeneratedRegex(@"https?://[^\s<>""]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRx();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRx();

    /// <summary>Groups are <c>chat&lt;digits&gt;</c> or 32 hex characters; a DM's id is the other person's handle.</summary>
    public static bool IsGroupId(string? id) => !string.IsNullOrEmpty(id) && GroupIdRx().IsMatch(id);

    public static bool IsPhone(string? handle) => !string.IsNullOrEmpty(handle) && PhoneRx().IsMatch(handle);

    public static string ContactLabelSuffix(string? label)
    {
        var text = ContactLabel(label);
        return text.Length == 0 ? "" : $"  ({text})";
    }

    public static string ContactLabel(string? label)
    {
        var text = label?.Trim() ?? "";
        // Apple Contacts wraps standard labels but leaves custom labels alone.
        if (text.StartsWith("_$!<", StringComparison.Ordinal) && text.EndsWith(">!$_", StringComparison.Ordinal))
            text = text[4..^4].Trim();
        return text;
    }

    /// <summary>A handle the way a person would write it: +15551234567 becomes (555) 123-4567.</summary>
    public static string PrettyHandle(string? handle)
    {
        if (string.IsNullOrEmpty(handle)) return "Unknown";
        if (handle.Length == 12 && handle.StartsWith("+1") && handle.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0)
            return $"({handle[2..5]}) {handle[5..8]}-{handle[8..]}";
        return handle;
    }

    public static string FirstName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var trimmed = name.Trim();
        var space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }

    /// <summary>Up to two initials for an avatar, or empty when the name is a number or an address.</summary>
    public static string Initials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        foreach (var p in parts)
        {
            if (!char.IsLetter(p[0])) continue;
            sb.Append(char.ToUpperInvariant(p[0]));
            if (sb.Length == 2) break;
        }
        return sb.ToString();
    }

    /// <summary>"A", "A &amp; B", "A, B &amp; C": how Messages titles an unnamed group.</summary>
    public static string JoinNames(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        2 => $"{names[0]} & {names[1]}",
        _ => string.Join(", ", names.Take(names.Count - 1)) + " & " + names[^1],
    };

    /// <summary>Message text without the object-replacement characters Messages leaves where attachments sit.</summary>
    public static string CleanBody(string? text) =>
        string.IsNullOrEmpty(text) ? "" : text.Replace("￼", "").Replace("�", "").Trim();

    public static string OneLine(string? text) => WhitespaceRx().Replace(CleanBody(text), " ");

    public static DateTime? ParseTs(string? ts)
    {
        if (string.IsNullOrEmpty(ts) || ts == "?") return null;
        return DateTime.TryParseExact(ts, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc)
            ? utc.ToLocalTime() : null;
    }

    public static string FormatTs(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The sidebar's time column: a time today, "Yesterday", a weekday this week, a date before that.</summary>
    public static string ListTime(DateTime? local, DateTime now)
    {
        if (local is not { } t) return "";
        var days = (now.Date - t.Date).Days;
        if (days <= 0) return t.ToString("t", CultureInfo.CurrentCulture);
        if (days == 1) return "Yesterday";
        if (days < 7) return t.ToString("dddd", CultureInfo.CurrentCulture);
        return t.ToString("d", CultureInfo.CurrentCulture);
    }

    /// <summary>The centered stamp between runs of bubbles: "Today 4:42 PM", "Tuesday 9:10 AM", "Mar 3, 2026 at 9:10 AM".</summary>
    public static string DividerTime(DateTime t, DateTime now)
    {
        var time = t.ToString("t", CultureInfo.CurrentCulture);
        var days = (now.Date - t.Date).Days;
        if (days <= 0) return $"Today {time}";
        if (days == 1) return $"Yesterday {time}";
        if (days < 7) return $"{t.ToString("dddd", CultureInfo.CurrentCulture)} {time}";
        var date = t.Year == now.Year
            ? t.ToString("ddd, MMM d", CultureInfo.CurrentCulture)
            : t.ToString("MMM d, yyyy", CultureInfo.CurrentCulture);
        return $"{date} at {time}";
    }

    public readonly record struct Span(string Text, string? Url);

    /// <summary>Split text into plain runs and links.</summary>
    public static List<Span> Linkify(string text)
    {
        var spans = new List<Span>();
        var at = 0;
        foreach (Match m in UrlRx().Matches(text))
        {
            var url = m.Value.TrimEnd('.', ',', ';', ':', '!', '?', '\'', '"');
            // A closing bracket belongs to the sentence unless the URL opened one.
            while (url.EndsWith(')') && url.Count(c => c == ')') > url.Count(c => c == '(')) url = url[..^1];
            if (!Uri.TryCreate(url, UriKind.Absolute, out _)) continue;
            if (m.Index > at) spans.Add(new Span(text[at..m.Index], null));
            spans.Add(new Span(url, url));
            at = m.Index + url.Length;
        }
        if (at < text.Length) spans.Add(new Span(text[at..], null));
        return spans;
    }

    public static string? SoleUrl(string text)
    {
        var spans = Linkify(text.Trim());
        return spans.Count == 1 && spans[0].Url is { } u ? u : null;
    }

    public static string HostOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? (u.Host.StartsWith("www.") ? u.Host[4..] : u.Host) : "";

    /// <summary>
    /// How many emoji a message is made of, when it is made of nothing else; 0 otherwise.
    /// Messages draws one to three emoji on their own large and without a bubble.
    /// </summary>
    public static int EmojiOnlyCount(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 64) return 0;
        var count = 0;
        var e = StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext())
        {
            var element = (string)e.Current;
            if (string.IsNullOrWhiteSpace(element)) continue;
            if (!IsEmojiElement(element)) return 0;
            count++;
        }
        return count;
    }

    private static bool IsEmojiElement(string element)
    {
        var first = Rune.GetRuneAt(element, 0).Value;
        if (first >= 0x1F000) return true;                                   // pictographs, flags, symbols
        if (first is >= 0x2600 and <= 0x27BF) return true;                   // misc symbols, dingbats
        if (first is >= 0x2B00 and <= 0x2BFF or >= 0x2300 and <= 0x23FF) return true;
        // Text-default characters count only with the emoji presentation selector or a keycap.
        return element.Contains('️') || element.Contains('⃣');
    }
}
