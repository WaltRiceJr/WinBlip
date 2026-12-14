using System.Text;
using WinBlip.Core.Bridge;
using WinBlip.Core.Model;
using WinBlip.Core.Services;

namespace WinBlip.Core.Tests;

/// <summary>The client against the demo transport, which speaks the bridge's wire format.</summary>
public class SessionTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "winblip-tests-" + Guid.NewGuid().ToString("N"));
    private DemoTransport _demo = null!;
    private BlipSession _session = null!;

    public Task InitializeAsync()
    {
        _demo = new DemoTransport { AutoReply = false };
        var store = new JsonStore<AppState>(Path.Combine(_dir, "state.json"));
        _session = new BlipSession(new BridgeClient(_demo), store, store.Load());
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _session.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static async Task<T> Until<T>(Func<T?> probe, int seconds = 10) where T : class
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (probe() is { } value) return value;
            await Task.Delay(25);
        }
        throw new TimeoutException("the session never got there");
    }

    private async Task<IReadOnlyList<Conversation>> StartedAsync()
    {
        _session.Start();
        return await Until(() => _session.Conversations.Count > 0 && _session.Status is { State: LinkState.Online, Push: true } ? _session.Conversations : null);
    }

    [Fact]
    public async Task The_inbox_lists_pins_first_with_names_previews_and_dots()
    {
        var list = await StartedAsync();
        Assert.Equal(["Maya Okafor", "Trailheads"], list.Take(2).Select(c => c.Title));
        Assert.All(list.Take(2), c => Assert.True(c.Pinned));
        var maya = list[0];
        Assert.Equal(2, maya.Unread);
        Assert.False(maya.IsGroup);
        var trail = list[1];
        Assert.True(trail.IsGroup);
        Assert.StartsWith("Maya: ", trail.Preview);
        Assert.Equal("Dad & Ines", list.Single(c => c.Id == "chat100000000000000002").Title);
        Assert.Equal("(555) 555-0107", list.Single(c => c.Id == "+15555550107").Title);
        Assert.Equal(2, _session.TotalUnread);
    }

    [Fact]
    public async Task Opening_a_conversation_clears_its_dot_here_and_remembers_across_runs()
    {
        var maya = (await StartedAsync())[0];
        var thread = await _session.LoadThreadAsync(maya, 80);
        _session.MarkRead(maya, thread.Last(m => !m.FromMe).Ts, pushToMac: false);
        Assert.Equal(0, _session.Conversations[0].Unread);
        Assert.Contains(maya.Id, new JsonStore<AppState>(Path.Combine(_dir, "state.json")).Load().ReadMarks.Keys);
    }

    [Fact]
    public async Task Pinning_moves_the_conversation_at_once_and_the_mac_confirms_it()
    {
        var list = await StartedAsync();
        var jonas = list.Single(c => c.Title == "Jonas Lindqvist");
        Assert.False(jonas.Pinned);

        var seen = new List<bool>();
        _session.ConversationsChanged += l => { lock (seen) seen.Add(l.Single(c => c.Id == jonas.Id).Pinned); };
        var pinning = _session.SetPinnedAsync(jonas, true);
        Assert.True(_session.Conversations.Single(c => c.Id == jonas.Id).Pinned);      // before the Mac has answered
        await pinning;
        await Until(() => _session.Conversations.Take(3).Select(c => c.Title).SequenceEqual(["Maya Okafor", "Trailheads", "Jonas Lindqvist"]) ? "ok" : null);
        await Task.Delay(400);                                                          // a refresh from the Mac's own answer
        lock (seen) Assert.DoesNotContain(false, seen);                                 // and it never flickered back

        var maya = _session.Conversations[0];
        await _session.SetPinnedAsync(maya, false);
        await Until(() => _session.Conversations.Take(2).Select(c => c.Title).SequenceEqual(["Trailheads", "Jonas Lindqvist"]) ? "ok" : null);
    }

    [Fact]
    public async Task A_change_the_mac_refuses_is_put_back_and_groups_are_not_attempted()
    {
        var list = await StartedAsync();
        var maya = list[0];
        var group = list.First(c => c.IsGroup);

        _demo.Offline = true;
        await Assert.ThrowsAsync<BridgeOfflineException>(() => _session.SetMutedAsync(maya, true));
        Assert.False(_session.Conversations.Single(c => c.Id == maya.Id).Muted);
        await Assert.ThrowsAsync<BridgeOfflineException>(() => _session.SetPinnedAsync(maya, false));
        Assert.True(_session.Conversations.Single(c => c.Id == maya.Id).Pinned);
        _demo.Offline = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => _session.SetPinnedAsync(group, false));
        Assert.True(_session.Conversations.Single(c => c.Id == group.Id).Pinned);
    }

    [Fact]
    public async Task Hiding_alerts_reaches_the_mac_and_quiets_the_unread_count()
    {
        var maya = (await StartedAsync())[0];
        Assert.Equal(2, _session.TotalUnread);
        await _session.SetMutedAsync(maya, true);
        Assert.True(_session.Conversations.Single(c => c.Id == maya.Id).Muted);
        Assert.Equal(1, _session.TotalUnread);
        await _session.SetMutedAsync(_session.Conversations.Single(c => c.Id == maya.Id), false);
        await Until(() => _session.TotalUnread == 2 ? "ok" : null);
    }

    [Fact]
    public async Task Marking_unread_brings_the_dot_back_until_the_conversation_is_opened_again()
    {
        var jonas = (await StartedAsync()).Single(c => c.Title == "Jonas Lindqvist");
        Assert.Equal(0, jonas.Unread);

        await _session.MarkUnreadAsync(jonas);
        Assert.True(_session.Conversations.Single(c => c.Id == jonas.Id).Unread > 0);
        Assert.Contains(jonas.Id, new JsonStore<AppState>(Path.Combine(_dir, "state.json")).Load().LocalUnread);
        // The Mac was told too: its own count says so once the read mark here is out of the way.
        await Until(() => _session.Conversations.Single(c => c.Id == jonas.Id).Unread > 0 ? "ok" : null);

        await _session.MarkReadEverywhereAsync(_session.Conversations.Single(c => c.Id == jonas.Id));
        Assert.Equal(0, _session.Conversations.Single(c => c.Id == jonas.Id).Unread);
        await Task.Delay(500);                                                          // the Mac's refreshed answer agrees
        Assert.Equal(0, _session.Conversations.Single(c => c.Id == jonas.Id).Unread);
        Assert.DoesNotContain(jonas.Id, new JsonStore<AppState>(Path.Combine(_dir, "state.json")).Load().LocalUnread);

        // A group can only be marked here; nothing is asked of the Mac.
        var group = _session.Conversations.First(c => c.IsGroup && c.Unread == 0);
        await _session.MarkUnreadAsync(group);
        Assert.True(_session.Conversations.Single(c => c.Id == group.Id).Unread > 0);
    }

    [Fact]
    public async Task A_hidden_conversation_is_out_of_the_count_and_returns_for_good_with_its_next_message()
    {
        var list = await StartedAsync();
        var maya = list.Single(c => c.Title == "Maya Okafor");
        var group = list.First(c => c.IsGroup);
        Assert.True(maya.Unread > 0);
        var before = _session.TotalUnread;
        var store = new JsonStore<AppState>(Path.Combine(_dir, "state.json"));

        _session.SetHidden(maya, true);
        _session.SetHidden(group, true);                                               // local, so a group can be hidden too
        Assert.True(_session.Conversations.Single(c => c.Id == maya.Id).Hidden);
        Assert.True(_session.Conversations.Single(c => c.Id == group.Id).Hidden);
        Assert.True(_session.TotalUnread < before);
        Assert.Equal(2, store.Load().Hidden.Count);

        // A refresh with nothing new leaves it hidden; a message brings it back and clears the mark.
        _session.RequestRefresh();
        await Task.Delay(400);
        Assert.True(_session.Conversations.Single(c => c.Id == maya.Id).Hidden);
        _demo.Receive(maya.Id, "Still on for Saturday?");
        await Until(() => _session.Conversations.Single(c => c.Id == maya.Id).Hidden ? null : "back");
        Assert.DoesNotContain(maya.Id, store.Load().Hidden.Keys);
        Assert.True(_session.Conversations.Single(c => c.Id == group.Id).Hidden);

        _session.SetHidden(_session.Conversations.Single(c => c.Id == group.Id), false);
        Assert.False(_session.Conversations.Single(c => c.Id == group.Id).Hidden);
        Assert.Empty(store.Load().Hidden);
    }

    [Fact]
    public async Task Text_rides_stdin_never_argv_and_the_push_channel_brings_it_back()
    {
        var maya = (await StartedAsync())[0];
        var refreshed = new TaskCompletionSource();
        _session.Refreshed += () => refreshed.TrySetResult();
        await _session.Bridge.SendTextAsync(ConversationBuilder.TargetFor(maya, "iMessage"), "it's a test -- with \"quotes\"");

        var (args, stdin) = Assert.Single(_demo.Sent);
        Assert.Equal(["--to", maya.Id, "--yes", "--text-stdin", "--keep-dashes"], args);
        Assert.Equal("it's a test -- with \"quotes\"", Encoding.UTF8.GetString(stdin));
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var list = await Until(() => _session.Conversations[0].LastFromMe ? _session.Conversations : null);
        Assert.Equal("it's a test -- with \"quotes\"", list[0].Preview);
    }

    [Fact]
    public async Task A_file_goes_with_its_exact_length_and_the_caption_ahead_of_it()
    {
        var maya = (await StartedAsync())[0];
        byte[] file = [1, 2, 3, 4, 5];
        await _session.Bridge.SendFileAsync(ConversationBuilder.TargetFor(maya, "iMessage"), "a b.png", file, "héllo");
        var (args, stdin) = Assert.Single(_demo.Sent);
        Assert.Equal(["--to", maya.Id, "--file-stdin", "--name", "a b.png", "--yes", "--file-bytes", "5", "--keep-dashes", "--text-stdin-bytes", "6"], args);
        Assert.Equal([.. Encoding.UTF8.GetBytes("héllo"), .. file], stdin);
    }

    [Fact]
    public async Task A_new_inbound_message_is_announced_once_and_old_ones_never()
    {
        _demo.AutoReply = true;
        var notices = new List<InboundNotice>();
        _session.NewInbound += n => { lock (notices) notices.AddRange(n); };
        var maya = (await StartedAsync())[0];
        Assert.Empty(notices);                                  // what was already there is not news
        await _session.Bridge.SendTextAsync(ConversationBuilder.TargetFor(maya, "iMessage"), "ping");
        var seen = await Until(() => { lock (notices) return notices.Count > 0 ? notices.ToList() : null; });
        var notice = Assert.Single(seen);
        Assert.Equal(("Maya Okafor", maya.Id, false), (notice.Title, notice.ConversationId, notice.IsGroup));
        await Task.Delay(400);
        lock (notices) Assert.Single(notices);
    }

    [Fact]
    public async Task An_unreachable_mac_is_reported_and_recovered_from()
    {
        _demo.Offline = true;
        _session.Start();
        var offline = await Until(() => _session.Status.State == LinkState.Offline ? _session.Status : null);
        Assert.Contains("demo-mac", offline.Detail);
        _demo.Offline = false;
        _session.RetryNow();
        await Until(() => _session.Status.State == LinkState.Online ? _session.Status : null);
        Assert.NotEmpty(_session.Conversations);
    }

    [Fact]
    public async Task Photos_are_fetched_once_and_a_strangers_file_name_cannot_leave_the_cache()
    {
        await StartedAsync();
        var cache = new MediaCache(_session.Bridge, Path.Combine(_dir, "cache"));
        var first = await cache.AvatarAsync("+15555550101", group: false);
        Assert.True(File.Exists(first));
        Assert.Null(await cache.AvatarAsync("+15555550104", group: false));       // no photo on the Mac
        var preview = await cache.PreviewAsync(new Wire.WireAttachment { Id = "7001", Name = "IMG_4410.HEIC", Mime = "image/heic" });
        Assert.EndsWith(".jpg", preview);
        Assert.Equal("evil.exe", MediaCache.SafeName(@"..\..\Startup\evil.exe"));
        Assert.Equal("_CON.txt", MediaCache.SafeName("CON.txt"));
        Assert.False(MediaCache.IsSafeToOpen(@"C:\x\invoice.pdf.exe"));
        Assert.True(MediaCache.IsSafeToOpen(@"C:\x\invoice.pdf"));
    }
}
