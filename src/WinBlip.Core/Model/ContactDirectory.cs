using System.Text.RegularExpressions;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Model;

public sealed record ContactAddress(string Value, string Label, bool Email);

public sealed class DirectoryEntry
{
    public WireContact Contact { get; }
    public string Name { get; }
    public string Subtitle { get; }
    public IReadOnlyList<ContactAddress> Addresses { get; }
    private readonly string _index;

    public DirectoryEntry(WireContact contact)
    {
        Contact = contact;
        var phones = (contact.Phones ?? []).Select(p => new ContactAddress(p.Number?.Trim() ?? "", Label(p.Label, "Phone"), false));
        var emails = (contact.Emails ?? []).Select(e => new ContactAddress(e.Address?.Trim() ?? "", Label(e.Label, "Email"), true));
        Addresses = phones.Concat(emails).Where(a => a.Value.Length > 0).ToList();
        Name = string.IsNullOrWhiteSpace(contact.Name) ? contact.Org ?? "Unnamed contact" : contact.Name;
        Subtitle = !string.IsNullOrWhiteSpace(contact.Org) && contact.Org != Name ? contact.Org
            : Addresses.FirstOrDefault()?.Value ?? contact.Title ?? "";
        _index = string.Join(' ', Name, contact.Nick, contact.Org, contact.Title, contact.First, contact.Last,
            string.Join(' ', Addresses.Select(a => a.Value)));
    }

    public bool Matches(string query) =>
        query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(q => _index.Contains(q, StringComparison.CurrentCultureIgnoreCase))
        || (query.Any(char.IsAsciiDigit) && query.All(ch => char.IsAsciiDigit(ch) || "+()- ./".Contains(ch))
            && Addresses.Any(a => !a.Email && Digits(a.Value).Contains(Digits(query))));

    public static string Label(string? raw, string fallback)
    {
        var label = TextUtil.ContactLabel(raw);
        return label.Length > 0 ? label : fallback;
    }

    public static string Digits(string value) => new(value.Where(char.IsAsciiDigit).ToArray());

    public static bool ValidAddress(string value) => value.Contains('@')
        ? value.Length <= 254 && Regex.IsMatch(value, @"\A[^@\s]+@[^@\s]+\z")
        : Regex.IsMatch(value, @"\A\+?[0-9(][0-9 ()./-]{2,39}\z") && Digits(value).Length is >= 5 and <= 15;

    // The bridge rejects a whole audit if two inputs have the same normalized key.
    public static string[] AuditHandles(IEnumerable<Conversation> chats)
    {
        static string Key(string value)
        {
            if (value.Contains('@')) return value.ToLowerInvariant();
            var digits = Digits(value);
            return digits.Length > 10 ? digits[^10..] : digits;
        }
        return chats.OrderByDescending(c => c.LastTs, StringComparer.Ordinal)
            .SelectMany(c => c.IsGroup ? c.Participants : new[] { c.Id }.Concat(c.Aliases))
            .Where(ValidAddress).DistinctBy(Key).Take(200).ToArray();
    }
}

public sealed record ContactDraft(string FirstName, string LastName, string Phone, string Email)
{
    public string Handle => Phone.Length > 0 ? Phone : Email;
    public string Name => $"{FirstName} {LastName}".Trim();

    public void Validate()
    {
        if (Name.Length == 0 || FirstName.Length > 160 || LastName.Length > 160)
            throw new ArgumentException("Enter a first or last name.");
        if (new[] { FirstName, LastName, Phone, Email }.Any(v => v.Any(char.IsControl)))
            throw new ArgumentException("Remove control characters from the contact.");
        if (Phone.Length == 0 && Email.Length == 0) throw new ArgumentException("Enter a phone number or email.");
        if (Phone.Length > 0 && (Phone.Contains('@') || !DirectoryEntry.ValidAddress(Phone)))
            throw new ArgumentException("Enter a phone number with 5 to 15 digits.");
        if (Email.Length > 0 && (!Email.Contains('@') || !DirectoryEntry.ValidAddress(Email)))
            throw new ArgumentException("Enter a valid email address.");
    }
}
