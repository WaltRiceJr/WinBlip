using System.Text;
using WinBlip.Core.Bridge;
using WinBlip.Core.Model;

namespace WinBlip.Core.Tests;

public class ContactTests
{
    private const string Maya = "+15555550101";

    [Fact]
    public void Directory_searches_names_businesses_and_formatted_numbers()
    {
        var entry = new DirectoryEntry(new() { Name = "Jane Smith", Org = "Bikes", Nick = "Jay",
            Phones = [new() { Number = "+1 (555) 555-0101", Label = "_$!<Mobile>!$_" }] });
        Assert.True(entry.Matches("Bikes jay"));
        Assert.True(entry.Matches("Smith jane"));
        Assert.True(entry.Matches("555.555.0101"));
        Assert.False(entry.Matches("555-0199"));
        Assert.Equal("Mobile", Assert.Single(entry.Addresses).Label);
        Assert.False(DirectoryEntry.ValidAddress("555-555-0101 ext 5"));
    }

    [Fact]
    public void Audit_deduplicates_and_limits_handles()
    {
        var ids = new[] { Maya, "555-555-0101", "a@b.com", "A@B.com", "chat100" }
            .Concat(Enumerable.Range(0, 250).Select(i => $"a{i}@example.com"));
        var handles = DirectoryEntry.AuditHandles(ids.Select(id => new Conversation { Id = id }));
        Assert.Equal(200, handles.Length);
        Assert.Equal([Maya, "a@b.com", "a0@example.com"], handles[..3]);
    }

    [Fact]
    public async Task Card_selection_controls_fields_and_export()
    {
        await using var bridge = new BridgeClient(new DemoTransport());
        var client = bridge.Contacts;
        Assert.Equal(2, (await client.SourcesAsync(default)).Length);
        var match = await client.MatchesAsync(Maya, default);
        var cards = Assert.Single(match.Candidates).Cards;
        Assert.Equal(2, cards.Length);
        Assert.Equal(2, (await client.FieldsAsync(Maya, cards[0].Token, default)).Length);
        Assert.Single(await client.FieldsAsync(Maya, cards[1].Token, default));
        var cloud = Encoding.UTF8.GetString(await client.VCardAsync(Maya, cards[0].Token, default));
        Assert.Contains("EMAIL:maya@example.com", cloud);
        Assert.DoesNotContain("EMAIL:", Encoding.UTF8.GetString(await client.VCardAsync(Maya, cards[1].Token, default)));
        await client.OpenAsync(Maya, cards[1].Token, default);
        await Assert.ThrowsAsync<BridgeToolException>(() => client.OpenAsync("theo@example.com", cards[1].Token, default));
        Assert.Equal("Portland", (await client.CityAsync(Maya, default)).City);
        var audit = await client.AuditAsync([Maya, "+15555550107"], default);
        Assert.Equal(Maya, Assert.Single(audit.Duplicates).Handle);
        Assert.Equal(1, audit.NoMatchCount);
    }

    [Fact]
    public async Task Save_validates_both_addresses_and_updates_directory_without_sending()
    {
        var transport = new DemoTransport();
        await using var bridge = new BridgeClient(transport);
        var client = bridge.Contacts;
        var draft = new ContactDraft("Ren", "Drew", "+15555550107", "ren@example.com");
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateAsync(draft with { Email = "bad" }, default));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateAsync(draft with { FirstName = "", LastName = "" }, default));
        await client.CreateAsync(draft, default);
        var saved = Assert.Single(await bridge.FindContactsAsync("Ren Drew"));
        Assert.Equal(draft.Phone, Assert.Single(saved.Phones!).Number);
        Assert.Equal(draft.Email, Assert.Single(saved.Emails!).Address);
        await Assert.ThrowsAsync<BridgeToolException>(() => client.CreateAsync(draft with { Phone = "" }, default));
        Assert.Single(await client.DirectoryAsync(default), c => c.Name == draft.Name);
        Assert.Empty(transport.Sent);
    }
}
