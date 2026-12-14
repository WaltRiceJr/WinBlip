using System.Text.RegularExpressions;

namespace WinBlip.Core.Model;

/// <summary>Recognize the same one-time code formats as Blip's collector.</summary>
public static partial class SecurityCode
{
    [GeneratedRegex(@"(?:^|\s)@[\w-]+(?:\.[\w-]+)+\s+#([A-Za-z0-9-]{4,12})\b")]
    private static partial Regex DomainCode();

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex Url();

    [GeneratedRegex(@"\bG-([0-9]{6,8})\b")]
    private static partial Regex GoogleCode();

    [GeneratedRegex(@"code|\bpin\b|\botp\b|one[- ]?time|verif|security|authenticat|\b2fa\b|two[- ]factor|token|confirm|\blog ?in\b|sign[- ]?in|access", RegexOptions.IgnoreCase)]
    private static partial Regex Trigger();

    [GeneratedRegex(@"(?<![\d$€£#(+.-])\b(?:[0-9]{3}[ -][0-9]{3}|[0-9]{4,8})\b(?!%|[.-]\d)")]
    private static partial Regex Digits();

    [GeneratedRegex(@"\b(?:card|account|acct|ending(?:\s+in)?|last|ref(?:erence)?|order|ticket|invoice|case|no\.?|number)\s*[:#]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex OtherLabel();

    public static string? Extract(string text)
    {
        var bound = DomainCode().Match(text);
        if (bound.Success) return bound.Groups[1].Value;
        text = Url().Replace(text, " ");
        var google = GoogleCode().Match(text);
        if (google.Success) return google.Groups[1].Value;

        // Walk both ordered sets once. Prefer the closest trigger, then the longer code.
        var next = Trigger().Match(text);
        if (!next.Success) return null;
        int? previous = null;
        string? best = null;
        var distance = int.MaxValue;
        foreach (Match token in Digits().Matches(text))
        {
            var start = Math.Max(0, token.Index - 24);
            if (OtherLabel().IsMatch(text.AsSpan(start, token.Index - start))) continue;
            while (next.Success && next.Index < token.Index)
            {
                previous = next.Index;
                next = next.NextMatch();
            }
            var gap = Math.Min(token.Index - previous ?? int.MaxValue,
                next.Success ? next.Index - token.Index : int.MaxValue);
            var code = token.Value.Replace("-", "").Replace(" ", "");
            if (gap < distance || (gap == distance && code.Length > best?.Length))
            {
                best = code;
                distance = gap;
            }
        }
        return best;
    }
}
