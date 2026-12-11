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
