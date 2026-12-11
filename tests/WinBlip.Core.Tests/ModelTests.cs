using WinBlip.Core.Bridge;
using WinBlip.Core.Model;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Tests;

public class TextUtilTests
{
    [Theory]
    [InlineData("chat123456789", true)]
    [InlineData("0123456789abcdef0123456789ABCDEF", true)]
    [InlineData("+15555550101", false)]
    [InlineData("someone@example.com", false)]
    [InlineData("", false)]
    public void Group_ids_are_told_from_handles(string id, bool group) => Assert.Equal(group, TextUtil.IsGroupId(id));

    [Fact]
    public void Us_numbers_are_written_the_way_people_write_them()
    {
        Assert.Equal("(555) 555-0101", TextUtil.PrettyHandle("+15555550101"));
        Assert.Equal("+442079460000", TextUtil.PrettyHandle("+442079460000"));
        Assert.Equal("a@example.com", TextUtil.PrettyHandle("a@example.com"));
    }

    [Theory]
    [InlineData("🐕", 1)]
    [InlineData("🎹🎶", 2)]
    [InlineData("👍🏽 ❤️ 🇨🇦", 3)]
    [InlineData("ok 👍", 0)]
    [InlineData("123", 0)]
    [InlineData("", 0)]
    public void Emoji_only_messages_are_counted(string text, int expected) => Assert.Equal(expected, TextUtil.EmojiOnlyCount(text));

    [Fact]
    public void Links_are_found_without_their_trailing_punctuation()
    {
        var spans = TextUtil.Linkify("See https://example.com/a(b), then (https://example.org/x).");
        Assert.Equal(["https://example.com/a(b)", "https://example.org/x"], spans.Where(s => s.Url is not null).Select(s => s.Url!));
        Assert.Equal("See https://example.com/a(b), then (https://example.org/x).", string.Concat(spans.Select(s => s.Text)));
    }

    [Fact]
    public void Wire_stamps_parse_as_utc_and_keep_their_order()
    {
        var t = TextUtil.ParseTs("2026-09-07T18:33:12Z");
        Assert.Equal(new DateTime(2026, 9, 7, 18, 33, 12, DateTimeKind.Utc), t!.Value.ToUniversalTime());
        Assert.Null(TextUtil.ParseTs("?"));
        Assert.Equal("2026-09-07T18:33:12Z", TextUtil.FormatTs(t.Value));
    }

    [Fact]
    public void Arguments_are_quoted_the_way_the_mac_dispatcher_splits_them()
    {
        Assert.Equal("imsg 'it'\\''s' '--chat' 'a b'", ShellQuote.Join("imsg", ["it's", "--chat", "a b"]));
    }
}

public class ConversationBuilderTests
{
    private static WireChat Chat(string id, string last, string? lastName = null, bool pinned = false, int? pin = null, string? name = null) => new()
    {
        Id = id, Last = last, LastText = "hi", LastName = lastName, Pinned = pinned, PinOrder = pin, Name = name, Service = "iMessage",
    };

    [Fact]
    public void Pins_come_first_in_messages_order_then_newest_activity()
    {
        var list = ConversationBuilder.Build(
            [Chat("+15555550101", "2026-01-01T00:00:00Z"), Chat("+15555550102", "2026-01-03T00:00:00Z"),
             Chat("+15555550103", "2026-01-02T00:00:00Z", pinned: true, pin: 1), Chat("+15555550104", "2025-01-02T00:00:00Z", pinned: true, pin: 0)],
            [], null, new Dictionary<string, string>(), new Dictionary<string, string>());
        Assert.Equal(["+15555550104", "+15555550103", "+15555550102", "+15555550101"], list.Select(c => c.Id));
    }

    [Fact]
    public void A_dm_is_titled_with_the_contact_and_remembers_it_when_the_bridge_omits_it()
    {
        var names = new Dictionary<string, string>();
        var first = ConversationBuilder.Build([Chat("+15555550101", "2026-01-01T00:00:00Z", "Maya Okafor")], [], null, new Dictionary<string, string>(), names);
        var second = ConversationBuilder.Build([Chat("+15555550101", "2026-01-02T00:00:00Z")], [], null, new Dictionary<string, string>(), names);
        Assert.Equal("Maya Okafor", first[0].Title);
        Assert.Equal("Maya Okafor", second[0].Title);
    }

    [Fact]
    public void An_unnamed_group_is_titled_with_its_members_and_carries_its_send_guid()
    {
        var group = new WireGroup
        {
            Chat = "chat1", Guid = "iMessage;+;chat1", Name = "", Participants = ["+15555550101", "+15555550102", "x@example.com"],
            ParticipantNames = new() { ["+15555550101"] = "Maya Okafor", ["+15555550102"] = "+15555550102", ["x@example.com"] = "Xi Chen" },
            ParticipantShortNames = new() { ["+15555550101"] = "Maya", ["+15555550102"] = "+15555550102", ["x@example.com"] = null },
        };
        var c = ConversationBuilder.Build([Chat("chat1", "2026-01-01T00:00:00Z")], [group], null, new Dictionary<string, string>(), new Dictionary<string, string>())[0];
        Assert.True(c.IsGroup);
        Assert.Equal("Maya, (555) 555-0102 & Xi", c.Title);
        Assert.Equal(["--chat-id", "iMessage;+;chat1"], ConversationBuilder.TargetFor(c, "SMS").Args());
    }

    [Fact]
    public void A_dot_shows_until_this_machine_has_seen_the_newest_inbound()
    {
        var chats = new[] { Chat("+15555550101", "2026-01-05T00:00:00Z") };
        var read = new WireReadState { Chats = [new WireReadChat { Chat = "+15555550101", Unread = 2, Latest = "2026-01-05T00:00:00Z" }] };
        var names = new Dictionary<string, string>();
        Assert.Equal(2, ConversationBuilder.Build(chats, [], read, new Dictionary<string, string>(), names)[0].Unread);
        Assert.Equal(0, ConversationBuilder.Build(chats, [], read, new Dictionary<string, string> { ["+15555550101"] = "2026-01-05T00:00:00Z" }, names)[0].Unread);
        // Something newer arrived after the mark: the dot comes back.
        Assert.Equal(2, ConversationBuilder.Build(chats, [], read, new Dictionary<string, string> { ["+15555550101"] = "2026-01-04T00:00:00Z" }, names)[0].Unread);
    }

    [Fact]
    public void A_dm_sends_on_its_service_and_a_green_thread_stays_green()
    {
        var c = new Conversation { Id = "+15555550104" };
        Assert.Equal(["--to", "+15555550104"], ConversationBuilder.TargetFor(c, "iMessage").Args());
        Assert.Equal(["--to", "+15555550104", "--service", "SMS"], ConversationBuilder.TargetFor(c, "SMS").Args());
    }
}

public class ThreadLayoutTests
{
    private static long _id = 1;
    private static WireMessage M(string ts, string text, bool fromMe = false, string? handle = "+15555550101", string service = "iMessage") => new()
    {
        Id = _id++, Ts = ts, Text = text, FromMe = fromMe, Handle = fromMe ? null : handle, Service = service, Chat = "+15555550101", Error = 0,
    };

    private static readonly Conversation Dm = new() { Id = "+15555550101", Title = "Maya" };
    private static readonly DateTime Now = new(2026, 6, 2, 12, 0, 0, DateTimeKind.Local);

    [Fact]
    public void Runs_are_grouped_and_a_long_gap_starts_a_new_stamp()
    {
        var items = ThreadLayout.Build(
            [M("2026-06-01T10:00:00Z", "a"), M("2026-06-01T10:01:00Z", "b"), M("2026-06-01T10:02:00Z", "c", fromMe: true), M("2026-06-01T14:00:00Z", "d", fromMe: true)],
            Dm, [], Now);
        Assert.Equal([true, false, false, false, true, false], items.Select(i => i.IsDivider));
        Assert.True(items[1].FirstInRun && !items[1].LastInRun);
        Assert.True(!items[2].FirstInRun && items[2].LastInRun);
        Assert.True(items[3].FirstInRun && items[3].LastInRun);      // the stamp splits our two sends
        Assert.True(items[5].FirstInRun && items[5].LastInRun);
    }

    [Fact]
    public void The_receipt_sits_under_our_newest_message_only()
    {
        var a = M("2026-06-01T10:00:00Z", "one", fromMe: true); a.Delivered = true; a.ReadAt = "2026-06-01T10:00:30Z";
        var b = M("2026-06-01T10:01:00Z", "two", fromMe: true); b.Delivered = true;
        var items = ThreadLayout.Build([a, b], Dm, [], Now).Where(i => !i.IsDivider).ToList();
        Assert.Equal("", items[0].Caption);
        Assert.Equal("Delivered", items[1].Caption);
    }

    [Fact]
    public void A_failed_send_says_so_and_moves_a_phone_thread_to_sms()
    {
        var theirs = M("2026-06-01T09:00:00Z", "hi");
        var ours = M("2026-06-01T10:00:00Z", "hello", fromMe: true); ours.Error = 22;
        var item = ThreadLayout.Build([theirs, ours], Dm, [], Now).Last();
        Assert.Equal("Not Delivered", item.Caption);
        Assert.True(item.CaptionIsError);
        Assert.Equal("SMS", ThreadLayout.SendServiceFor([theirs, ours], "+15555550101"));
        // The same failure to an email address can only ever be iMessage.
        Assert.Equal("iMessage", ThreadLayout.SendServiceFor([theirs, ours], "maya@example.com"));
    }

    [Fact]
    public void The_next_send_follows_how_they_last_reached_us()
    {
        Assert.Equal("SMS", ThreadLayout.SendServiceFor([M("2026-06-01T09:00:00Z", "hi", service: "SMS")], "+15555550101"));
        Assert.Equal("iMessage", ThreadLayout.SendServiceFor([], "+15555550101"));
        // An iMessage of ours that provably arrived after their last text wins over that text.
        var sms = M("2026-06-01T09:00:00Z", "old", service: "SMS");
        var blue = M("2026-06-02T09:00:00Z", "new", fromMe: true); blue.Delivered = true;
        Assert.Equal("iMessage", ThreadLayout.SendServiceFor([sms, blue], "+15555550101"));
    }

    [Fact]
    public void Tapbacks_fold_by_emoji_and_a_lone_link_becomes_its_card()
    {
        var m = M("2026-06-01T10:00:00Z", "https://example.com/x");
        m.Link = new WireLink { Url = "https://example.com/x", Title = "X" };
        m.Tapbacks = [new() { Emoji = "👍", FromMe = true }, new() { Emoji = "👍", By = "Jonas" }, new() { Emoji = "❤️", By = "Priya" }];
        var item = ThreadLayout.Build([m], Dm, [], Now).Last();
        Assert.Equal("", item.Text);
        Assert.NotNull(item.Link);
        Assert.Equal(2, item.Tapbacks.Count);
        Assert.Equal(("👍", 2, true), (item.Tapbacks[0].Emoji, item.Tapbacks[0].Count, item.Tapbacks[0].Mine));
    }

    [Fact]
    public void Unsent_messages_are_tombstones_and_tapback_rows_are_not_bubbles()
    {
        var gone = M("2026-06-01T10:00:00Z", "secret"); gone.Retracted = true;
        var reaction = M("2026-06-01T10:01:00Z", "Loved “x”"); reaction.Tapback = true;
        var items = ThreadLayout.Build([gone, reaction], Dm, [], Now).Where(i => !i.IsDivider).ToList();
        var only = Assert.Single(items);
        Assert.True(only.Tombstone);
        Assert.Equal("Maya unsent a message", only.Text);
    }

    [Fact]
    public void Pending_sends_trail_the_transcript_until_the_mac_lists_them()
    {
        var pending = new PendingSend { LocalId = "x", Text = "on my way" };
        var items = ThreadLayout.Build([M("2026-06-01T10:00:00Z", "where are you")], Dm, [pending], Now);
        Assert.Equal("p:x", items[^1].Key);
        Assert.Equal("Sending…", items[^1].Caption);
        pending.State = PendingState.Failed;
        pending.Error = "the Mac is unreachable";
        Assert.True(ThreadLayout.Build([], Dm, [pending], Now)[^1].CaptionIsError);
    }
}
