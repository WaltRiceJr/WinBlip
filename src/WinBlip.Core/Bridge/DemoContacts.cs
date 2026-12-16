using System.Text;
using System.Text.Json;
using WinBlip.Core.Model;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Bridge;

public sealed partial class DemoTransport
{
    private const string Maya = "+15555550101";
    private readonly List<WireContact> _created = [];

    private IEnumerable<WireContact> Directory()
    {
        foreach (var person in _people.Values.Where(p => p.Name.Length > 0))
        {
            if (_created.Any(c => new DirectoryEntry(c).Addresses.Any(a => a.Value == person.Handle))) continue;
            yield return new WireContact
            {
                Name = person.Name, Modified = person.Handle == Maya ? 2 : 1,
                Org = person.Handle == Maya ? "Trail Club" : null,
                Phones = person.Handle.Contains('@') ? [] : [new() { Number = person.Handle, Label = "mobile" }],
                Emails = person.Handle.Contains('@') ? [new() { Address = person.Handle }] :
                    person.Handle == Maya ? [new() { Address = "maya@example.com", Label = "work" }] : []
            };
        }
        foreach (var contact in _created) yield return contact;
    }

    private ExecResult Contacts(string tool, IReadOnlyList<string> args, ReadOnlyMemory<byte> stdin)
    {
        static ExecResult Reply(object value) => new(0, JsonSerializer.SerializeToUtf8Bytes(value, ContactClient.Options), "");
        var rows = Directory().Select(c => new DirectoryEntry(c)).ToArray();
        if (args.Contains("find")) return Json(rows.Where(r => r.Matches(args[2])).Select(r => r.Contact));
        if (args.Contains("dump")) return Json(rows.Select(r => r.Contact));
        if (args.Contains("sources")) return Reply(new[] { new ContactSource("iCloud", rows.Length, null), new ContactSource("On My Mac", 1, null) });

        static string Key(string input) => input.Contains('@') ? input.ToLowerInvariant() : DirectoryEntry.Digits(input);
        DirectoryEntry? Find(string address) => rows.FirstOrDefault(r => r.Addresses.Any(a => Key(a.Value) == Key(address)));
        ContactMatch Match(string address)
        {
            if (Find(address) is not { } row) return new(address, []);
            List<ContactCard> cards = [new("cloud-" + Key(address), 1, "iCloud", _people.GetValueOrDefault(address)?.Photo == true, 1)];
            if (Key(address) == Key(Maya)) cards.Add(new("local-maya", 2, "On My Mac", false, 1));
            return new(address, [new(row.Name, cards.ToArray())]);
        }

        using var doc = JsonDocument.Parse(stdin);
        var root = doc.RootElement;
        string Get(string key) => root.GetProperty(key).GetString()!;
        if (tool == "contact-save")
        {
            var draft = new ContactDraft(Get("firstName"), Get("lastName"), Get("phone"), Get("email"));
            draft.Validate();
            if (!root.GetProperty("confirmed").GetBoolean()) return Reply(new { ok = false, code = "invalid" });
            if (Find(draft.Phone) != null || Find(draft.Email) != null) return Reply(new { ok = false, code = "duplicate" });
            _created.Add(new WireContact
            {
                Name = draft.Name, Modified = 3 + _created.Count,
                Phones = draft.Phone.Length == 0 ? [] : [new() { Number = draft.Phone, Label = "mobile" }],
                Emails = draft.Email.Length == 0 ? [] : [new() { Address = draft.Email, Label = "home" }]
            });
            foreach (var address in new DirectoryEntry(_created[^1]).Addresses)
                Add(address.Value, draft.Name, 0xFF777777, false);
            return Reply(new { ok = true, created = true });
        }
        if (args.Contains("shared-city"))
            return Reply(new { ok = true, city = Get("handle") == Maya ? "Portland" : null,
                observedAt = DateTimeOffset.UtcNow, expiresAt = DateTimeOffset.UtcNow.AddMinutes(5) });
        var operation = Get("operation");
        if (operation == "audit")
        {
            var matches = root.GetProperty("handles").EnumerateArray().Select(h => Match(h.GetString()!)).ToArray();
            return Reply(new { ok = true, handleCount = matches.Length, noMatchCount = matches.Count(m => m.Candidates.Length == 0),
                duplicates = matches.Where(m => m.Candidates.FirstOrDefault()?.Cards.Length > 1), conflicts = Array.Empty<ContactMatch>() });
        }
        var handle = Get("handle");
        var match = Match(handle);
        if (operation == "candidates") return Reply(new { ok = true, handle, match.Candidates });
        var token = Get("token");
        if (Find(handle) is not { } entry || !match.Candidates.SelectMany(c => c.Cards).Any(c => c.Token == token))
            return Reply(new { ok = false, error = "Card unavailable." });
        if (operation == "open") return Reply(new { ok = true, opened = true });
        var fields = entry.Addresses.Where(a => token != "local-maya" || !a.Email)
            .Select(a => new ContactField(a.Email ? "email" : "phone", a.Label, a.Value)).ToList();
        if (operation == "details") return Reply(new { ok = true, handle, token, fields });
        static string Escape(string s) => s.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,");
        var text = $"BEGIN:VCARD\r\nVERSION:3.0\r\nFN:{Escape(entry.Name)}\r\n" +
            string.Concat(fields.Select(f => (f.Key == "phone" ? "TEL:" : "EMAIL:") + Escape(f.Value) + "\r\n")) + "END:VCARD\r\n";
        return Reply(new { ok = true, handle, token, vcard = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) });
    }
}
