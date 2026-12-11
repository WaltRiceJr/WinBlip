using System.ComponentModel;
using System.Diagnostics;

namespace WinBlip.Core.Bridge;

/// <summary>
/// A process per call. Slower than <see cref="SshTransport"/> (Windows' ssh.exe cannot
/// multiplex, so each call is a fresh handshake) but it honours everything in
/// ~/.ssh/config: ProxyJump, an agent, a hardware key. Also what the tests use to run
/// the real bridge tools locally.
/// </summary>
public sealed class ProcessTransport(Func<string, IReadOnlyList<string>, ProcessStartInfo> startInfoFor) : ITransport
{
    /// <summary>The system <c>ssh</c>, pointed at the Mac with Blip's dedicated key.</summary>
    public static ProcessTransport SystemSsh(SshOptions o) => new((tool, args) =>
    {
        var psi = new ProcessStartInfo("ssh");
        if (File.Exists(o.KeyPath))
        {
            psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(o.KeyPath);
            // An agent-held key would win over -i and land in a full shell instead of
            // the forced command the dedicated key is confined to.
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("IdentitiesOnly=yes");
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("IdentityAgent=none");
        }
        foreach (var opt in new[] { "BatchMode=yes", "ConnectTimeout=6", "ServerAliveInterval=10", "ServerAliveCountMax=2" })
        {
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add(opt);
        }
        if (o.Port != 22) { psi.ArgumentList.Add("-p"); psi.ArgumentList.Add(o.Port.ToString()); }
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(string.IsNullOrEmpty(o.User) ? o.Host : $"{o.User}@{o.Host}");
        psi.ArgumentList.Add(ShellQuote.Join(tool, args));
        return psi;
    });

    public async Task ConnectAsync(CancellationToken ct)
    {
        var r = await ExecAsync("ping", [], default, TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
        if (r.ExitCode == 255) throw new BridgeOfflineException(r.ErrorLine("ssh failed"));
    }

    private Process Start(string tool, IReadOnlyList<string> args)
    {
        var psi = startInfoFor(tool, args);
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.StandardErrorEncoding = System.Text.Encoding.UTF8;
        try
        {
            return Process.Start(psi) ?? throw new BridgeOfflineException($"could not start {psi.FileName}");
        }
        catch (Win32Exception e)
        {
            throw new BridgeOfflineException($"could not start {psi.FileName}: {e.Message}", e);
        }
    }

    public async Task<ExecResult> ExecAsync(string tool, IReadOnlyList<string> args, ReadOnlyMemory<byte> stdin = default,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        var r = await RunAsync(tool, args, stdin, buffer, timeout, ct).ConfigureAwait(false);
        return r with { Stdout = buffer.ToArray() };
    }

    public Task<ExecResult> ExecToStreamAsync(string tool, IReadOnlyList<string> args, Stream destination,
        TimeSpan? timeout = null, CancellationToken ct = default) =>
        RunAsync(tool, args, default, destination, timeout, ct);

    private async Task<ExecResult> RunAsync(string tool, IReadOnlyList<string> args, ReadOnlyMemory<byte> stdin,
        Stream destination, TimeSpan? timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        using var p = Start(tool, args);
        try
        {
            var err = p.StandardError.ReadToEndAsync(deadline.Token);
            var pump = p.StandardOutput.BaseStream.CopyToAsync(destination, 81920, deadline.Token);
            try
            {
                if (!stdin.IsEmpty)
                    await p.StandardInput.BaseStream.WriteAsync(stdin, deadline.Token).ConfigureAwait(false);
                p.StandardInput.Close();
            }
            catch (IOException) { /* the tool exited without reading; its exit code says why */ }
            await pump.ConfigureAwait(false);
            await p.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            var stderr = await err.ConfigureAwait(false);
            // 255 is ssh's own "could not get there"; 69 is what Blip's shim calls it.
            if (p.ExitCode is 255 or 69)
                throw new BridgeOfflineException(new ExecResult(p.ExitCode, [], stderr).ErrorLine("Mac unreachable"));
            return new ExecResult(p.ExitCode, [], stderr);
        }
        catch (OperationCanceledException)
        {
            Kill(p);
            if (ct.IsCancellationRequested) throw;
            throw new BridgeOfflineException($"{tool} timed out. Is the Mac asleep?");
        }
    }

    public Task<IStreamSession> OpenStreamAsync(string tool, IReadOnlyList<string> args, CancellationToken ct = default) =>
        Task.FromResult<IStreamSession>(new ProcessSession(Start(tool, args)));

    private static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class ProcessSession(Process p) : IStreamSession
    {
        public Stream Input => p.StandardInput.BaseStream;
        public Stream Output => p.StandardOutput.BaseStream;

        public ValueTask DisposeAsync()
        {
            try { p.StandardInput.Close(); } catch { }
            Kill(p);
            p.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
