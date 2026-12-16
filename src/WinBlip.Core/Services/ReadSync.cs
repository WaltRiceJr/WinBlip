using WinBlip.Core.Bridge;
using WinBlip.Core.Model;
using WinBlip.Core.Wire;

namespace WinBlip.Core.Services;

// Never queue a blanket mark-all or an unbounded read. A later delivery must stay unread.
public sealed record PendingRead(string Account, string Chat, bool Unread, string Through,
    DateTime Created, int Attempts = 0, DateTime NextAttempt = default);

public sealed partial class BlipSession
{
    private readonly string _account;
    private readonly CancellationToken _lifetime;
    private readonly SemaphoreSlim _readLock = new(1, 1);
    private int _retryingReads;
    public event Action<string>? ReadSyncFailed;

    private void ReplacePending(string chat, PendingRead? next)
    {
        var rest = _state.PendingReads.Where(p => p.Account != _account ||
            !p.Chat.Equals(chat, StringComparison.OrdinalIgnoreCase));
        _state.PendingReads = next is null ? [.. rest] : [.. rest, next];
    }

    public void MarkRead(Conversation c, string newestInboundTs, bool pushToMac)
    {
        if (newestInboundTs.Length == 0) return;
        var action = RecordRead(c, newestInboundTs, false, pushToMac && c.Unread > 0);
        if (action is not null) _ = AttemptInBackgroundAsync(action);
    }

    public Task MarkReadEverywhereAsync(Conversation c) =>
        RecordRead(c, null, false, true) is { } action ? ApplyReadAsync(action) : Task.CompletedTask;

    public Task MarkUnreadAsync(Conversation c) =>
        RecordRead(c, null, true, true) is { } action ? ApplyReadAsync(action) : Task.CompletedTask;

    private PendingRead? RecordRead(Conversation c, string? seen, bool unread, bool sync)
    {
        List<Conversation> list;
        PendingRead? action = null;
        lock (_gate)
        {
            var remote = _readState is null ? null : Snapshot(_readState, c.Id);
            var through = seen ?? remote?.Latest ?? "";
            if (unread)
                _state.LocalUnread.Add(c.Id);
            else
            {
                var changed = _state.LocalUnread.Remove(c.Id);
                if (string.CompareOrdinal(through, _state.ReadMarks.GetValueOrDefault(c.Id)) > 0 && through.Length > 0)
                {
                    _state.ReadMarks[c.Id] = through;
                    changed = true;
                }
                if (!changed && seen is not null) return null;
            }
            if (sync && (c.IsDirect || c.IsGroup) && (unread || through.Length > 0))
                action = new(_account, c.Id, unread, through, DateTime.UtcNow);
            _state.PendingReads = _state.PendingReads.Where(p => p.Account != _account || !c.Matches(p.Chat)
                || (action is null && !p.Unread)).ToArray();
            if (action is not null) _state.PendingReads = [.. _state.PendingReads, action];
            list = Rebuild();
            _stateStore.Save(_state);
        }
        ConversationsChanged?.Invoke(list);
        return action;
    }

    private void RetryPendingReads()
    {
        if (Interlocked.Exchange(ref _retryingReads, 1) != 0) return;
        _ = RetryAsync();
        async Task RetryAsync()
        {
            try
            {
                foreach (var action in _state.PendingReads)
                    if (action.Account == _account && action.NextAttempt <= DateTime.UtcNow && !_lifetime.IsCancellationRequested)
                        await AttemptInBackgroundAsync(action).ConfigureAwait(false);
            }
            finally { Volatile.Write(ref _retryingReads, 0); }
        }
    }

    private async Task AttemptInBackgroundAsync(PendingRead action)
    {
        try { await ApplyReadAsync(action).ConfigureAwait(false); }
        catch (Exception ex)
        {
            if (!_lifetime.IsCancellationRequested && (action.Attempts == 0 || action.Attempts >= 4))
                ReadSyncFailed?.Invoke(ex.Message);
        }
    }

    private static WireReadChat? Snapshot(WireReadState state, string chat) => state.Chats.FirstOrDefault(r =>
        r.Chat.Equals(chat, StringComparison.OrdinalIgnoreCase) || r.Aliases?.Contains(chat, StringComparer.OrdinalIgnoreCase) == true);

    private async Task ApplyReadAsync(PendingRead action)
    {
        await _readLock.WaitAsync(_lifetime).ConfigureAwait(false);
        try
        {
            bool Current() => _state.PendingReads.Any(p => ReferenceEquals(p, action));
            if (!Current()) return;
            var before = await _bridge.ReadStateAsync(_lifetime).ConfigureAwait(false);
            var row = Snapshot(before, action.Chat);
            if (!Current()) return;
            var expired = DateTime.UtcNow - action.Created >= TimeSpan.FromHours(1);
            var newer = !action.Unread && string.CompareOrdinal(row?.Latest, action.Through) > 0;
            if (!expired && !newer && (row?.Unread > 0) != action.Unread)
            {
                if (action.Unread) await _bridge.MarkChatUnreadAsync(action.Chat, _lifetime).ConfigureAwait(false);
                else await _bridge.MarkChatReadAsync(action.Chat, action.Through, _lifetime).ConfigureAwait(false);
                var after = await _bridge.ReadStateAsync(_lifetime).ConfigureAwait(false);
                var actual = Snapshot(after, action.Chat);
                if (actual is null || (actual.Unread > 0) != action.Unread)
                    throw new BridgeToolException("Messages did not confirm the read status.", 75);
                lock (_gate) _readState = after;
            }
            lock (_gate)
            {
                if (!Current()) return;
                if (action.Unread && !expired)
                {
                    // The Mac now owns the unread dot. A later read on the phone can clear it.
                    _state.LocalUnread.Remove(action.Chat);
                    _state.ReadMarks.Remove(action.Chat);
                }
                ReplacePending(action.Chat, null);
                _stateStore.Save(_state);
            }
            RequestRefresh();
        }
        catch (Exception ex) when (!_lifetime.IsCancellationRequested)
        {
            lock (_gate)
            {
                if (!_state.PendingReads.Any(p => ReferenceEquals(p, action))) return;
                var retry = action.Attempts < 4 && ex is not BridgeToolException { ExitCode: 64 or 77 };
                ReplacePending(action.Chat, retry ? action with
                {
                    Attempts = action.Attempts + 1,
                    NextAttempt = DateTime.UtcNow.AddSeconds(2 << action.Attempts)
                } : null);
                _stateStore.Save(_state);
            }
            throw;
        }
        finally { _readLock.Release(); }
    }

    public async Task MarkAllReadAsync()
    {
        List<Conversation> list;
        PendingRead[] batch;
        lock (_gate)
        {
            batch = (_readState?.Chats ?? []).Where(r => r.Unread > 0 && !string.IsNullOrEmpty(r.Latest))
                .Select(r => new PendingRead(_account, r.Chat, false, r.Latest!, DateTime.UtcNow)).ToArray();
            foreach (var action in batch) _state.ReadMarks[action.Chat] = action.Through;
            _state.PendingReads = [.. _state.PendingReads.Where(p => p.Account != _account), .. batch];
            _state.LocalUnread.Clear();
            list = Rebuild();
            _stateStore.Save(_state);
        }
        ConversationsChanged?.Invoke(list);
        await _readLock.WaitAsync(_lifetime).ConfigureAwait(false);
        try
        {
            await _bridge.MarkAllReadAsync(_lifetime).ConfigureAwait(false);
            var after = await _bridge.ReadStateAsync(_lifetime).ConfigureAwait(false);
            lock (_gate)
            {
                _readState = after;
                _state.PendingReads = _state.PendingReads.Where(p => !batch.Contains(p)
                    || Snapshot(after, p.Chat)?.Unread > 0).ToArray();
                _stateStore.Save(_state);
            }
            if (_state.PendingReads.Any(batch.Contains)) throw new BridgeToolException("Some conversations are still unread.", 75);
        }
        finally { _readLock.Release(); RequestRefresh(); }
    }
}
