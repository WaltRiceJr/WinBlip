using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace WinBlip.Core.Bridge;

public sealed record SshOptions
{
    public string Host { get; init; } = "";
    public int Port { get; init; } = 22;
    public string User { get; init; } = "";
    public string KeyPath { get; init; } = "";
    /// <summary>SHA256 fingerprint pinned on first connect; empty means "trust and remember".</summary>
    public string HostKeyFingerprint { get; init; } = "";
    /// <summary>Where the tools live on the Mac, for a key that is not confined to blip-dispatch.</summary>
    public string RemoteBin { get; init; } = "$HOME/.blip/bin";
    public string RemotePython { get; init; } = "python3";
}

/// <summary>
/// One SSH connection, many channels. Windows' ssh.exe has no ControlMaster, so a
/// process per call would pay a full handshake every time; a library connection is the
/// same trick Blip uses on Linux (one multiplexed socket), held in-process.
/// </summary>
public sealed class SshTransport(SshOptions options) : ITransport
{
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    // sshd's default MaxSessions is 10 per connection; stay well under it and leave
    // room for the two long-lived channels (watch, serve).
    private readonly SemaphoreSlim _channels = new(5, 5);
    private SshClient? _client;
    private bool? _confined;

    /// <summary>Raised with the SHA256 fingerprint the first time a host key is trusted.</summary>
    public event Action<string>? HostKeyLearned;

    public async Task ConnectAsync(CancellationToken ct)
    {
        await EnsureConnectedAsync(ct).ConfigureAwait(false);
    }

    private async Task<SshClient> EnsureConnectedAsync(CancellationToken ct)
    {
        var existing = _client;
        if (existing is { IsConnected: true }) return existing;

        await _connectLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is { IsConnected: true }) return _client;
            DisposeClient();

            if (string.IsNullOrWhiteSpace(options.Host) || string.IsNullOrWhiteSpace(options.User))
                throw new BridgeOfflineException("No Mac configured yet. Open Settings and enter its address and user name.");
            if (!File.Exists(options.KeyPath))
                throw new BridgeOfflineException($"SSH key not found: {options.KeyPath}");

            PrivateKeyFile key;
            try { key = new PrivateKeyFile(options.KeyPath); }
            catch (Exception e) { throw new BridgeOfflineException($"Cannot read SSH key {options.KeyPath}: {e.Message}", e); }

            var info = new ConnectionInfo(options.Host, options.Port, options.User,
                new PrivateKeyAuthenticationMethod(options.User, key))
            {
                Timeout = TimeSpan.FromSeconds(8),
                Encoding = Encoding.UTF8,
            };
            var client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(15) };
            string? mismatch = null;
            client.HostKeyReceived += (_, e) =>
            {
                var seen = e.FingerPrintSHA256;
                if (string.IsNullOrEmpty(options.HostKeyFingerprint))
                {
                    e.CanTrust = true;
                    HostKeyLearned?.Invoke(seen);
                }
                else if (string.Equals(options.HostKeyFingerprint, seen, StringComparison.Ordinal))
                {
                    e.CanTrust = true;
                }
                else
                {
                    e.CanTrust = false;
                    mismatch = seen;
                }
            };
            try
            {
                await client.ConnectAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { client.Dispose(); throw; }
            catch (Exception e)
            {
                client.Dispose();
                if (mismatch is not null)
                    throw new BridgeOfflineException(
                        $"The Mac's host key changed (now SHA256:{mismatch}). If you reinstalled or replaced the Mac, " +
                        "clear the saved host key in Settings; otherwise something is in the way of the connection.", e);
                throw new BridgeOfflineException(Describe(e), e);
            }
            _client = client;
            _confined = null;
            return client;
        }
        finally { _connectLock.Release(); }
    }

    private string Describe(Exception e) => e switch
    {
        SshAuthenticationException => $"The Mac refused the key ({e.Message}). Run the setup script to enrol it.",
        SocketException or SshOperationTimeoutException or TimeoutException => $"Cannot reach {options.Host} ({e.Message}).",
        SshConnectionException => $"Connection to {options.Host} dropped ({e.Message}).",
        _ => $"{options.Host}: {e.Message}",
    };

    /// <summary>
    /// The dedicated key is confined on the Mac to blip-dispatch, which answers "ping"
    /// with "pong" and takes bare tool names. A general key gets a shell, where the
    /// tools have to be addressed by path. Ask once which world this is.
    /// </summary>
    private async Task<bool> IsConfinedAsync(SshClient client, CancellationToken ct)
    {
        if (_confined is { } known) return known;
        using var cmd = client.CreateCommand("ping");
        cmd.CommandTimeout = TimeSpan.FromSeconds(10);
        try { await cmd.ExecuteAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { throw new BridgeOfflineException(Describe(e), e); }
        var confined = cmd.Result.Trim() == "pong";
        _confined = confined;
        return confined;
    }

    private async Task<string> CommandLineAsync(SshClient client, string tool, IReadOnlyList<string> args, CancellationToken ct)
    {
        var bare = ShellQuote.Join(tool, args);
        if (await IsConfinedAsync(client, ct).ConfigureAwait(false)) return bare;
        return $"PATH=/opt/homebrew/bin:/usr/local/bin:$PATH {options.RemotePython} {options.RemoteBin}/{bare}";
    }

    public async Task<ExecResult> ExecAsync(string tool, IReadOnlyList<string> args, ReadOnlyMemory<byte> stdin = default,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        var result = await RunAsync(tool, args, stdin, buffer, timeout, ct).ConfigureAwait(false);
        return result with { Stdout = buffer.ToArray() };
    }

    public Task<ExecResult> ExecToStreamAsync(string tool, IReadOnlyList<string> args, Stream destination,
        TimeSpan? timeout = null, CancellationToken ct = default) =>
        RunAsync(tool, args, default, destination, timeout, ct);

    private async Task<ExecResult> RunAsync(string tool, IReadOnlyList<string> args, ReadOnlyMemory<byte> stdin,
        Stream destination, TimeSpan? timeout, CancellationToken ct)
    {
        var client = await EnsureConnectedAsync(ct).ConfigureAwait(false);
        var line = await CommandLineAsync(client, tool, args, ct).ConfigureAwait(false);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));

        await _channels.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            using var cmd = client.CreateCommand(line);
            var run = cmd.ExecuteAsync(deadline.Token);
            // stdout is drained while the command runs: an attachment can be tens of
            // megabytes and must not sit in the library's pipe waiting for the exit.
            var pump = cmd.OutputStream.CopyToAsync(destination, 81920, deadline.Token);
            using (var input = cmd.CreateInputStream())
            {
                if (!stdin.IsEmpty)
                    await input.WriteAsync(stdin, deadline.Token).ConfigureAwait(false);
            }   // disposing sends EOF, which is what `--text-stdin` reads to
            await run.ConfigureAwait(false);
            await pump.ConfigureAwait(false);
            return new ExecResult(cmd.ExitStatus ?? -1, [], cmd.Error ?? "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BridgeOfflineException($"{tool} timed out. Is the Mac asleep?");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is SshException or SocketException or IOException or ObjectDisposedException)
        {
            DropIfDead();
            throw new BridgeOfflineException(Describe(e), e);
        }
        finally { _channels.Release(); }
    }

    public async Task<IStreamSession> OpenStreamAsync(string tool, IReadOnlyList<string> args, CancellationToken ct = default)
    {
        var client = await EnsureConnectedAsync(ct).ConfigureAwait(false);
        var line = await CommandLineAsync(client, tool, args, ct).ConfigureAwait(false);
        try
        {
            var cmd = client.CreateCommand(line);
            var run = cmd.ExecuteAsync(CancellationToken.None);
            return new SshStreamSession(cmd, run);
        }
        catch (Exception e) when (e is SshException or SocketException or IOException or ObjectDisposedException)
        {
            DropIfDead();
            throw new BridgeOfflineException(Describe(e), e);
        }
    }

    private void DropIfDead()
    {
        if (_client is { IsConnected: false }) DisposeClient();
    }

    private void DisposeClient()
    {
        var c = _client;
        _client = null;
        _confined = null;
        if (c is null) return;
        try { c.Dispose(); } catch { /* already gone */ }
    }

    public ValueTask DisposeAsync()
    {
        DisposeClient();
        return ValueTask.CompletedTask;
    }

    private sealed class SshStreamSession(SshCommand cmd, Task run) : IStreamSession
    {
        private int _disposed;
        public Stream Input { get; } = cmd.CreateInputStream();
        public Stream Output => cmd.OutputStream;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            // Closing the channel is what ends the tool on the Mac: `imsg watch` blocks
            // by design and exits only when its stdout goes away.
            try { Input.Dispose(); } catch { }
            try { cmd.CancelAsync(forceKill: true, millisecondsTimeout: 1500); } catch { }
            try { await run.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            try { cmd.Dispose(); } catch { }
        }
    }
}
