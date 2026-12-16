namespace WinBlip.Core.Model;

public sealed record EmojiEntry(string Glyph, string Name, string Category, string Aliases)
{
    public override string ToString() => Glyph;
}

public static class EmojiCatalog
{
    public static IReadOnlyList<EmojiEntry> All { get; } = Load();

    private static List<EmojiEntry> Load()
    {
        using var reader = new StreamReader(typeof(EmojiCatalog).Assembly.GetManifestResourceStream("WinBlip.Emoji")!);
        List<EmojiEntry> entries = [];
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t');
            entries.Add(new(fields[0], fields[1], fields[2], fields.Length > 3 ? fields[3] : ""));
        }
        return entries;
    }

    public static IEnumerable<EmojiEntry> Find(string query)
    {
        var terms = query.Trim().Trim(':').Split([' ', '_'], StringSplitOptions.RemoveEmptyEntries);
        return All.Where(e => terms.All(term => e.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
            || e.Aliases.Contains(term, StringComparison.OrdinalIgnoreCase) || e.Glyph == term))
            .OrderByDescending(e => e.Aliases.Split(' ').Contains(query.Trim().Trim(':'), StringComparer.OrdinalIgnoreCase));
    }
}
