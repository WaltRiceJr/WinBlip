using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using WinBlip.Core.Services;

namespace WinBlip.Services;

/// <summary>
/// Windows toasts for inbound messages. A toast opens its conversation when clicked and
/// carries a reply box, so answering does not need the window at all.
/// </summary>
public sealed class Notifier : IDisposable
{
    private bool _registered;

    /// <summary>A toast (or its Reply button with an empty box) was clicked: show this conversation.</summary>
    public event Action<string>? OpenRequested;
    /// <summary>The toast's reply box was sent: (conversation id, text).</summary>
    public event Action<string, string>? ReplyRequested;

    public void Register()
    {
        try
        {
            AppNotificationManager.Default.NotificationInvoked += (_, e) => Handle(e);
            AppNotificationManager.Default.Register();
            _registered = true;
        }
        catch (Exception)
        {
            // Notifications are a convenience; a machine that refuses the registration still gets the app.
            _registered = false;
        }
    }

    public void Handle(AppNotificationActivatedEventArgs e)
    {
        if (!e.Arguments.TryGetValue("chat", out var chat) || string.IsNullOrEmpty(chat)) return;
        e.Arguments.TryGetValue("action", out var action);
        if (action == "reply" && e.UserInput.TryGetValue("reply", out var text) && !string.IsNullOrWhiteSpace(text))
            ReplyRequested?.Invoke(chat, text.Trim());
        else
            OpenRequested?.Invoke(chat);
    }

    public void Show(InboundNotice notice, bool preview)
    {
        if (!_registered) return;
        try
        {
            var title = notice.IsGroup && notice.Sender.Length > 0 ? $"{notice.Sender} · {notice.Title}" : notice.Title;
            var body = preview ? notice.Text : "New message";
            if (body.Length > 240) body = body[..240] + "…";
            var builder = new AppNotificationBuilder()
                .AddArgument("action", "open")
                .AddArgument("chat", notice.ConversationId)
                .AddText(title)
                .AddText(body)
                .AddTextBox("reply", "Reply", "")
                .AddButton(new AppNotificationButton("Send")
                    .AddArgument("action", "reply")
                    .AddArgument("chat", notice.ConversationId)
                    .SetInputId("reply"))
                .SetGroup("messages");
            AppNotificationManager.Default.Show(builder.BuildNotification());
        }
        catch (Exception) { /* a toast that cannot be shown is not worth an error dialog */ }
    }

    /// <summary>The conversation is on screen: its toasts have done their job.</summary>
    public async void ClearAll()
    {
        if (!_registered) return;
        try { await AppNotificationManager.Default.RemoveAllAsync(); } catch (Exception) { }
    }

    public void Dispose()
    {
        if (!_registered) return;
        try { AppNotificationManager.Default.Unregister(); } catch (Exception) { }
        _registered = false;
    }
}
