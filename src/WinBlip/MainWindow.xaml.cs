using System.Collections.ObjectModel;
using System.Reflection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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
    /// <summary>Pinned conversations, drawn as tiles above the list. Empty while searching: then everything is one list.</summary>
    public ObservableCollection<ConversationVM> Pinned { get; } = [];
    /// <summary>The transcript's <see cref="ThreadItem"/>s. Typed as object so the XAML compiler leaves the model alone.</summary>
    public ObservableCollection<object> Items { get; } = [];
    private ThreadItem At(int index) => (ThreadItem)Items[index];

    public MainWindow(AppHost host, Notifier notifier)
    {
        _host = host;
        _notifier = notifier;
        _ui = DispatcherQueue.GetForCurrentThread();
        InitializeComponent();
        SetupMenu.IsEnabled = !host.Demo;
        if (!host.IsConfigured) Root.Loaded += OnFirstRun;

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
        _notifier.CopyRequested += (chat, code) => _ui.TryEnqueue(() => CopyCode(chat, code));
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
        if (Environment.GetEnvironmentVariable("WINBLIP_SNAPSHOT") is { Length: > 0 } snapshot) _ = SnapshotAsync(snapshot);
    }

    /// <summary>
    /// For the README picture and for checking layout without a desktop to look at: with
    /// WINBLIP_SNAPSHOT=file.png set, the window's content is drawn to that file once it has
    /// settled, and again whenever the file is deleted. Menus are separate popups and are not in it.
    /// </summary>
    private async Task SnapshotAsync(string path)
    {
        await Task.Delay(TimeSpan.FromSeconds(6));
        while (!_quitting)
        {
            try
            {
                if (!File.Exists(path))
                {
                    var render = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                    await render.RenderAsync(Root);
                    var pixels = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(await render.GetPixelsAsync());
                    var partial = path + ".part";
                    using (var file = new FileStream(partial, FileMode.Create))
                    using (var stream = file.AsRandomAccessStream())
                    {
                        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                            (uint)render.PixelWidth, (uint)render.PixelHeight, 96, 96, pixels);
                        await encoder.FlushAsync();
                    }
                    File.Move(partial, path, overwrite: true);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                return;         // a debugging aid: never worth an error on screen
            }
            await Task.Delay(500);
        }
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
            Pinned.Clear();
            PinnedGrid.Visibility = Visibility.Collapsed;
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

        // Hidden conversations are out of the list but not out of reach: a search still finds them.
        var query = SearchBox.Text.Trim();
        var wanted = query.Length == 0 ? all.Where(c => !c.Hidden).ToList() : all.Where(c =>
            c.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || c.Preview.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || c.Id.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        _syncing = true;
        try
        {
            var live = new HashSet<string>(all.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var gone in _rows.Keys.Where(k => !live.Contains(k)).ToList()) _rows.Remove(gone);

            // Pins get their own grid, as in Messages. A search is one flat list of everything that matches.
            var searching = query.Length > 0;
            Sync(Pinned, searching ? [] : wanted.Where(c => c.Pinned).ToList());
            Sync(Conversations, searching ? wanted : wanted.Where(c => !c.Pinned).ToList());
            PinnedGrid.Visibility = Pinned.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var tile in Pinned) tile.EnsureAvatar(_host.Media);

            // The Mac may now know the open conversation under a different id (a draft that
            // became real, a merged phone + email thread): follow it.
            if (_active is not null && !_rows.ContainsValue(_active))
            {
                var successor = all.FirstOrDefault(c => c.Matches(_active.Id));
                SetActive(successor is not null && _rows.TryGetValue(successor.Id, out var next) ? next : null);
                if (_active is null) CloseThread();
            }
            if (_active is not null)
            {
                // A pinned conversation is selected on its tile, not in the list.
                var listed = Conversations.Contains(_active);
                if (listed && ConversationList.SelectedItem != _active) ConversationList.SelectedItem = _active;
                else if (!listed && ConversationList.SelectedItem is not null) ConversationList.SelectedItem = null;
                ApplyHeader();
            }
        }
        finally { _syncing = false; }

        var unread = all.Count(c => c.Unread > 0 && !c.Muted && !c.Hidden);
        var name = _host.Demo ? "WinBlip (demo)" : "WinBlip";
        Title = unread > 0 ? $"{name} ({unread})" : name;
        TitleText.Text = Title;
        _tray?.Update(unread > 0, unread > 0 ? $"WinBlip: {unread} unread" : "WinBlip");
        UpdateListEmpty();

        if (_pendingOpen is { } want && OpenById(want)) _pendingOpen = null;
    }

    /// <summary>Make a collection hold exactly these conversations in this order, reusing each one's row.</summary>
    private void Sync(ObservableCollection<ConversationVM> target, List<Conversation> wanted)
    {
        for (var i = 0; i < wanted.Count; i++)
        {
            var model = wanted[i];
            if (!_rows.TryGetValue(model.Id, out var row)) _rows[model.Id] = row = new ConversationVM(model);
            else row.Update(model);

            var at = target.IndexOf(row);
            if (at == i) continue;
            if (at < 0) target.Insert(i, row);
            else target.Move(at, i);
        }
        while (target.Count > wanted.Count) target.RemoveAt(target.Count - 1);
    }

    private void SetActive(ConversationVM? row)
    {
        if (_active == row) return;
        if (_active is not null) _active.IsActive = false;
        _active = row;
        if (row is not null) row.IsActive = true;
    }

    private void UpdateListEmpty()
    {
        var text = "";
        if (Conversations.Count == 0 && Pinned.Count == 0 && _host.IsConfigured)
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
        if (model.Hidden && _session is { } session)
        {
            // Asked for by name (a new conversation to someone hidden): it is wanted again.
            session.SetHidden(model, false);
            ApplyConversations(session.Conversations);
            model = _latest.FirstOrDefault(c => c.Matches(chat)) ?? model;
        }
        if (!_rows.TryGetValue(model.Id, out var row))
        {
            // Filtered out by the search box: clear it so the row exists.
            SearchBox.Text = "";
            ApplyConversations(_latest);
            if (!_rows.TryGetValue(model.Id, out row)) return false;
        }
        Select(row);
        if (row != _active) Open(row);
        return true;
    }

    /// <summary>Move the list's selection to this row; a pinned tile shows its own once it is the open one.</summary>
    private void Select(ConversationVM? row)
    {
        var listed = row is not null && Conversations.Contains(row);
        _syncing = true;
        ConversationList.SelectedItem = listed ? row : null;
        _syncing = false;
        if (listed) ConversationList.ScrollIntoView(row);
    }

    private void OnPinnedClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ConversationVM row) return;
        Select(null);
        if (row != _active) Open(row);
    }

    // ---------------------------------------------------------------- the conversation menu

    private void OnPinnedContext(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ConversationVM row } tile) ShowConversationMenu(row, tile, e);
    }

    private void OnConversationListContext(UIElement sender, ContextRequestedEventArgs e)
    {
        // A right-click lands on something inside the row; the Menu key lands on the row itself.
        for (var at = e.OriginalSource as DependencyObject; at is not null; at = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(at))
        {
            if (at is not ListViewItem container) continue;
            if (ConversationList.ItemFromContainer(container) is ConversationVM row) ShowConversationMenu(row, container, e);
            return;
        }
    }

    private void ShowConversationMenu(ConversationVM row, FrameworkElement anchor, ContextRequestedEventArgs e)
    {
        var c = row.Model;
        if (c.IsDraft || _session is null) return;
        e.Handled = true;

        var menu = new MenuFlyout();
        void Add(string text, string glyph, bool enabled, Action act)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }

        // Messages on the Mac can only be aimed at a one-to-one conversation for these, so groups
        // keep whatever was set there. Reading is the exception: that is also a local mark.
        Add(c.Pinned ? "Unpin" : "Pin", c.Pinned ? "\uE77A" : "\uE718", c.IsDirect,
            () => Act(row, c.Pinned ? "Could not unpin on the Mac" : "Could not pin on the Mac", s => s.SetPinnedAsync(c, !c.Pinned)));
        menu.Items.Add(new MenuFlyoutSeparator());
        if (c.Unread > 0)
            Add("Mark as Read", "\uE8C3", true,
                () => Act(row, "Marked read here, but the Mac did not confirm", s => s.MarkReadEverywhereAsync(c)));
        else
            Add("Mark as Unread", "\uE8BD", c.IsDirect, () => MarkUnread(row));
        Add(c.Muted ? "Show Alerts" : "Hide Alerts", c.Muted ? "\uEA8F" : "\uE7ED", c.IsDirect,
            () => Act(row, c.Muted ? "Could not show alerts on the Mac" : "Could not hide alerts on the Mac", s => s.SetMutedAsync(c, !c.Muted)));
        // Local only, so it works for groups too. It returns with its next message.
        menu.Items.Add(new MenuFlyoutSeparator());
        Add(c.Hidden ? "Unhide Conversation" : "Hide Conversation", c.Hidden ? "\uE890" : "\uED1A", true, () => SetHidden(row, !c.Hidden));

        var options = new FlyoutShowOptions();
        if (e.TryGetPosition(anchor, out var at)) options.Position = at;
        menu.ShowAt(anchor, options);
    }

    private void MarkUnread(ConversationVM row)
    {
        // Left open, the conversation would be marked read again by the next refresh.
        if (row == _active)
        {
            Select(null);
            CloseThread();
            _host.State.LastConversation = "";
        }
        Act(row, "Marked unread here, but the Mac did not confirm", s => s.MarkUnreadAsync(row.Model));
    }

    private void SetHidden(ConversationVM row, bool hidden)
    {
        if (_session is not { } session) return;
        if (hidden && row == _active)
        {
            Select(null);
            CloseThread();
            _host.State.LastConversation = "";
        }
        session.SetHidden(row.Model, hidden);
        ApplyConversations(session.Conversations);
    }

    /// <summary>Run something that changes the conversation on the Mac. The sidebar has already moved; say so if the Mac refuses.</summary>
    private async void Act(ConversationVM row, string failure, Func<BlipSession, Task> act)
    {
        if (_session is not { } session) return;
        SidebarNotice.IsOpen = false;
        try { await act(session); }
        catch (BridgeOfflineException) { ShowSidebarNotice(row.Title, $"{failure}: the Mac is unreachable."); }
        catch (Exception e) { ShowSidebarNotice(row.Title, $"{failure}: {e.Message.Replace("error: ", "")}"); }
    }

    private void ShowSidebarNotice(string title, string message)
    {
        SidebarNotice.Title = title;
        SidebarNotice.Message = message;
        SidebarNotice.IsOpen = true;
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
        SetActive(row);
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
        SetActive(null);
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
        var text = Composer.Text.ReplaceLineEndings("\n").Trim();     // the box hands back bare carriage returns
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

    private void CopyCode(string chat, string code)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(code);
            if (Clipboard.SetContentWithOptions(data, new ClipboardContentOptions
                { IsAllowedInHistory = false, IsRoamable = false })) return;
        }
        catch (Exception) { /* If the clipboard is busy, show the original message. */ }
        ShowAndActivate();
        OpenById(chat);
        ShowThreadError("Couldn't copy the security code. Copy it from the message.");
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

    public void Quote(ThreadItem item)
    {
        Composer.Text = MessageActions.QuotedDraft(item, Composer.Text.ReplaceLineEndings("\n")).Replace("\n", "\r");
        Composer.SelectionStart = Composer.Text.Length;
        Composer.Focus(FocusState.Programmatic);
    }

    public async void CopyImage(WireAttachment attachment)
    {
        if (_host.Media is not { } media) return;
        try
        {
            // The preview is what is on screen, and a format every Windows app can paste.
            if (await media.PreviewAsync(attachment) is not { } path) return;
            var data = new DataPackage();
            data.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(await StorageFile.GetFileFromPathAsync(path)));
            Clipboard.SetContent(data);
            Clipboard.Flush();
        }
        catch (BridgeOfflineException) { ShowThreadError("The Mac is unreachable, so the picture could not be fetched."); }
        catch (Exception e) { ShowThreadError($"Could not copy that picture: {e.Message.Replace("error: ", "")}"); }
    }

    public void OpenSettings() => OnSettings(this, new RoutedEventArgs());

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

    private void OnFirstRun(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnFirstRun;
        OnSetup(sender, e);
    }

    private async void OnSetup(object sender, RoutedEventArgs e)
    {
        if (_host.Demo) return;
        var dialog = new SetupDialog(_host.Settings) { XamlRoot = Root.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await _host.ApplySettingsAsync(dialog.Result);
        ShowPane();
    }

    private async void OnAbout(object sender, RoutedEventArgs e)
    {
        var assembly = typeof(App).Assembly;
        var version = assembly.GetName().Version?.ToString(3);
        var panel = new StackPanel { Spacing = 10, Width = 380 };
        panel.Children.Add(new TextBlock { Text = $"Version {version}  ·  {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}" });
        panel.Children.Add(new TextBlock { Text = assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright });
        panel.Children.Add(new HyperlinkButton { Content = "trustkeeper.org", NavigateUri = new Uri("https://trustkeeper.org"), Padding = new Thickness(0) });
        panel.Children.Add(new TextBlock
        {
            Text = "WinBlip is an open-source Windows client for iMessage through your Mac, released under the MIT license. It uses the bridge and protocol from Blip, created by Fred Nix and released under the MIT license.",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new HyperlinkButton { Content = "Original Blip project on GitHub", NavigateUri = new Uri("https://github.com/nixfred/blip"), Padding = new Thickness(0) });
        string ownLicense;
        using (var stream = assembly.GetManifestResourceStream("WinBlip.LICENSE")!)
        using (var reader = new StreamReader(stream)) ownLicense = reader.ReadToEnd();
        panel.Children.Add(LicenseNotice("WinBlip license (MIT)", ownLicense));
        panel.Children.Add(LicenseNotice("Blip license", MacSetup.License));
        await new ContentDialog { XamlRoot = Root.XamlRoot, Title = "About WinBlip", CloseButtonText = "Close",
            Content = new ScrollViewer { Content = panel } }.ShowAsync();
    }

    private static Expander LicenseNotice(string header, string text) =>
        new() { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 12 } };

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
