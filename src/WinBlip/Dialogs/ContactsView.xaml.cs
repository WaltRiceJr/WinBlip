using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using WinBlip.Core.Bridge;
using WinBlip.Core.Model;
using WinBlip.Core.Services;
using WinBlip.Core.Wire;
using WinBlip.ViewModels;

namespace WinBlip.Dialogs;

public sealed partial class ContactsView : UserControl
{
    private BlipSession _session = null!;
    private ContactClient Client => _session.Bridge.Contacts;
    private ContentDialog _dialog = null!;
    private Conversation? _chat;
    private MediaCache? _media;
    private nint _hwnd;
    private bool _demo, _narrow, _showDetail, _single, _saving;
    private CancellationTokenSource? _request;
    private ContactDraft? _saved;
    private List<DirectoryEntry>? _directory;
    private List<DirectoryEntry> _entries = [];
    private readonly Dictionary<DirectoryEntry, ContactMatch> _issues = [];
    public string? Handle { get; private set; }
    public string? DisplayName { get; private set; }

    public ContactsView() => InitializeComponent();

    public async Task ShowAsync(Window owner, XamlRoot root, BlipSession session, MediaCache? media,
        bool demo, Conversation? chat, string query = "")
    {
        _session = session;
        _media = media;
        _chat = chat;
        _demo = demo;
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        _dialog = new ContentDialog
        {
            XamlRoot = root, Content = this, Title = demo ? "Contacts (demo)" : "Contacts",
            CloseButtonText = "Close", Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"]
        };
        _dialog.Resources["ContentDialogMaxWidth"] = 940d;
        _dialog.Resources["ContentDialogMaxHeight"] = 840d;
        _dialog.Closing += (_, args) => { if (_saving) args.Cancel = true; };
        ChatSection.Visibility = chat is null ? Visibility.Collapsed : Visibility.Visible;
        ChatSection.Content = chat?.IsGroup == true ? "Group participants" : "This conversation";
        void Resize(XamlRoot sender, XamlRootChangedEventArgs? args)
        {
            Width = Math.Clamp(root.Size.Width - 104, 196, 840);
            Height = Math.Clamp(root.Size.Height - 220, 180, 580);
            _narrow = Width < 590;
            NewLabel.Visibility = Width < 420 ? Visibility.Collapsed : Visibility.Visible;
            Layout();
        }
        Resize(root, null);
        root.Changed += Resize;
        _dialog.Opened += (_, _) =>
        {
            Section.SelectedIndex = chat is null ? 0 : 2;
            if (query.Length > 0) Filter.Text = query;
        };
        try { await _dialog.ShowAsync(); }
        finally { root.Changed -= Resize; _request?.Cancel(); }
    }

    private void Layout()
    {
        var list = !_single && (!_narrow || !_showDetail);
        Browser.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        Card.Visibility = _single || !_narrow || _showDetail ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = _narrow && _showDetail && !_single ? Visibility.Visible : Visibility.Collapsed;
        ListColumn.Width = _narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(Math.Clamp(Width * .34, 220, 286));
        Grid.SetColumn(Card, list ? 1 : 0);
        Grid.SetColumnSpan(Card, list ? 1 : 2);
        Grid.SetColumnSpan(Browser, _narrow ? 2 : 1);
    }

    private void Cancel()
    {
        _request?.Cancel();
        _request = null;
        Spinner.IsActive = false;
        Status.Text = "";
    }

    private async Task RunAsync(string status, Func<CancellationToken, Task> work)
    {
        Cancel();
        using var request = new CancellationTokenSource();
        _request = request;
        Status.Text = status;
        Spinner.IsActive = true;
        try
        {
            await work(request.Token);
            if (_request == request && Status.Text == status) Status.Text = "";
        }
        catch (Exception ex)
        {
            if (_request == request) Status.Text = ex.Message;
        }
        finally
        {
            if (_request == request) { Spinner.IsActive = false; _request = null; }
        }
    }

    private void SectionChanged(object sender, SelectionChangedEventArgs e) => LoadSection();
    private void Refresh(object sender, RoutedEventArgs e) { _directory = null; LoadSection(); }

    private void LoadSection()
    {
        Cancel();
        _single = Section.SelectedIndex >= 3;
        _showDetail = false;
        _entries = [];
        _issues.Clear();
        Filter.Text = "";
        People.ItemsSource = null;
        Count.Text = "";
        Details.Children.Clear();
        Layout();
        switch (Section.SelectedIndex)
        {
            case 0:
            case 1:
                _ = LoadDirectoryAsync();
                break;
            case 2 when _chat is not null:
                var ids = _chat.IsGroup ? _chat.Participants : new[] { _chat.Id };
                _entries = ids.Select(h => Entry(_chat.IsGroup ? _chat.ParticipantNames.GetValueOrDefault(h) : _chat.Title, h)).ToList();
                FilterList();
                if (_entries.Count == 1) People.SelectedIndex = 0;
                break;
            case 3: ScanIntro(); break;
            case 4: _ = AccountsAsync(); break;
        }
    }

    private static DirectoryEntry Entry(string? name, string handle) => new(new WireContact
    {
        Name = string.IsNullOrWhiteSpace(name) ? TextUtil.PrettyHandle(handle) : name,
        Phones = handle.Contains('@') ? [] : [new WirePhone { Number = handle }],
        Emails = handle.Contains('@') ? [new WireEmail { Address = handle }] : []
    });

    private Task LoadDirectoryAsync() => RunAsync("Loading contacts from the Mac\u2026", async ct =>
    {
        if (_directory is null)
        {
            WireContact[] contacts;
            try { contacts = await Client.DirectoryAsync(ct); }
            catch when (_saved is not null && !ct.IsCancellationRequested)
            {
                _saved = null;
                Status.Text = "Contact saved. Refresh to reload the directory.";
                return;
            }
            ct.ThrowIfCancellationRequested();
            _directory = contacts.Select(c => new DirectoryEntry(c)).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        _entries = Section.SelectedIndex == 1
            ? _directory.OrderByDescending(e => e.Contact.Modified).Take(50).ToList() : _directory;
        FilterList();
        if (_saved is { } draft)
        {
            _saved = null;
            var saved = _entries.FirstOrDefault(e => e.Addresses.Any(a => a.Value.Equals(draft.Handle, StringComparison.OrdinalIgnoreCase)));
            if (saved is not null)
            {
                People.SelectedItem = saved;
                People.ScrollIntoView(saved);
            }
            Status.Text = _demo ? "Demo contact saved." : "Contact saved on the Mac.";
        }
        else Filter.Focus(FocusState.Programmatic);
    });

    private void FilterChanged(object sender, TextChangedEventArgs e)
    {
        if (_entries.Count == 0 || _single) return;
        Cancel();
        FilterList();
    }
    private void FilterList()
    {
        var text = Filter.Text.Trim();
        var matches = text.Length == 0 ? _entries : _entries.Where(e => e.Matches(text)).ToList();
        People.ItemsSource = matches;
        Count.Text = matches.Count == 1 ? "1 contact" : $"{matches.Count:N0} contacts";
        if (_single) return;
        if (!_narrow && matches.Count > 0) People.SelectedIndex = 0;
        else if (matches.Count == 0)
        {
            Details.Children.Clear();
            Details.Children.Add(Note("No matching contacts. Use New contact to add someone."));
            if (_request is null) Status.Text = "";
        }
    }

    private void Selected(object sender, SelectionChangedEventArgs e)
    {
        if (People.SelectedItem is not DirectoryEntry entry) return;
        Cancel();
        _showDetail = true;
        _single = false;
        Layout();
        Scroll.ChangeView(null, 0, null, true);
        Details.Children.Clear();
        if (_issues.TryGetValue(entry, out var issue)) { ShowMatches(issue); return; }
        var picture = new PersonPicture { Width = 72, Height = 72, DisplayName = entry.Name, HorizontalAlignment = HorizontalAlignment.Center };
        Details.Children.Add(picture);
        if (entry.Addresses.FirstOrDefault() is { } first && _media is not null)
            _ = LoadAvatarAsync(picture, first.Value);
        Details.Children.Add(Heading(entry.Name, true));
        var info = new[] { entry.Contact.Nick, entry.Contact.Title, entry.Contact.Org }
            .Where(value => !string.IsNullOrWhiteSpace(value) && value != entry.Name);
        var subtitle = string.Join(" \u00b7 ", info);
        if (subtitle.Length > 0) Details.Children.Add(Note(subtitle));
        if (entry.Addresses.Count == 0) Details.Children.Add(Note("No phone number or email on this card."));
        foreach (var address in entry.Addresses)
        {
            var handle = address.Value;
            AddField(address.Label, handle, entry.Name, true);
        }
        var valid = entry.Addresses.Where(a => DirectoryEntry.ValidAddress(a.Value)).ToList();
        if (valid.Count == 0) return;
        var choice = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, Header = "Find cards by" };
        foreach (var a in valid) choice.Items.Add(a.Value);
        choice.SelectedIndex = 0;
        if (valid.Count > 1) Details.Children.Add(choice);
        var section = new StackPanel { Spacing = 10 };
        choice.SelectionChanged += (_, _) => { Cancel(); section.Children.Clear(); };
        Details.Children.Add(ActionButton("Review Mac cards", () => _ = ReviewAsync((string)choice.SelectedItem, section)));
        Details.Children.Add(section);
        if (Section.SelectedIndex == 2 && valid.Count == 1)
            _ = ReviewAsync(valid[0].Value, section);
    }

    private async Task LoadAvatarAsync(PersonPicture picture, string handle)
    {
        try
        {
            var path = await _media!.AvatarAsync(handle, false);
            if (path is not null && Details.Children.Contains(picture)) picture.ProfilePicture = Imaging.FromFile(path, 144);
        }
        catch (Exception) { /* Initials are available offline. */ }
    }

    private void Back(object sender, RoutedEventArgs e)
    {
        Cancel();
        _showDetail = false;
        Details.Children.Clear();
        People.SelectedItem = null;
        Layout();
        Filter.Focus(FocusState.Programmatic);
    }

    private void AddField(string label, string value, string? name = null, bool address = false, StackPanel? panel = null)
    {
        var block = new StackPanel { Spacing = 3 };
        block.Children.Add(Note(label));
        var line = new Grid { ColumnSpacing = 6 };
        line.ColumnDefinitions.Add(new ColumnDefinition());
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Center });
        var copy = IconButton("Copy " + label, "\uE8C8", () => Copy(value));
        Grid.SetColumn(copy, 2);
        line.Children.Add(copy);
        if (address && DirectoryEntry.ValidAddress(value) && NewConversationDialog.AsHandle(value) is { } handle)
        {
            var message = IconButton("Message " + value, "\uE8BD", () =>
            {
                Handle = handle; DisplayName = name; _dialog.Hide();
            });
            Grid.SetColumn(message, 1);
            line.Children.Add(message);
        }
        block.Children.Add(line);
        (panel ?? Details).Children.Add(block);
    }

    private void Copy(string value)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(value);
            Clipboard.SetContent(package);
            Status.Text = "Copied to clipboard.";
        }
        catch (Exception) { Status.Text = "The clipboard is unavailable."; }
    }

    private static TextBlock Heading(string text, bool center = false) => new()
    {
        Text = text, FontSize = 19, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
        TextAlignment = center ? TextAlignment.Center : TextAlignment.Left, IsTextSelectionEnabled = true
    };
    private static TextBlock Note(string text) => new()
    {
        Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap,
        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
    };
    private static Button ActionButton(string label, Action action)
    {
        var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
        button.Click += (_, _) => action();
        return button;
    }
    private static Button IconButton(string label, string glyph, Action action)
    {
        var button = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 15 },
            Padding = new Thickness(7), Style = (Style)Application.Current.Resources["SubtleButtonStyle"] };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        button.Click += (_, _) => action();
        return button;
    }
}
