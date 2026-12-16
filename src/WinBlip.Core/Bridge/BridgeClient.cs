using System.Text;
using System.Text.Json;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Bridge;

/// <summary>Where a send goes: a DM by handle, or a group by its AppleScript chat GUID.</summary>
public sealed record SendTarget(string? Handle, string? ChatGuid, string Service = "iMessage")
{
    public IEnumerable<string> Args()
    {
        if (!string.IsNullOrEmpty(ChatGuid)) return ["--chat-id", ChatGuid];
        // Green-bubble threads go out on their own service; AppleScript does not fall
        // back the way the Messages window does, the send just dies.
        return Service is "SMS" or "RCS" ? ["--to", Handle ?? "", "--service", Service] : ["--to", Handle ?? ""];
    }
}

public sealed record BridgeFilters(bool HideSpam = false, bool HideUnknown = false);

/// <summary>The bridge tools as typed calls. Stateless apart from the pooled serve channels.</summary>
public sealed class BridgeClient(ITransport transport, Func<BridgeFilters>? filters = null) : IAsyncDisposable
{
    private const int ServeChannels = 2;
    private readonly SemaphoreSlim _serveSlots = new(ServeChannels, ServeChannels);
    private readonly Stack<ServeChannel> _idle = new();
    private readonly object _gate = new();
    private DateTime _serveRetryAt = DateTime.MinValue;
    private bool _disposed;

    public ITransport Transport => transport;
    public ContactClient Contacts { get; } = new(transport);

    public Task ConnectAsync(CancellationToken ct) => transport.ConnectAsync(ct);

    // ---------------------------------------------------------------- queries

    public Task<List<WireChat>> ChatsAsync(int limit = 300, CancellationToken ct = default) =>
        QueryAsync<List<WireChat>>(["--json", "chats", limit.ToString()], TimeSpan.FromSeconds(25), ct);

    public Task<List<WireGroup>> GroupsAsync(CancellationToken ct = default) =>
        QueryAsync<List<WireGroup>>(["--json", "groups"], TimeSpan.FromSeconds(25), ct);

    public Task<WireReadState> ReadStateAsync(CancellationToken ct = default) =>
        QueryAsync<WireReadState>(["--json", "read-state"], TimeSpan.FromSeconds(25), ct);

    public Task<List<WireMessage>> RecentAsync(int limit, CancellationToken ct = default) =>
        QueryAsync<List<WireMessage>>(["--json", "recent", limit.ToString()], TimeSpan.FromSeconds(25), ct);

    /// <summary>One conversation, oldest to newest, with tapbacks, attachments, replies and receipts folded in.</summary>
    public Task<List<WireMessage>> ThreadAsync(string chat, int limit, CancellationToken ct = default) =>
        QueryAsync<List<WireMessage>>(["--json", "--rich", "thread", "--chat", chat, limit.ToString()], TimeSpan.FromSeconds(30), ct);

    // Search owns stdin, so it cannot share the framed serve channel.
    public async Task<List<WireMessage>> SearchAsync(string query, string? chat = null, CancellationToken ct = default)
    {
        query = query.Trim();
        if (query.Length == 0) return [];
        List<string> args = [.. FilterFlags(), "--json", "search", "--stdin", "100"];
        if (!string.IsNullOrEmpty(chat)) args.AddRange(["--chat", chat]);
        var result = await transport.ExecAsync("imsg", args, Encoding.UTF8.GetBytes(query), TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
        if (!result.Ok) throw new BridgeToolException(result.ErrorLine("Message search failed"), result.ExitCode);
        return WireJson.Parse<List<WireMessage>>(result.Stdout)
            .Where(m => m.Tapback != true && m.Retracted != true && !string.IsNullOrEmpty(m.Chat)
                && m.Text?.Contains(query, StringComparison.OrdinalIgnoreCase) == true).ToList();
    }

    public async Task UnsendAsync(string guid, CancellationToken ct = default)
    {
        var result = await transport.ExecAsync("imsg-unsend", ["--guid", guid, "--yes"], default,
            TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
        if (!result.Ok) throw new BridgeToolException(result.ErrorLine("Undo Send failed"), result.ExitCode);
    }

    public async Task<List<WireContact>> FindContactsAsync(string query, CancellationToken ct = default)
    {
        var r = await transport.ExecAsync("contacts", ["--json", "find", query, "12"], default, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        if (!r.Ok || r.Stdout.Length == 0) return [];
        try { return WireJson.Parse<List<WireContact>>(r.Stdout); }
        catch (JsonException) { return []; }
    }

    private IEnumerable<string> FilterFlags()
    {
        var f = filters?.Invoke();
        if (f is null) yield break;
        if (f.HideSpam) yield return "--hide-spam";
        if (f.HideUnknown) yield return "--hide-unknown";
    }

    private async Task<T> QueryAsync<T>(string[] argv, TimeSpan timeout, CancellationToken ct)
    {
        string[] full = [.. FilterFlags(), .. argv];
        var payload = await TryServeAsync(full, timeout, ct).ConfigureAwait(false);
        if (payload is null)
        {
            var r = await transport.ExecAsync("imsg", full, default, timeout, ct).ConfigureAwait(false);
            if (!r.Ok) throw new BridgeToolException(r.ErrorLine("imsg failed"), r.ExitCode);
            payload = r.Stdout;
        }
        try { return WireJson.Parse<T>(payload); }
        catch (JsonException e) { throw new BridgeToolException($"bad JSON from imsg {argv[^2]}: {e.Message}", 0); }
    }

    /// <summary>Null means "take the one-shot path": the channel is unavailable, not that the query failed.</summary>
    private async Task<byte[]?> TryServeAsync(string[] argv, TimeSpan timeout, CancellationToken ct)
    {
        if (DateTime.UtcNow < _serveRetryAt) return null;
        await _serveSlots.WaitAsync(ct).ConfigureAwait(false);
        ServeChannel? channel = null;
        try
        {
            lock (_gate) { if (_idle.Count > 0) channel = _idle.Pop(); }
            if (channel is null)
            {
                try { channel = await ServeChannel.OpenAsync(transport, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (BridgeOfflineException) { throw; }
                catch (Exception)
                {
                    // An older bridge without `serve`, or a transport that cannot hold a
                    // stream open. One-shot works everywhere; look again in a while.
                    _serveRetryAt = DateTime.UtcNow.AddMinutes(5);
                    return null;
                }
            }
            (int status, byte[] payload) reply;
            try { reply = await channel.RequestAsync(argv, null, timeout, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                return null;     // a dead channel: this request goes one-shot, the next opens a fresh one
            }
            if (reply.status != 0)
                throw new BridgeToolException(LastLine(reply.payload, "imsg failed"), reply.status);
            return reply.payload;
        }
        finally
        {
            if (channel is not null)
            {
                bool keep;
                lock (_gate) { keep = !channel.Broken && !_disposed; if (keep) _idle.Push(channel); }
                if (!keep) await channel.DisposeAsync().ConfigureAwait(false);
            }
            _serveSlots.Release();
        }
    }

    private static string LastLine(byte[] payload, string fallback)
    {
        var lines = Encoding.UTF8.GetString(payload).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length > 0 ? lines[^1] : fallback;
    }

    /// <summary>Drop the held channels, e.g. after the link went away. They reopen on demand.</summary>
    public async Task ResetChannelsAsync()
    {
        ServeChannel[] dead;
        lock (_gate) { dead = [.. _idle]; _idle.Clear(); }
        foreach (var c in dead) await c.DisposeAsync().ConfigureAwait(false);
        _serveRetryAt = DateTime.MinValue;
    }

    // ---------------------------------------------------------------- push

    /// <summary>
    /// Hold <c>imsg watch</c> open. It prints a line whenever chat.db changes (an
    /// invalidation, never content) and "hb" every ~30 s. Returns when the stream ends;
    /// throws <see cref="BridgeOfflineException"/> when it goes silent.
    /// </summary>
    public async Task WatchAsync(Action onReady, Action onChange, CancellationToken ct)
    {
        await using var session = await transport.OpenStreamAsync("imsg", ["watch"], ct).ConfigureAwait(false);
        var buf = new byte[512];
        var line = new StringBuilder();
        while (!ct.IsCancellationRequested)
        {
            var read = Task.Run(() => session.Output.Read(buf, 0, buf.Length), CancellationToken.None);
            int n;
            try
            {
                // The watcher heartbeats every 30 s; 75 s of nothing is a half-open link.
                n = await read.WaitAsync(TimeSpan.FromSeconds(75), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new BridgeOfflineException("The push channel went silent.");
            }
            if (n <= 0) return;
            for (var i = 0; i < n; i++)
            {
                var c = (char)buf[i];
                if (c != '\n') { line.Append(c); continue; }
                var text = line.ToString().Trim();
                line.Clear();
                if (text == "ready") onReady();
                else if (text.Length > 0 && text != "hb") onChange();
            }
        }
        ct.ThrowIfCancellationRequested();
    }

    // ---------------------------------------------------------------- sending

    /// <summary>Send text. The body rides stdin, never argv: argv is readable by every process on both machines.</summary>
    public async Task SendTextAsync(SendTarget target, string text, CancellationToken ct = default)
    {
        string[] args = [.. target.Args(), "--yes", "--text-stdin", "--keep-dashes"];
        var r = await transport.ExecAsync("imsg-send", args, Encoding.UTF8.GetBytes(text), TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
        if (!r.Ok) throw new BridgeToolException(r.ErrorLine("send failed"), r.ExitCode);
    }

    /// <summary>Send one file, with an optional caption (which Messages delivers as a second message).</summary>
    public async Task SendFileAsync(SendTarget target, string fileName, ReadOnlyMemory<byte> data, string? caption, CancellationToken ct = default)
    {
        var cap = Encoding.UTF8.GetBytes((caption ?? "").Trim());
        var args = new List<string>(target.Args())
        {
            "--file-stdin", "--name", fileName, "--yes",
            "--file-bytes", data.Length.ToString(),      // the Mac refuses a short stream instead of sending a truncated file
            "--keep-dashes",
        };
        var stdin = new byte[cap.Length + data.Length];
        cap.CopyTo(stdin, 0);
        data.CopyTo(stdin.AsMemory(cap.Length));
        if (cap.Length > 0) { args.Add("--text-stdin-bytes"); args.Add(cap.Length.ToString()); }
        var r = await transport.ExecAsync("imsg-send", args, stdin, TimeSpan.FromSeconds(180), ct).ConfigureAwait(false);
        if (!r.Ok) throw new BridgeToolException(r.ErrorLine("send failed"), r.ExitCode);
    }

    /// <summary>Add or remove a tapback. Drives Messages through Accessibility on the Mac, so it is slow and opt-in.</summary>
    public async Task ReactAsync(string messageGuid, string tapback, bool remove, CancellationToken ct = default)
    {
        var args = new List<string> { tapback, "--guid", messageGuid, "--yes" };
        if (remove) args.Add("--remove");
        var r = await transport.ExecAsync("imsg-react", args, default, TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
        if (!r.Ok) throw new BridgeToolException(r.ErrorLine("tapback failed"), r.ExitCode);
    }

    public async Task ReplyAsync(string messageGuid, string text, CancellationToken ct = default)
    {
        var r = await transport.ExecAsync("imsg-reply", ["--guid", messageGuid, "--yes", "--text-stdin"],
            Encoding.UTF8.GetBytes(text), TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
        if (!r.Ok) throw new BridgeToolException(r.ErrorLine("reply failed"), r.ExitCode);
    }

    // ---------------------------------------------------------------- read state on the Mac

    public Task MarkAllReadAsync(CancellationToken ct = default) => ReadToolAsync(["--all"], ct);

    public Task MarkChatReadAsync(string chat, string? throughTs, CancellationToken ct = default) =>
        ReadToolAsync(string.IsNullOrEmpty(throughTs) ? ["--chat", chat] : ["--chat", chat, "--through", throughTs], ct);

    public Task MarkChatUnreadAsync(string handle, CancellationToken ct = default) => ReadToolAsync(["--unread", handle], ct);

    // Pin and Hide Alerts live in the same tool: all of these click through Messages on the Mac.
    public Task PinAsync(string handle, bool pin, CancellationToken ct = default) => ReadToolAsync([pin ? "--pin" : "--unpin", handle], ct);

    public Task MuteAsync(string handle, bool mute, CancellationToken ct = default) => ReadToolAsync([mute ? "--mute" : "--unmute", handle], ct);

    private async Task ReadToolAsync(string[] args, CancellationToken ct)
    {
        var r = await transport.ExecAsync("imsg-read", args, default, TimeSpan.FromSeconds(180), ct).ConfigureAwait(false);
        if (!r.Ok) throw new BridgeToolException(r.ErrorLine("imsg-read failed"), r.ExitCode);
    }

    // ---------------------------------------------------------------- bytes

    /// <summary>A contact photo for a handle, or null when the Mac has none.</summary>
    public async Task<byte[]?> AvatarAsync(string handle, CancellationToken ct = default)
    {
        var r = await transport.ExecAsync("imsg", ["avatar", "--", handle], default, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        return r.Ok && r.Stdout.Length > 0 ? r.Stdout : null;
    }

    /// <summary>A group's own photo from Messages, or null when it has none.</summary>
    public async Task<byte[]?> GroupAvatarAsync(string chat, CancellationToken ct = default)
    {
        var r = await transport.ExecAsync("imsg", ["avatar", "--chat", chat], default, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        return r.Ok && r.Stdout.Length > 0 ? r.Stdout : null;
    }

    /// <summary>
    /// Stream one attachment to <paramref name="destination"/>. <paramref name="convert"/> ("jpeg" or
    /// "png") converts images on the Mac (HEIC in practice) so this side needs no decoder;
    /// <paramref name="maxDim"/> resamples to that long edge for an inline preview.
    /// </summary>
    public async Task FetchAttachmentAsync(string id, Stream destination, string? convert = null, int maxDim = 0, CancellationToken ct = default)
    {
        var args = new List<string> { "attachment", id };
        if (convert is "jpeg" or "png") args.Add("--" + convert);
        if (maxDim > 0 && convert is not null) { args.Add("--max-dim"); args.Add(maxDim.ToString()); }
        var r = await transport.ExecToStreamAsync("imsg", args, destination, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
        if (!r.Ok) throw new BridgeToolException(r.ErrorLine("attachment failed"), r.ExitCode);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate) { _disposed = true; }
        await ResetChannelsAsync().ConfigureAwait(false);
        await transport.DisposeAsync().ConfigureAwait(false);
    }
}
