using WinBlip.Core.Bridge;
using WinBlip.Core.Model;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Services;

public enum LinkState { Unconfigured, Connecting, Online, Offline }

public sealed record SessionStatus(LinkState State, string Detail = "", bool Push = false);

/// <summary>A message that arrived while the app was running, worth a toast.</summary>
public sealed record InboundNotice(string ConversationId, string Title, string Sender, string Text, long MessageId, bool IsGroup,
    DateTime? SentUtc = null);

/// <summary>
/// Keeps the picture of the Mac's inbox current: connects, holds the push channel,
/// refreshes on every ping (and on a slow timer as a safety net), reconnects with
/// backoff. Events fire on pool threads; the UI marshals.
/// </summary>
public sealed class BlipSession : IAsyncDisposable
{
    private const int RecentWindow = 80;
    private static readonly TimeSpan PollWithPush = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollWithoutPush = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan GroupsTtl = TimeSpan.FromMinutes(10);

    private readonly BridgeClient _bridge;
    private readonly JsonStore<AppState> _stateStore;
    private readonly AppState _state;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _retry = new(0, 1);
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly Dictionary<string, ChatOverride> _overrides = new(StringComparer.OrdinalIgnoreCase);

    private List<WireGroup>? _groups;
    private DateTime _groupsAt = DateTime.MinValue;
    private WireReadState? _readState;
    private List<WireChat> _chats = [];
    private long _watermark = -1;
    private volatile bool _push;
    private Task? _loop;

    public BlipSession(BridgeClient bridge, JsonStore<AppState> stateStore, AppState state)
    {
        _bridge = bridge;
        _stateStore = stateStore;
        _state = state;
    }

    public BridgeClient Bridge => _bridge;
    public AppState State => _state;
    public SessionStatus Status { get; private set; } = new(LinkState.Connecting);
    public IReadOnlyList<Conversation> Conversations { get; private set; } = [];

    public event Action<SessionStatus>? StatusChanged;
    public event Action<IReadOnlyList<Conversation>>? ConversationsChanged;
    /// <summary>The inbox was just re-read; an open transcript should reload.</summary>
    public event Action? Refreshed;
    public event Action<IReadOnlyList<InboundNotice>>? NewInbound;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    /// <summary>Ask for a refresh now (after a send, on window focus). Coalesces.</summary>
    public void RequestRefresh()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    /// <summary>Skip the reconnect backoff.</summary>
    public void RetryNow()
    {
        try { _retry.Release(); } catch (SemaphoreFullException) { }
    }

    private void SetStatus(SessionStatus s)
    {
        if (s == Status) return;
        Status = s;
        StatusChanged?.Invoke(s);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(2);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Status.State != LinkState.Offline) SetStatus(new(LinkState.Connecting));
                await _bridge.ConnectAsync(ct).ConfigureAwait(false);
                await RefreshAsync(ct).ConfigureAwait(false);
                backoff = TimeSpan.FromSeconds(2);
                await RunOnlineAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                // Offline, or the bridge answered nonsense: either way show why and try again.
                _push = false;
                SetStatus(new(LinkState.Offline, e.Message));
                try { await _bridge.ResetChannelsAsync().ConfigureAwait(false); } catch { }
            }
            try { await _retry.WaitAsync(backoff, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
        }
    }

    private async Task RunOnlineAsync(CancellationToken ct)
    {
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watch = Task.Run(() => WatchLoopAsync(scope.Token), scope.Token);
        try
        {
            while (true)
            {
                var interval = _push ? PollWithPush : PollWithoutPush;
                var woke = _wake.WaitAsync(interval, scope.Token);
                var done = await Task.WhenAny(woke, watch).ConfigureAwait(false);
                if (done == watch) await watch.ConfigureAwait(false);     // rethrows what killed the push channel
                await woke.ConfigureAwait(false);
                // A burst of writes (a photo arriving is several) is one refresh, not five.
                await Task.Delay(150, scope.Token).ConfigureAwait(false);
                while (_wake.Wait(0)) { }
                await RefreshAsync(scope.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            scope.Cancel();
            try { await watch.ConfigureAwait(false); } catch { }
        }
    }

    /// <summary>Hold the push channel up. A bridge without it leaves the app polling; a dead link ends the session.</summary>
    private async Task WatchLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _bridge.WatchAsync(
                    onReady: () => { _push = true; SetStatus(new(LinkState.Online, "", true)); },
                    onChange: RequestRefresh, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (BridgeOfflineException) { throw; }
            catch (Exception) { /* fall through to polling */ }
            _push = false;
            if (Status.State == LinkState.Online) SetStatus(new(LinkState.Online, "", false));
            await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        var chatsTask = _bridge.ChatsAsync(300, ct);
        var recentTask = _bridge.RecentAsync(RecentWindow, ct);
        Task<WireReadState?> readTask = ReadStateOrNullAsync(ct);
        await Task.WhenAll(chatsTask, recentTask, readTask).ConfigureAwait(false);
        var chats = chatsTask.Result;
        var recent = recentTask.Result;

        var needGroups = _groups is null || DateTime.UtcNow - _groupsAt > GroupsTtl
            || chats.Any(c => TextUtil.IsGroupId(c.Id) && !_groups.Any(g => g.Chat.Equals(c.Id, StringComparison.OrdinalIgnoreCase)));
        if (needGroups)
        {
            try
            {
                _groups = await _bridge.GroupsAsync(ct).ConfigureAwait(false);
                _groupsAt = DateTime.UtcNow;
            }
            catch (BridgeToolException) { _groups ??= []; _groupsAt = DateTime.UtcNow; }
        }

        List<Conversation> list;
        lock (_gate)
        {
            _chats = chats;
            _readState = readTask.Result ?? _readState;
            foreach (var m in recent)
                if (!string.IsNullOrWhiteSpace(m.Name) && m.Handle is { Length: > 0 } h && !TextUtil.IsGroupId(m.Chat))
                    _names[m.Chat ?? h] = m.Name!;
            list = Rebuild();
        }

        SetStatus(new(LinkState.Online, "", _push));
        ConversationsChanged?.Invoke(list);
        Announce(recent, list);
        Refreshed?.Invoke();
    }

    private async Task<WireReadState?> ReadStateOrNullAsync(CancellationToken ct)
    {
        // An older bridge has no read-state; the inbox still works, just without dots.
        try { return await _bridge.ReadStateAsync(ct).ConfigureAwait(false); }
        catch (BridgeToolException) { return null; }
    }

    private void Announce(List<WireMessage> recent, List<Conversation> list)
    {
        if (recent.Count == 0) return;
        var newest = recent.Max(m => m.Id);
        if (_watermark < 0) { _watermark = newest; return; }      // first look: nothing is news
        var notices = new List<InboundNotice>();
        foreach (var m in recent.Where(m => m.Id > _watermark).OrderBy(m => m.Id))
        {
            // Already read on the phone, our own, a reaction, or waiting to send: not news.
            if (m.FromMe || m.Tapback == true || m.Read == true || m.Scheduled == true || m.Retracted == true) continue;
            var chat = m.Chat ?? m.Handle;
            var conv = list.FirstOrDefault(c => c.Matches(chat));
            if (conv is null || conv.Muted) continue;
            var sender = conv.Title;
            if (conv.IsGroup)
            {
                sender = conv.ParticipantNames.GetValueOrDefault(m.Handle ?? "") ?? TextUtil.FirstName(m.Name);
                if (sender.Length == 0) sender = TextUtil.PrettyHandle(m.Handle);
            }
            var text = TextUtil.OneLine(m.Text);
            if (text.Length == 0) text = "Attachment";
            notices.Add(new InboundNotice(conv.Id, conv.Title, sender, text, m.Id, conv.IsGroup,
                TextUtil.ParseTs(m.Ts)?.ToUniversalTime()));
        }
        _watermark = Math.Max(_watermark, newest);
        if (notices.Count > 0) NewInbound?.Invoke(notices);
    }

    // ---------------------------------------------------------------- what the UI asks for

    public Task<List<WireMessage>> LoadThreadAsync(Conversation c, int limit, CancellationToken ct = default) =>
        _bridge.ThreadAsync(c.Id, limit, ct);

    /// <summary>
    /// The user has seen this conversation here: clear its dot. Nothing is sent to the Mac
    /// unless <paramref name="pushToMac"/>, so no read receipt goes out by default.
    /// </summary>
    public void MarkRead(Conversation c, string newestInboundTs, bool pushToMac)
    {
        List<Conversation> list;
        lock (_gate)
        {
            var wasMarkedUnread = _state.LocalUnread.Remove(c.Id);
            var latest = _readState?.Chats.FirstOrDefault(r => c.Matches(r.Chat))?.Latest ?? "";
            var mark = string.CompareOrdinal(latest, newestInboundTs) > 0 ? latest : newestInboundTs;
            var old = _state.ReadMarks.GetValueOrDefault(c.Id);
            var moves = mark.Length > 0 && (old is null || string.CompareOrdinal(mark, old) > 0);
            if (!wasMarkedUnread && !moves && (mark.Length == 0 || c.Unread == 0)) return;
            if (moves) _state.ReadMarks[c.Id] = mark;
            list = Rebuild();
        }
        _stateStore.Save(_state);
        ConversationsChanged?.Invoke(list);
        if (pushToMac && c.Unread > 0)
            _ = Task.Run(async () =>
            {
                try { await _bridge.MarkChatReadAsync(c.Id, newestInboundTs.Length > 0 ? newestInboundTs : null).ConfigureAwait(false); }
                catch (Exception) { /* best effort: the local mark already cleared the dot */ }
            });
    }

    /// <summary>Clear every dot here, and ask Messages on the Mac to mark everything read (which syncs to the phone).</summary>
    public async Task MarkAllReadAsync()
    {
        List<Conversation> list;
        lock (_gate)
        {
            foreach (var r in _readState?.Chats ?? [])
                if (r.Unread > 0 && r.Latest is { Length: > 0 } latest) _state.ReadMarks[r.Chat] = latest;
            _state.LocalUnread.Clear();
            list = Rebuild();
        }
        _stateStore.Save(_state);
        ConversationsChanged?.Invoke(list);
        await _bridge.MarkAllReadAsync().ConfigureAwait(false);
        RequestRefresh();
    }

    /// <summary>
    /// "Mark as Read" from the conversation's menu: clear the dot here and, for a one-to-one
    /// conversation the Mac still counts as unread, have Messages mark it read too.
    /// Throws when the Mac did not confirm; the dot here is cleared either way.
    /// </summary>
    public async Task MarkReadEverywhereAsync(Conversation c)
    {
        bool unreadOnMac;
        lock (_gate) unreadOnMac = _readState?.Chats.FirstOrDefault(r => c.Matches(r.Chat))?.Unread > 0;
        MarkRead(c, "", pushToMac: false);
        if (!c.IsDirect || !unreadOnMac) return;
        await _bridge.MarkChatReadAsync(c.Id, null).ConfigureAwait(false);
        RequestRefresh();
    }

    /// <summary>
    /// "Mark as Unread": the dot comes back here at once, then Messages on the Mac is told
    /// (which syncs to the phone). Throws when the Mac did not confirm; the dot here stays.
    /// </summary>
    public async Task MarkUnreadAsync(Conversation c)
    {
        Publish(() => _state.LocalUnread.Add(c.Id));
        _stateStore.Save(_state);
        if (!c.IsDirect) return;
        await _bridge.MarkChatUnreadAsync(c.Id).ConfigureAwait(false);
        RequestRefresh();
    }

    /// <summary>
    /// Hide a conversation on this machine only, or bring it back. Nothing is told to the Mac.
    /// A hidden conversation returns by itself with its next message, in either direction.
    /// </summary>
    public void SetHidden(Conversation c, bool hidden)
    {
        Publish(() =>
        {
            // The stamp the user was looking at: a message that slipped in since keeps it in view.
            if (hidden) _state.Hidden[c.Id] = c.LastTs;
            else _state.Hidden.Remove(c.Id);
        });
        _stateStore.Save(_state);
    }

    /// <summary>Pin or unpin on the Mac. The sidebar moves at once and moves back if the Mac refuses.</summary>
    public Task SetPinnedAsync(Conversation c, bool pinned) => ActAsync(c,
        wish => wish with { Pinned = pinned },
        wish => wish with { Pinned = null },
        chat =>
        {
            chat.PinOrder = !pinned ? null : chat.Pinned ? chat.PinOrder : _chats.Where(x => x.Pinned).Select(x => x.PinOrder ?? -1).DefaultIfEmpty(-1).Max() + 1;
            chat.Pinned = pinned;
        },
        () => _bridge.PinAsync(c.Id, pinned));

    /// <summary>Hide Alerts / Show Alerts on the Mac, with the same optimism as <see cref="SetPinnedAsync"/>.</summary>
    public Task SetMutedAsync(Conversation c, bool muted) => ActAsync(c,
        wish => wish with { Muted = muted },
        wish => wish with { Muted = null },
        chat => chat.Muted = muted,
        () => _bridge.MuteAsync(c.Id, muted));

    private async Task ActAsync(Conversation c, Func<ChatOverride, ChatOverride> wish, Func<ChatOverride, ChatOverride> forget,
        Action<WireChat> settle, Func<Task> act)
    {
        if (!c.IsDirect) throw new InvalidOperationException("Only a one-to-one conversation can be changed from here.");
        void Forget()
        {
            if (!_overrides.TryGetValue(c.Id, out var now)) return;
            var rest = forget(now);
            if (rest is { Pinned: null, Muted: null }) _overrides.Remove(c.Id); else _overrides[c.Id] = rest;
        }

        Publish(() => _overrides[c.Id] = wish(_overrides.GetValueOrDefault(c.Id) ?? new ChatOverride()));
        try { await act().ConfigureAwait(false); }
        catch
        {
            Publish(Forget);
            throw;
        }
        // The tool only succeeds once Messages shows the change, so the last answer we hold can be corrected in place.
        Publish(() =>
        {
            foreach (var chat in _chats.Where(x => c.Matches(x.Id))) settle(chat);
            Forget();
        });
        RequestRefresh();
    }

    /// <summary>The sidebar as it stands, from what the Mac last said plus what is local. Call under the gate.</summary>
    private List<Conversation> Rebuild()
    {
        var list = ConversationBuilder.Build(_chats, _groups, _readState, _state.ReadMarks, _names, _state.LocalUnread, _overrides, _state.Hidden);
        // A conversation that came back stays back, even if the message that brought it is later unsent.
        var returned = list.Where(c => !c.Hidden && _state.Hidden.ContainsKey(c.Id)).Select(c => c.Id).ToList();
        foreach (var id in returned) _state.Hidden.Remove(id);
        if (returned.Count > 0) _stateStore.Save(_state);
        Conversations = list;
        return list;
    }

    private void Publish(Action change)
    {
        List<Conversation> list;
        lock (_gate)
        {
            change();
            list = Rebuild();
        }
        ConversationsChanged?.Invoke(list);
    }

    public int TotalUnread => Conversations.Count(c => c.Unread > 0 && !c.Muted && !c.Hidden);

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }
        await _bridge.DisposeAsync().ConfigureAwait(false);
        _stop.Dispose();
    }
}
