using System.Collections.Concurrent;
using WinBlip.Core.Model;

namespace WinBlip.Core.Services;

/// <summary>Only an opaque key goes into the Windows notification's activation arguments.</summary>
public sealed class NotificationCodes
{
    private readonly ConcurrentDictionary<string, (string Code, DateTime Until)> _pending = new();

    public string? Offer(InboundNotice notice, DateTime nowUtc)
    {
        if (notice.IsGroup) return null;
        var sent = notice.SentUtc is { } time && time < nowUtc ? time : nowUtc;
        var until = sent.AddMinutes(5);
        if (until <= nowUtc || SecurityCode.Extract(notice.Text) is not { } code) return null;

        var key = Guid.NewGuid().ToString("N");
        _pending[key] = (code, until);
        _ = ExpireAsync(key, until - nowUtc);
        return key;
    }

    private async Task ExpireAsync(string key, TimeSpan delay)
    {
        await Task.Delay(delay).ConfigureAwait(false);
        _pending.TryRemove(key, out _);
    }

    public string? Lookup(string key, DateTime nowUtc) =>
        _pending.TryGetValue(key, out var entry) && nowUtc < entry.Until ? entry.Code : null;
}
