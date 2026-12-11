using System.Text;
using System.Text.Json;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Bridge;

/// <summary>
/// One <c>imsg serve</c> process held open on the Mac. A one-shot query pays ~90 ms of
/// Python start and chat.db open before it reads a row; on this channel that is paid
/// once. Newline-delimited request, length-framed reply:
/// <code>
///   -> {"argv":["--json","recent","150"]}
///   <- {"status":0,"len":N}\n  then exactly N bytes
/// </code>
/// One request at a time; the pool in <see cref="BridgeClient"/> holds several.
/// </summary>
internal sealed class ServeChannel : IAsyncDisposable
{
    private readonly IStreamSession _session;
    private readonly byte[] _buf = new byte[65536];
    private int _pos, _len;
    public bool Broken { get; private set; }

    private ServeChannel(IStreamSession session) => _session = session;

    public static async Task<ServeChannel> OpenAsync(ITransport transport, CancellationToken ct)
    {
        var session = await transport.OpenStreamAsync("imsg", ["serve"], ct).ConfigureAwait(false);
        var channel = new ServeChannel(session);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            var hello = await channel.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            if (hello != "ready") throw new IOException($"imsg serve did not start (got '{Clip(hello)}')");
            return channel;
        }
        catch
        {
            await channel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<(int Status, byte[] Payload)> RequestAsync(IReadOnlyList<string> argv, string? stdin, TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            var req = JsonSerializer.SerializeToUtf8Bytes(new ServeRequest(argv, stdin), WireJson.Options);
            var line = new byte[req.Length + 1];
            req.CopyTo(line, 0);
            line[^1] = (byte)'\n';
            await _session.Input.WriteAsync(line, deadline.Token).ConfigureAwait(false);
            await _session.Input.FlushAsync(deadline.Token).ConfigureAwait(false);

            var header = await ReadLineAsync(deadline.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(header);
            var status = doc.RootElement.GetProperty("status").GetInt32();
            var n = doc.RootElement.GetProperty("len").GetInt32();
            if (n < 0 || n > 256 << 20) throw new IOException("imsg serve sent an impossible length");
            var payload = new byte[n];
            await ReadExactAsync(payload, deadline.Token).ConfigureAwait(false);
            return (status, payload);
        }
        catch
        {
            // A reply cut short leaves the framing unknowable: never reuse the channel.
            Broken = true;
            throw;
        }
    }

    private async Task FillAsync(CancellationToken ct)
    {
        // Blocking reads are run on the pool: the SSH library's pipe has no true async read,
        // and a cancelled wait must not leave this method parked on a dead link.
        var read = Task.Run(() => _session.Output.Read(_buf, 0, _buf.Length), CancellationToken.None);
        var n = await read.WaitAsync(ct).ConfigureAwait(false);
        if (n <= 0) throw new EndOfStreamException("imsg serve closed");
        _pos = 0;
        _len = n;
    }

    private async Task<string> ReadLineAsync(CancellationToken ct)
    {
        using var line = new MemoryStream();
        while (true)
        {
            if (_pos >= _len) await FillAsync(ct).ConfigureAwait(false);
            var idx = Array.IndexOf(_buf, (byte)'\n', _pos, _len - _pos);
            if (idx >= 0)
            {
                line.Write(_buf, _pos, idx - _pos);
                _pos = idx + 1;
                return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length).TrimEnd('\r');
            }
            line.Write(_buf, _pos, _len - _pos);
            _pos = _len;
            if (line.Length > 1 << 16) throw new IOException("imsg serve sent an unterminated header");
        }
    }

    private async Task ReadExactAsync(byte[] dest, CancellationToken ct)
    {
        var done = 0;
        while (done < dest.Length)
        {
            if (_pos >= _len) await FillAsync(ct).ConfigureAwait(false);
            var take = Math.Min(_len - _pos, dest.Length - done);
            Buffer.BlockCopy(_buf, _pos, dest, done, take);
            _pos += take;
            done += take;
        }
    }

    private static string Clip(string s) => s.Length > 80 ? s[..80] + "…" : s;

    public ValueTask DisposeAsync()
    {
        Broken = true;
        return _session.DisposeAsync();
    }

    private sealed record ServeRequest(IReadOnlyList<string> Argv, string? Stdin);
}
