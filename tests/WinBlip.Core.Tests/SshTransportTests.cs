using System.Diagnostics;
using System.Text;
using WinBlip.Core.Bridge;

namespace WinBlip.Core.Tests;

/// <summary>
/// <see cref="SshTransport"/> over the real SSH protocol, against tests/fixtures/fake_sshd.py
/// (which runs the real bridge tools behind a forced command). Skipped unless
/// WINBLIP_TEST_SSH is "host|port|user|keypath".
/// </summary>
public sealed class SshFactAttribute : FactAttribute
{
    public SshFactAttribute()
    {
        if (SshTransportTests.Options is null) Skip = "set WINBLIP_TEST_SSH=host|port|user|keypath with fake_sshd.py running";
    }
}

public class SshTransportTests
{
    internal static SshOptions? Options
    {
        get
        {
            var parts = (Environment.GetEnvironmentVariable("WINBLIP_TEST_SSH") ?? "").Split('|');
            return parts.Length == 4 ? new SshOptions { Host = parts[0], Port = int.Parse(parts[1]), User = parts[2], KeyPath = parts[3] } : null;
        }
    }

    [SshFact]
    public async Task One_connection_carries_queries_streams_and_bytes_and_learns_the_host_key()
    {
        string? fingerprint = null;
        var ssh = new SshTransport(Options!);
        ssh.HostKeyLearned += f => fingerprint = f;
        await using var bridge = new BridgeClient(ssh);
        await bridge.ConnectAsync(default);
        Assert.False(string.IsNullOrEmpty(fingerprint));

        // Parallel queries share the connection (and the two serve channels on it).
        var chats = bridge.ChatsAsync();
        var read = bridge.ReadStateAsync();
        var thread = bridge.ThreadAsync("+15555550111", 80);
        await Task.WhenAll(chats, read, thread);
        Assert.Equal(3, chats.Result.Count);
        Assert.Equal("Unread one 😀", thread.Result[^2].Text);
        Assert.Equal(2, read.Result.Chats.Single(c => c.Chat == "+15555550111").Unread);

        using var photo = new MemoryStream();
        await bridge.FetchAttachmentAsync("9001", photo);
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], photo.ToArray().Take(4));

        var timer = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++) await bridge.RecentAsync(5);
        Assert.True(timer.ElapsedMilliseconds < 4000, $"20 queries on a held channel took {timer.ElapsedMilliseconds} ms");
    }

    [SshFact]
    public async Task Exit_codes_stderr_and_stdin_cross_intact()
    {
        await using var ssh = new SshTransport(Options!);
        var pong = await ssh.ExecAsync("ping", []);
        Assert.Equal((0, "pong"), (pong.ExitCode, Encoding.UTF8.GetString(pong.Stdout).Trim()));

        var refused = await ssh.ExecAsync("rm", ["-rf", "/"]);
        Assert.Equal(64, refused.ExitCode);
        Assert.Contains("not a Blip tool", refused.Stderr);

        // `search --stdin` reads the query from stdin to EOF: proves stdin arrives and is closed.
        var found = await ssh.ExecAsync("imsg", ["--json", "search", "--stdin"], Encoding.UTF8.GetBytes("Unread one 😀"));
        Assert.True(found.Ok, found.Stderr);
        Assert.Contains("\"id\": 106", Encoding.UTF8.GetString(found.Stdout));
    }

    [SshFact]
    public async Task The_push_channel_pings_and_closing_it_ends_the_watcher()
    {
        await using var bridge = new BridgeClient(new SshTransport(Options!));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ready = new TaskCompletionSource();
        var changed = new TaskCompletionSource();
        var watch = bridge.WatchAsync(() => ready.TrySetResult(), () => changed.TrySetResult(), stop.Token);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
        using (var touch = Process.Start(RealBridge.Wsl("touch", $"{RealBridge.Home}/Library/Messages/chat.db"))!) await touch.WaitForExitAsync();
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch);
    }

    [SshFact]
    public async Task A_changed_host_key_and_a_wrong_key_are_refused_with_a_reason()
    {
        var pinned = new SshTransport(Options! with { HostKeyFingerprint = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" });
        var changed = await Assert.ThrowsAsync<BridgeOfflineException>(() => pinned.ConnectAsync(default));
        Assert.Contains("host key changed", changed.Message);

        var missing = new SshTransport(Options! with { KeyPath = Path.Combine(Path.GetTempPath(), "no-such-key") });
        Assert.Contains("SSH key not found", (await Assert.ThrowsAsync<BridgeOfflineException>(() => missing.ConnectAsync(default))).Message);

        var nobody = new SshTransport(Options! with { Port = 1 });
        await Assert.ThrowsAsync<BridgeOfflineException>(() => nobody.ConnectAsync(default));
    }
}
