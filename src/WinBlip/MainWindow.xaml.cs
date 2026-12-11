using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using WinBlip.Controls;
using WinBlip.Core.Bridge;
using WinBlip.Core.Model;
using WinBlip.Core.Services;
using WinBlip.Core.Wire;
using WinBlip.Dialogs;
using WinBlip.Services;
using WinBlip.ViewModels;

using CoreVirtualKeyStates = Windows.UI.Core.CoreVirtualKeyStates;
using Launcher = Windows.System.Launcher;
using VirtualKey = Windows.System.VirtualKey;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

namespace WinBlip;

public sealed partial class MainWindow : Window, IMessageRowHost
{
    private const int FirstPage = 60, MaxPage = 4000;
    private const long MaxSendBytes = 100L << 20;

    private readonly AppHost _host;
    private readonly Notifier _notifier;
    private readonly DispatcherQueue _ui;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(45) };
    private readonly Dictionary<string, ConversationVM> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<PendingSend>> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<WireMessage>> _threads = new(StringComparer.OrdinalIgnoreCase);   // memory only
    private readonly List<Conversation> _drafts = [];

    private BlipSession? _session;
    private TrayIcon? _tray;
    private IReadOnlyList<Conversation> _latest = [];
    private ConversationVM? _active;
    private List<WireMessage> _messages = [];
    private int _limit = FirstPage;
    private CancellationTokenSource? _loadCts;
    private string _sendService = "iMessage";
    private string? _stagedFile;
    private ThreadItem? _replyTo;
    private bool _windowActive = true, _syncing, _quitting;
    private string? _pendingOpen;

    public ObservableCollection<ConversationVM> Conversations { get; } = [];
    /// <summary>The transcript's <see cref="ThreadItem"/>s. Typed as object so the XAML compiler leaves the model alone.</summary>
    public ObservableCollection<object> Items { get; } = [];
    private ThreadItem At(int index) => (ThreadItem)Items[index];

    public MainWindow(AppHost host, Notifier notifier)
    {
        _host = host;
        _notifier = notifier;
        _ui = DispatcherQueue.GetForCurrentThread();
        InitializeComponent();

        Title = host.Demo ? "WinBlip (demo)" : "WinBlip";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "winblip.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(Math.Clamp(host.State.WindowWidth, 720, 4000), Math.Clamp(host.State.WindowHeight, 480, 3000)));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 680;
            presenter.PreferredMinimumHeight = 440;
        }

        // Come back to the conversation that was open last time, once the list arrives.
        if (host.State.LastConversation.Length > 0) _pendingOpen = host.State.LastConversation;

        MessageRow.Host = this;
        AddAccelerator(VirtualKey.N, VirtualKeyModifiers.Control, () => OnNewConversation(this, new RoutedEventArgs()));
        AddAccelerator(VirtualKey.K, VirtualKeyModifiers.Control, () => SearchBox.Focus(FocusState.Keyboard));
        AddAccelerator(VirtualKey.F, VirtualKeyModifiers.Control, () => SearchBox.Focus(FocusState.Keyboard));
        AddAccelerator(VirtualKey.Escape, VirtualKeyModifiers.None, ClearStaged);

        Activated += OnActivated;
        AppWindow.Closing += OnClosing;
        Closed += OnClosed;
        _clock.Tick += (_, _) => { foreach (var row in Conversations) row.Tick(); };
        _clock.Start();

        _host.SessionChanged += AttachSession;
        _notifier.OpenRequested += chat => _ui.TryEnqueue(() => { ShowAndActivate(); OpenById(chat); });
        _notifier.ReplyRequested += (chat, text) => _ui.TryEnqueue(() => ReplyFromToast(chat, text));

        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _tray = new TrayIcon(hwnd, iconPath, Path.Combine(AppContext.BaseDirectory, "Assets", "winblip-unread.ico"));
            _tray.Open += ShowAndActivate;
            _tray.Quit += Quit;
        }
        catch (Exception) { _tray = null; }      // no tray: closing the window then quits

        AttachSession();
    }

    private void AddAccelerator(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
        accelerator.Invoked += (_, e) => { action(); e.Handled = true; };
        Root.KeyboardAccelerators.Add(accelerator);
    }

    // ---------------------------------------------------------------- window lifetime

    public void ShowAndActivate()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
        TrayIcon.SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    public void Quit()
    {
        _quitting = true;
        Close();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (_quitting || _tray is null || !_host.Settings.CloseToTray) return;
        // Keep the connection (and the toasts) alive in the notification area.
        e.Cancel = true;
        sender.Hide();
    }

    private async void OnClosed(object sender, WindowEventArgs e)
    {
        _clock.Stop();
        var size = AppWindow.Size;
        _host.State.WindowWidth = size.Width;
        _host.State.WindowHeight = size.Height;
        _tray?.Dispose();
        _notifier.Dispose();
        await _host.ShutdownAsync();
    }

    private void OnActivated(object sender, WindowActivatedEventArgs e)
    {
        _windowActive = e.WindowActivationState != WindowActivationState.Deactivated;
        if (!_windowActive) return;
        MarkActiveRead();
        _session?.RequestRefresh();
    }

    // ---------------------------------------------------------------- session wiring

    private void AttachSession()
    {
        if (_session is not null)
        {
            _session.StatusChanged -= OnStatus;
            _session.ConversationsChanged -= OnConversations;
            _session.Refreshed -= OnRefreshed;
            _session.NewInbound -= OnInbound;
        }
        _session = _host.Session;
        _threads.Clear();
        _latest = [];
        if (_session is null)
        {
            Conversations.Clear();
            _rows.Clear();
            ShowPane();
            StatusText.Text = "";
            OfflineBar.IsOpen = false;
            return;
        }
        _session.StatusChanged += OnStatus;
        _session.ConversationsChanged += OnConversations;
        _session.Refreshed += OnRefreshed;
        _session.NewInbound += OnInbound;
        ApplyStatus(_session.Status);
        ApplyConversations(_session.Conversations);
        ShowPane();
    }

    private void OnStatus(SessionStatus s) => _ui.TryEnqueue(() => ApplyStatus(s));
    private void OnConversations(IReadOnlyList<Conversation> list) => _ui.TryEnqueue(() => ApplyConversations(list));
    private void OnRefreshed() => _ui.TryEnqueue(() => { if (_active is not null) _ = ReloadThreadAsync(); });

    private void OnInbound(IReadOnlyList<InboundNotice> notices) => _ui.TryEnqueue(() =>
    {
        if (!_host.Settings.Notifications) return;
        foreach (var n in notices)
        {
            // The conversation on screen, in a focused window, needs no toast.
            if (_windowActive && AppWindow.IsVisible && _active?.Model.Matches(n.ConversationId) == true) continue;
            _notifier.Show(n, _host.Settings.NotificationPreview);
        }
    });

    private void ApplyStatus(SessionStatus s)
    {
        StatusText.Text = s.State switch
        {
            LinkState.Connecting => "Connecting…",
            LinkState.Offline => "Offline",
            LinkState.Online when !s.Push => "Connected · polling",
            _ => _host.Demo ? "Demo data, nothing is sent" : "",
        };
        OfflineBar.IsOpen = s.State == LinkState.Offline;
        OfflineBar.Message = s.Detail;
        UpdateListEmpty();
    }

    private void ShowPane()
    {
        var configured = _host.IsConfigured;
        WelcomePane.Visibility = configured ? Visibility.Collapsed : Visibility.Visible;
        ThreadPane.Visibility = configured && _active is not null ? Visibility.Visible : Visibility.Collapsed;
        EmptyPane.Visibility = configured && _active is null ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------------------------------------------------------------- sidebar

    private void ApplyConversations(IReadOnlyList<Conversation> list)
    {
        _latest = list;
        // A conversation the user started here stays listed until the Mac lists it itself.
        _drafts.RemoveAll(d => list.Any(c => c.Matches(d.Id)));
        var all = _drafts.Concat(list).ToList();

        var query = SearchBox.Text.Trim();
        var wanted = query.Length == 0 ? all : all.Where(c =>
            c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || c.Preview.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || c.Id.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        _syncing = true;
        try
        {
            var live = new HashSet<string>(all.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var gone in _rows.Keys.Where(k => !live.Contains(k)).ToList()) _rows.Remove(gone);

            for (var i = 0; i < wanted.Count; i++)
            {
                var model = wanted[i];
                if (!_rows.TryGetValue(model.Id, out var row)) _rows[model.Id] = row = new ConversationVM(model);
                else row.Update(model);

                var at = Conversations.IndexOf(row);
                if (at == i) continue;
                if (at < 0) Conversations.Insert(i, row);
                else Conversations.Move(at, i);
            }
            while (Conversations.Count > wanted.Count) Conversations.RemoveAt(Conversations.Count - 1);

            // The Mac may now know the open conversation under a different id (a draft that
            // became real, a merged phone + email thread): follow it.
            if (_active is not null && !_rows.ContainsValue(_active))
            {
                var successor = all.FirstOrDefault(c => c.Matches(_active.Id));
                _active = successor is not null && _rows.TryGetValue(successor.Id, out var next) ? next : null;
                if (_active is null) CloseThread();
            }
            if (_active is not null)
            {
                if (ConversationList.SelectedItem != _active && Conversations.Contains(_active))
                    ConversationList.SelectedItem = _active;
                ApplyHeader();
            }
        }
        finally { _syncing = false; }

        var unread = all.Count(c => c.Unread > 0 && !c.Muted);
        var name = _host.Demo ? "WinBlip (demo)" : "WinBlip";
        Title = unread > 0 ? $"{name} ({unread})" : name;
        TitleText.Text = Title;
        _tray?.Update(unread > 0, unread > 0 ? $"WinBlip: {unread} unread" : "WinBlip");
        UpdateListEmpty();

        if (_pendingOpen is { } want && OpenById(want)) _pendingOpen = null;
    }

    private void UpdateListEmpty()
    {
        var text = "";
        if (Conversations.Count == 0 && _host.IsConfigured)
        {
            text = SearchBox.Text.Trim().Length > 0 ? "No conversations match."
                : _session?.Status.State == LinkState.Online ? "No conversations yet."
                : _session?.Status.State == LinkState.Offline ? "" : "Loading conversations…";
        }
        ListEmptyText.Text = text;
        ListEmptyText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnConversationContainer(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        // Photos are fetched for rows that are actually shown, not for all 300 conversations.
        if (!args.InRecycleQueue && args.Item is ConversationVM row) row.EnsureAvatar(_host.Media);
    }

    private void OnSearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => ApplyConversations(_latest);

    private void OnConversationSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (ConversationList.SelectedItem is ConversationVM row && row != _active) Open(row);
    }

    /// <summary>Show the conversation with this id (or alias). False when it is not listed yet.</summary>
    public bool OpenById(string chat)
    {
        var model = _drafts.Concat(_latest).FirstOrDefault(c => c.Matches(chat));
        if (model is null) { _pendingOpen = chat; return false; }
        if (!_rows.TryGetValue(model.Id, out var row))
        {
            // Filtered out by the search box: clear it so the row exists.
            SearchBox.Text = "";
            ApplyConversations(_latest);
            if (!_rows.TryGetValue(model.Id, out row)) return false;
        }
        _syncing = true;
        ConversationList.SelectedItem = row;
        _syncing = false;
        ConversationList.ScrollIntoView(row);
        if (row != _active) Open(row);
        return true;
    }

    private async void OnMarkAllRead(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        try { await _session.MarkAllReadAsync(); }
        catch (Exception ex) { ShowThreadError($"Cleared here, but the Mac did not confirm: {ex.Message}"); }
    }

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        _session?.RetryNow();
        _session?.RequestRefresh();
    }

    private void OnRetry(object sender, RoutedEventArgs e) => _session?.RetryNow();

    // ---------------------------------------------------------------- transcript

    private void Open(ConversationVM row)
    {
        _active = row;
        _host.State.LastConversation = row.Id;
        _limit = FirstPage;
        ClearStaged();
        Composer.Text = "";
        ThreadError.IsOpen = false;
        _messages = _threads.GetValueOrDefault(row.Id) ?? [];
        _sendService = row.Model.IsGroup ? "iMessage" : ThreadLayout.SendServiceFor(_messages, row.Id);
        ApplyHeader();
        ShowPane();

        Items.Clear();
        RenderItems(scrollToEnd: true);
        ThreadLoading.IsActive = _messages.Count == 0 && !row.Model.IsDraft;
        _ = ReloadThreadAsync(scrollToEnd: true);
        Composer.Focus(FocusState.Programmatic);
    }

    private void CloseThread()
    {
        _active = null;
        _messages = [];
        Items.Clear();
        ShowPane();
    }

    private void ApplyHeader()
    {
        if (_active is not { } row) return;
        var c = row.Model;
        HeaderTitle.Text = c.Title;
        HeaderPicture.IsGroup = c.IsGroup;
        HeaderPicture.DisplayName = row.AvatarName;
        HeaderPicture.ProfilePicture = row.Avatar;
        row.EnsureAvatar(_host.Media);
        row.PropertyChanged -= OnActiveRowChanged;
        row.PropertyChanged += OnActiveRowChanged;

        if (c.IsGroup)
        {
            var names = c.Participants.Select(h => c.ParticipantNames.GetValueOrDefault(h) ?? TextUtil.PrettyHandle(h)).ToList();
            HeaderSubtitle.Text = names.Count > 0 ? $"{names.Count + 1} people · {string.Join(", ", names)}" : "Group";
        }
        else
        {
            var handle = TextUtil.PrettyHandle(c.Id);
            HeaderSubtitle.Text = handle == c.Title ? _sendService : $"{handle} · {_sendService}";
        }
        Composer.PlaceholderText = _replyTo is not null ? "Reply" : _sendService == "iMessage" ? "iMessage" : $"Text Message · {_sendService}";
    }

    private void OnActiveRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender == _active && e.PropertyName == nameof(ConversationVM.Avatar)) HeaderPicture.ProfilePicture = _active!.Avatar;
    }

    private async Task ReloadThreadAsync(bool scrollToEnd = false)
    {
        if (_session is not { } session || _active is not { } row) return;
        _loadCts?.Cancel();
        var cts = _loadCts = new CancellationTokenSource();
        try
        {
            var messages = row.Model.IsDraft ? [] : await session.LoadThreadAsync(row.Model, _limit, cts.Token);
            if (cts.IsCancellationRequested || _active != row) return;
            _messages = messages;
            _threads[row.Id] = messages;
            ThreadError.IsOpen = false;

            var service = row.Model.IsGroup ? "iMessage" : ThreadLayout.SendServiceFor(messages, row.Id);
            if (service != _sendService) { _sendService = service; ApplyHeader(); }

            SettlePending(row.Id, messages);
            RenderItems(scrollToEnd);
            MarkActiveRead();
        }
        catch (OperationCanceledException) { }
        catch (BridgeOfflineException) { /* the status bar already says so; keep what is on screen */ }
        catch (Exception e)
        {
            if (_active == row) ShowThreadError(e.Message);
        }
        finally
        {
            if (_loadCts == cts) ThreadLoading.IsActive = false;
        }
    }

    private void ShowThreadError(string message)
    {
        ThreadError.Message = message;
        ThreadError.IsOpen = true;
    }

    /// <summary>Lay the conversation out again and touch only the rows that changed.</summary>
    private void RenderItems(bool scrollToEnd = false)
    {
        if (_active is not { } row) return;
        var pending = _pending.GetValueOrDefault(row.Id) ?? [];
        var wanted = ThreadLayout.Build(_messages, row.Model, pending, DateTime.Now);
        EarlierButton.Visibility = _messages.Count >= _limit && _limit < MaxPage ? Visibility.Visible : Visibility.Collapsed;

        var grew = wanted.Count > 0 && (Items.Count == 0 || At(Items.Count - 1).Key != wanted[^1].Key);
        for (var i = 0; i < wanted.Count; i++)
        {
            var next = wanted[i];
            if (i < Items.Count && At(i).Key == next.Key)
            {
                if (At(i).Signature != next.Signature) Items[i] = next;
                continue;
            }
            var later = -1;
            for (var j = i + 1; j < Items.Count; j++) if (At(j).Key == next.Key) { later = j; break; }
            if (later < 0) { Items.Insert(i, next); continue; }
            for (var j = later - 1; j >= i; j--) Items.RemoveAt(j);
            if (At(i).Signature != next.Signature) Items[i] = next;
        }
        while (Items.Count > wanted.Count) Items.RemoveAt(Items.Count - 1);

        if ((scrollToEnd || (grew && wanted[^1].FromMe)) && Items.Count > 0)
        {
            var last = Items[^1];
            _ui.TryEnqueue(DispatcherQueuePriority.Low, () => { if (Items.Count > 0 && Items[^1] == last) MessageList.ScrollIntoView(last); });
        }
    }

    private void MarkActiveRead()
    {
        if (!_windowActive || _session is null || _active is not { } row || row.Model.IsDraft) return;
        var newest = _messages.Where(m => !m.FromMe).Select(m => m.ActivityTs is { } a && string.CompareOrdinal(a, m.Ts) > 0 ? a : m.Ts)
            .DefaultIfEmpty("").Max(StringComparer.Ordinal) ?? "";
        _session.MarkRead(row.Model, newest, _host.Settings.PushReadOnOpen);
        _notifier.ClearAll();
    }

    private void OnLoadEarlier(object sender, RoutedEventArgs e)
    {
        _limit = Math.Min(_limit * 3, MaxPage);
        _ = ReloadThreadAsync();
    }

    // ---------------------------------------------------------------- composing

    private void OnComposerTextChanged(object sender, TextChangedEventArgs e) => UpdateSendButton();

    private void UpdateSendButton() =>
        SendButton.IsEnabled = _active is not null && (Composer.Text.Trim().Length > 0 || _stagedFile is not null);

    private void OnComposerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        if (shift) return;                  // Shift+Enter is a new line
        e.Handled = true;
        SendComposed();
    }

    private void OnSendClick(object sender, RoutedEventArgs e) => SendComposed();

    private void SendComposed()
    {
        if (_active is not { } row || _session is null) return;
        var text = Composer.Text.Trim();
        if (text.Length == 0 && _stagedFile is null) return;

        var pending = new PendingSend
        {
            LocalId = Guid.NewGuid().ToString("N"),
            Text = text,
            FilePath = _stagedFile,
            FileName = _stagedFile is null ? null : Path.GetFileName(_stagedFile),
            ReplyGuid = _stagedFile is null ? _replyTo?.Message?.Guid : null,
            Service = _sendService,
            BaselineId = _messages.Count > 0 ? _messages.Max(m => m.Id) : 0,
        };
        Composer.Text = "";
        ClearStaged();
        Enqueue(row, pending);
    }

    private void Enqueue(ConversationVM row, PendingSend pending)
    {
        if (!_pending.TryGetValue(row.Id, out var list)) _pending[row.Id] = list = [];
        list.Add(pending);
        if (_active == row) RenderItems(scrollToEnd: true);
        _ = DeliverAsync(row.Model, pending);
    }

    private async Task DeliverAsync(Conversation conversation, PendingSend pending)
    {
        if (_session is not { } session) return;
        pending.State = PendingState.Sending;
        pending.Error = null;
        try
        {
            if (conversation.IsGroup && conversation.Guid.Length == 0)
                throw new BridgeToolException("the Mac has not reported this group's send address yet; try again in a moment", 0);
            var target = ConversationBuilder.TargetFor(conversation, pending.Service);
            if (pending.FilePath is { } path)
            {
                var info = new FileInfo(path);
                if (!info.Exists) throw new FileNotFoundException("the file is gone", path);
                if (info.Length > MaxSendBytes) throw new InvalidOperationException("files over 100 MB cannot be sent");
                var bytes = await File.ReadAllBytesAsync(path);
                await session.Bridge.SendFileAsync(target, pending.FileName ?? info.Name, bytes, pending.Text);
            }
            else if (pending.ReplyGuid is { Length: > 0 } guid)
            {
                await session.Bridge.ReplyAsync(guid, pending.Text);
            }
            else
            {
                await session.Bridge.SendTextAsync(target, pending.Text);
            }
            pending.CompletedUtc = DateTime.UtcNow;
            session.RequestRefresh();
            // The Mac's own row replaces this one when it shows up; if it somehow never
            // does (a filtered chat, a slow sync), do not leave "Sending…" up forever.
            await Task.Delay(TimeSpan.FromSeconds(25));
            Remove(conversation.Id, pending);
        }
        catch (Exception e)
        {
            pending.State = PendingState.Failed;
            pending.Error = e is BridgeOfflineException ? "the Mac is unreachable" : e.Message.Replace("error: ", "");
            if (_active?.Model.Matches(conversation.Id) == true) RenderItems();
        }
    }

    private void Remove(string chat, PendingSend pending)
    {
        if (!_pending.TryGetValue(chat, out var list) || !list.Remove(pending)) return;
        if (_active?.Id.Equals(chat, StringComparison.OrdinalIgnoreCase) == true) RenderItems();
    }

    /// <summary>Drop each pending bubble whose real message the Mac now lists.</summary>
    private void SettlePending(string chat, List<WireMessage> messages)
    {
        if (!_pending.TryGetValue(chat, out var list) || list.Count == 0) return;
        var claimed = new HashSet<long>();
        foreach (var p in list.Where(p => p.CompletedUtc is not null).ToList())
        {
            var echo = messages.FirstOrDefault(m => m.FromMe && m.Id > p.BaselineId && !claimed.Contains(m.Id)
                && (p.FilePath is not null ? m.Attachments is { Count: > 0 } : TextUtil.CleanBody(m.Text) == p.Text));
            if (echo is null) continue;
            claimed.Add(echo.Id);
            list.Remove(p);
        }
    }

    public void Retry(PendingSend pending)
    {
        if (_active is not { } row || pending.State != PendingState.Failed) return;
        RenderItems();
        _ = DeliverAsync(row.Model, pending);
        RenderItems();
    }

    public void Discard(PendingSend pending)
    {
        if (_active is { } row) Remove(row.Id, pending);
    }

    private void ReplyFromToast(string chat, string text)
    {
        var model = _latest.FirstOrDefault(c => c.Matches(chat));
        if (model is null || !_rows.TryGetValue(model.Id, out var row))
        {
            ShowAndActivate();
            return;
        }
        var cached = _threads.GetValueOrDefault(row.Id) ?? [];
        Enqueue(row, new PendingSend
        {
            LocalId = Guid.NewGuid().ToString("N"),
            Text = text,
            Service = model.IsGroup ? "iMessage" : (cached.Count > 0 ? ThreadLayout.SendServiceFor(cached, model.Id) : model.Service),
            BaselineId = cached.Count > 0 ? cached.Max(m => m.Id) : 0,
        });
    }

    // ---------------------------------------------------------------- staging: files and replies

    private void Stage(string? file, ThreadItem? reply)
    {
        _stagedFile = file;
        _replyTo = file is null ? reply : null;
        if (file is not null)
        {
            StagedIcon.Glyph = "";
            StagedText.Text = Path.GetFileName(file);
        }
        else if (reply is not null)
        {
            StagedIcon.Glyph = "";
            StagedText.Text = "Replying to: " + TextUtil.OneLine(reply.Text);
        }
        StagedBar.Visibility = file is not null || reply is not null ? Visibility.Visible : Visibility.Collapsed;
        if (_active is not null) ApplyHeader();
        UpdateSendButton();
    }

    private void ClearStaged() => Stage(null, null);
    private void OnClearStaged(object sender, RoutedEventArgs e) => ClearStaged();

    private async void OnAttach(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.PicturesLibrary };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        if (file is not null) Stage(file.Path, null);
        Composer.Focus(FocusState.Programmatic);
    }

    private async void OnComposerPaste(object sender, TextControlPasteEventArgs e)
    {
        var content = Clipboard.GetContent();
        if (content.Contains(StandardDataFormats.StorageItems))
        {
            e.Handled = true;       // must be decided before the first await
            var items = await content.GetStorageItemsAsync();
            if (items.OfType<StorageFile>().FirstOrDefault() is { } file) Stage(file.Path, null);
        }
        else if (content.Contains(StandardDataFormats.Bitmap) && !content.Contains(StandardDataFormats.Text))
        {
            e.Handled = true;
            try
            {
                var reference = await content.GetBitmapAsync();
                using var source = await reference.OpenReadAsync();
                var decoder = await BitmapDecoder.CreateAsync(source);
                using var bitmap = await decoder.GetSoftwareBitmapAsync();
                var dir = Path.Combine(Path.GetTempPath(), "WinBlip-paste");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, $"Pasted {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png");
                using (var output = new FileStream(path, FileMode.Create))
                using (var stream = output.AsRandomAccessStream())
                {
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                    encoder.SetSoftwareBitmap(bitmap);
                    await encoder.FlushAsync();
                }
                Stage(path, null);
            }
            catch (Exception ex) { ShowThreadError($"Could not paste that image: {ex.Message}"); }
        }
    }

    private void OnThreadDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Attach";
    }

    private async void OnThreadDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            if (items.OfType<StorageFile>().FirstOrDefault() is { } file) Stage(file.Path, null);
        }
        finally { deferral.Complete(); }
    }

    // ---------------------------------------------------------------- IMessageRowHost

    MediaCache? IMessageRowHost.Media => _host.Media;
    bool IMessageRowHost.IsGroup => _active?.Model.IsGroup == true;
    bool IMessageRowHost.TapbacksEnabled => _host.Settings.Tapbacks;
    bool IMessageRowHost.RepliesEnabled => _host.Settings.Replies;

    public async void React(ThreadItem item, string tapback, bool remove)
    {
        if (_session is null || item.Message?.Guid is not { Length: > 0 } guid) return;
        try
        {
            await _session.Bridge.ReactAsync(guid, tapback, remove);
            _session.RequestRefresh();
        }
        catch (Exception e) { ShowThreadError($"Tapback failed: {e.Message}"); }
    }

    public void BeginReply(ThreadItem item)
    {
        Stage(null, item);
        Composer.Focus(FocusState.Programmatic);
    }

    public async void OpenAttachment(WireAttachment attachment, bool saveAs)
    {
        if (_host.Media is not { } media) return;
        try
        {
            var path = await media.OriginalAsync(attachment);
            if (path is null) return;
            if (saveAs)
            {
                var picker = new Windows.Storage.Pickers.FileSavePicker
                {
                    SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads,
                    SuggestedFileName = Path.GetFileNameWithoutExtension(path),
                };
                var extension = Path.GetExtension(path) is { Length: > 1 } ext ? ext : ".bin";
                picker.FileTypeChoices.Add("File", [extension]);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                var target = await picker.PickSaveFileAsync();
                if (target is not null) File.Copy(path, target.Path, overwrite: true);
            }
            else if (MediaCache.IsSafeToOpen(path))
            {
                await Launcher.LaunchFileAsync(await StorageFile.GetFileFromPathAsync(path));
            }
            else
            {
                // Not a document or media type: show it, do not run it.
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
            }
        }
        catch (BridgeOfflineException) { ShowThreadError("The Mac is unreachable, so the file could not be fetched."); }
        catch (Exception e) { ShowThreadError($"Could not open that attachment: {e.Message.Replace("error: ", "")}"); }
    }

    // ---------------------------------------------------------------- dialogs

    private async void OnSettings(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsDialog(_host) { XamlRoot = Root.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await _host.ApplySettingsAsync(dialog.Result);
        ShowPane();
        Items.Clear();
        if (_active is not null) RenderItems();       // tapback / reply menus follow the new settings
    }

    private async void OnNewConversation(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;
        var dialog = new NewConversationDialog(_session.Bridge) { XamlRoot = Root.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || dialog.Handle is not { Length: > 0 } handle) return;
        if (OpenById(handle)) return;
        _pendingOpen = null;
        _drafts.Insert(0, Conversation.Draft(handle, dialog.DisplayName));
        ApplyConversations(_latest);
        OpenById(handle);
    }
}
