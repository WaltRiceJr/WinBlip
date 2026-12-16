using System.Diagnostics;
using WinBlip.Core.Bridge;
using WinBlip.Core.Model;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Tests;

/// <summary>
/// The client against Blip's REAL Mac tools (imsg, blip-dispatch), run under WSL against
/// an invented chat.db. This is what catches a wire-format drift the demo cannot.
/// Skipped unless tests/real-bridge.ps1 has prepared the fixture and set the variables.
/// </summary>
public sealed class RealBridgeFactAttribute : FactAttribute
{
    public RealBridgeFactAttribute()
    {
        if (RealBridge.BridgeDir is null) Skip = "set WINBLIP_BRIDGE_WSL (run tests/real-bridge.ps1) to test against the real bridge tools";
    }
}

internal static class RealBridge
{
    public static string? BridgeDir => Environment.GetEnvironmentVariable("WINBLIP_BRIDGE_WSL") is { Length: > 0 } v ? v.TrimEnd('/') : null;
    public static string Home => Environment.GetEnvironmentVariable("WINBLIP_FIXTURE_HOME") is { Length: > 0 } v ? v : "/tmp/winblip-it";
    public static string Distro => Environment.GetEnvironmentVariable("WINBLIP_WSL_DISTRO") is { Length: > 0 } v ? v : "Ubuntu";

    public static ProcessStartInfo Wsl(params string[] command)
    {
        var psi = new ProcessStartInfo("wsl.exe");
        psi.ArgumentList.Add("-d"); psi.ArgumentList.Add(Distro);
        psi.ArgumentList.Add("-e");
        foreach (var c in command) psi.ArgumentList.Add(c);
        return psi;
    }

    /// <summary>Exactly what sshd does with the confined key: the request arrives in SSH_ORIGINAL_COMMAND and blip-dispatch runs it.</summary>
    public static CountingTransport Transport() => new(new ProcessTransport((tool, args) =>
        Wsl("env", $"HOME={Home}", $"SSH_ORIGINAL_COMMAND={ShellQuote.Join(tool, args)}", "python3", $"{BridgeDir}/blip-dispatch")));
}

/// <summary>Counts what goes over the wire, to prove queries ride the serve channel.</summary>
internal sealed class CountingTransport(ITransport inner) : ITransport
{
    public int Execs, Streams;
    public Task ConnectAsync(CancellationToken ct) => inner.ConnectAsync(ct);
    public Task<ExecResult> ExecAsync(string tool, IReadOnlyList<string> args, ReadOnlyMemory<byte> stdin = default, TimeSpan? timeout = null, CancellationToken ct = default)
    { Interlocked.Increment(ref Execs); return inner.ExecAsync(tool, args, stdin, timeout, ct); }
    public Task<ExecResult> ExecToStreamAsync(string tool, IReadOnlyList<string> args, Stream destination, TimeSpan? timeout = null, CancellationToken ct = default)
    { Interlocked.Increment(ref Execs); return inner.ExecToStreamAsync(tool, args, destination, timeout, ct); }
    public Task<IStreamSession> OpenStreamAsync(string tool, IReadOnlyList<string> args, CancellationToken ct = default)
    { Interlocked.Increment(ref Streams); return inner.OpenStreamAsync(tool, args, ct); }
    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

public class RealBridgeTests
{
    private const string Alice = "+15555550111", Bob = "+15555550112", Group = "chat900000000000000001";

    [RealBridgeFact]
    public async Task Contact_directory_and_review_work_with_empty_fixture()
    {
        await using var bridge = new BridgeClient(RealBridge.Transport());
        var client = bridge.Contacts;
        Assert.Empty(await client.DirectoryAsync(default));
        Assert.Empty(await client.SourcesAsync(default));
        Assert.Empty((await client.MatchesAsync(Alice, default)).Candidates);
        Assert.Equal(2, (await client.AuditAsync([Alice, Bob], default)).NoMatchCount);
    }

    [RealBridgeFact]
    public async Task The_dispatcher_answers_and_refuses_what_is_not_a_bridge_tool()
    {
        await using var t = RealBridge.Transport();
        await t.ConnectAsync(default);
        var refused = await t.ExecAsync("sh", ["-c", "id"]);
        Assert.Equal(64, refused.ExitCode);
        Assert.Contains("not a Blip tool", refused.Stderr);
    }

    [RealBridgeFact]
    public async Task Message_search_reads_its_query_from_stdin_and_respects_chat_scope()
    {
        await using var bridge = new BridgeClient(RealBridge.Transport());
        Assert.Equal(Alice, Assert.Single(await bridge.SearchAsync("Unread two")).Chat);
        Assert.Empty(await bridge.SearchAsync("Unread two", Group));
        Assert.Equal(107, Assert.Single(await bridge.SearchAsync("Unread two", Alice)).Id);
    }

    [RealBridgeFact]
    public async Task The_inbox_reads_as_messages_shows_it()
    {
        await using var bridge = new BridgeClient(RealBridge.Transport());
        var chats = await bridge.ChatsAsync();
        var groups = await bridge.GroupsAsync();
        var read = await bridge.ReadStateAsync();
        var list = ConversationBuilder.Build(chats, groups, read, new Dictionary<string, string>(), new Dictionary<string, string>());

        Assert.Equal([Alice, Group, Bob], list.Select(c => c.Id));
        var alice = list[0];
        Assert.Equal(("(555) 555-0111", 2, false, "Unread two"), (alice.Title, alice.Unread, alice.IsGroup, alice.Preview));
        var group = list[1];
        Assert.Equal(("Fixture Group", true, $"iMessage;+;{Group}"), (group.Title, group.IsGroup, group.Guid));
        Assert.Equal([Alice, "carol@example.com"], group.Participants);
        Assert.Equal(("SMS", 0), (list[2].Service, list[2].Unread));
    }

    [RealBridgeFact]
    public async Task A_thread_arrives_with_its_tapbacks_replies_receipts_and_attachments_folded_in()
    {
        await using var bridge = new BridgeClient(RealBridge.Transport());
        var rows = await bridge.ThreadAsync(Alice, 80);
        Assert.Equal([101, 102, 104, 105, 106, 107], rows.Select(m => m.Id));        // 103 is the tapback, folded away

        var ours = rows[1];
        Assert.True(ours.FromMe);
        Assert.True(ours.Delivered);
        Assert.NotNull(TextUtil.ParseTs(ours.ReadAt));
        var tapback = Assert.Single(ours.Tapbacks!);
        Assert.Equal(("❤️", false), (tapback.Emoji, tapback.FromMe));

        Assert.Equal("I did. It's all invented.", rows[2].ReplyTo!.Text);
        var photo = Assert.Single(rows[3].Attachments!);
        Assert.Equal(("9001", "IMG_0001.png", "image/png"), (photo.Id, photo.Name, photo.Mime));
        Assert.Equal("Unread one 😀", rows[4].Text);
        Assert.False(rows[5].Read);

        var conversation = new Conversation { Id = Alice, Title = "Alice" };
        var items = ThreadLayout.Build(rows, conversation, [], DateTime.Now).Where(i => !i.IsDivider).ToList();
        Assert.Equal(1, items.Count(i => i.Caption.StartsWith("Read ")));
        Assert.Equal("", items[3].Text);                                               // the photo's placeholder character is not text
        Assert.Equal("iMessage", ThreadLayout.SendServiceFor(rows, Alice));
    }

    [RealBridgeFact]
    public async Task Announcements_stay_out_and_a_failed_green_send_is_flagged()
    {
        await using var bridge = new BridgeClient(RealBridge.Transport());
        var group = await bridge.ThreadAsync(Group, 80);
        Assert.Equal([301, 302, 303], group.Select(m => m.Id));                        // 304 is a rename row
        Assert.Equal("carol@example.com", group[1].Handle);

        var bob = await bridge.ThreadAsync(Bob, 80);
        Assert.True(ThreadLayout.SendFailed(bob[^1]));
        Assert.Equal("SMS", ThreadLayout.SendServiceFor(bob, Bob));
        Assert.Empty(await bridge.ThreadAsync("no'such \"chat\"", 5));                 // quoting survives the dispatcher's shlex
    }

    [RealBridgeFact]
    public async Task Queries_ride_the_held_serve_channels_not_a_process_each()
    {
        var transport = RealBridge.Transport();
        await using var bridge = new BridgeClient(transport);
        await Task.WhenAll(bridge.ChatsAsync(), bridge.RecentAsync(20), bridge.ReadStateAsync());
        for (var i = 0; i < 5; i++) await bridge.RecentAsync(5);
        Assert.Equal(0, transport.Execs);
        Assert.InRange(transport.Streams, 1, 2);
    }

    [RealBridgeFact]
    public async Task An_attachment_streams_byte_for_byte_and_a_missing_one_says_why()
    {
        await using var bridge = new BridgeClient(RealBridge.Transport());
        using var bytes = new MemoryStream();
        await bridge.FetchAttachmentAsync("9001", bytes);
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], bytes.ToArray().Take(4));
        var e = await Assert.ThrowsAsync<BridgeToolException>(() => bridge.FetchAttachmentAsync("424242", new MemoryStream()));
        Assert.Contains("no such visible attachment", e.Message);
        Assert.Null(await bridge.AvatarAsync(Alice));                                  // no Contacts on the fixture
    }

    [RealBridgeFact]
    public async Task The_watcher_pings_when_the_database_changes()
    {
        await using var bridge = new BridgeClient(RealBridge.Transport());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ready = new TaskCompletionSource();
        var changed = new TaskCompletionSource();
        var watch = bridge.WatchAsync(() => ready.TrySetResult(), () => changed.TrySetResult(), stop.Token);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
        using (var touch = Process.Start(RealBridge.Wsl("touch", $"{RealBridge.Home}/Library/Messages/chat.db"))!) await touch.WaitForExitAsync();
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);
    }
}
