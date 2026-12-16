using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinBlip.Core.Bridge;
using WinBlip.Core.Services;
using WinBlip.Services;

namespace WinBlip.Dialogs;

/// <summary>Where the Mac is, and the handful of behaviours worth a switch.</summary>
public sealed class SettingsDialog : ContentDialog
{
    private readonly AppHost _host;
    private readonly AppSettings _draft;
    private readonly TextBox _hostBox, _userBox, _keyBox;
    private readonly NumberBox _portBox;
    private readonly ComboBox _transport;
    private readonly TextBlock _testResult, _fingerprint, _cacheSize;
    private readonly Button _testButton;

    /// <summary>The edited settings, valid after the dialog closes with Primary.</summary>
    public AppSettings Result => _draft;

    public SettingsDialog(AppHost host, bool showMessages = false)
    {
        _host = host;
        _draft = host.Settings.Clone();
        Title = "Settings";
        PrimaryButtonText = "Save";
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Primary;
        Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"];

        Resources["ContentDialogMaxWidth"] = 800d;
        Resources["ContentDialogMaxHeight"] = 740d;
        var layout = new Grid { ColumnSpacing = 18, RowSpacing = 10 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        var sidebar = new ListView { Width = 172, SelectionMode = ListViewSelectionMode.Single };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(sidebar, "Settings sections");
        var compact = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(compact, "Settings section");
        Grid.SetColumnSpan(compact, 2);
        Grid.SetRow(sidebar, 1);
        var pages = new Grid();
        Grid.SetRow(pages, 1);
        layout.Children.Add(sidebar);
        layout.Children.Add(compact);
        layout.Children.Add(pages);

        StackPanel Section(string name, string glyph)
        {
            var entry = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            entry.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16 });
            entry.Children.Add(new TextBlock { Text = name });
            sidebar.Items.Add(entry);
            compact.Items.Add(name);
            var page = new StackPanel { Spacing = 12, Padding = new Thickness(0, 0, 16, 12) };
            page.Children.Add(Heading(name));
            pages.Children.Add(new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            return page;
        }

        var panel = Section("Connection", "\uE774");
        if (host.Demo)
            panel.Children.Add(Note("This is the demo: the conversations are invented and the connection settings are not used."));
        _hostBox = new TextBox { Header = "Address", PlaceholderText = "my-mac.local, a Tailscale name, or an IP", Text = _draft.Host };
        _userBox = new TextBox { Header = "User name on the Mac", PlaceholderText = "the short account name", Text = _draft.User };
        _portBox = new NumberBox { Header = "Port", Value = _draft.Port, Minimum = 1, Maximum = 65535, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden, Width = 100, HorizontalAlignment = HorizontalAlignment.Left };
        _keyBox = new TextBox { Header = "Private key", Text = _draft.KeyPath };
        _transport = new ComboBox { Header = "Connection", HorizontalAlignment = HorizontalAlignment.Stretch };
        _transport.Items.Add(new ComboBoxItem { Content = "Built-in SSH (one shared connection, fastest)", Tag = "builtin" });
        _transport.Items.Add(new ComboBoxItem { Content = "System ssh.exe (honours ~/.ssh/config, slower)", Tag = "ssh" });
        _transport.SelectedIndex = _draft.Transport == "ssh" ? 1 : 0;
        panel.Children.Add(_hostBox);
        panel.Children.Add(_userBox);
        panel.Children.Add(_portBox);
        panel.Children.Add(_keyBox);
        panel.Children.Add(_transport);

        _testButton = new Button { Content = "Test connection" };
        _testButton.Click += async (_, _) => await TestAsync();
        _testResult = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 };
        panel.Children.Add(_testButton);
        panel.Children.Add(_testResult);

        _fingerprint = Note("");
        var forget = new HyperlinkButton { Content = "Forget the saved host key", Padding = new Thickness(0) };
        forget.Click += (_, _) => { _draft.HostKeyFingerprint = ""; ShowFingerprint(); };
        panel.Children.Add(_fingerprint);
        panel.Children.Add(forget);
        ShowFingerprint();

        panel = Section("Notifications", "\uEA8F");
        panel.Children.Add(Toggle("Show a notification for new messages", _draft.Notifications, v => _draft.Notifications = v));
        panel.Children.Add(Toggle("Include the message text", _draft.NotificationPreview, v => _draft.NotificationPreview = v));
        panel.Children.Add(Toggle("Keep running in the notification area when the window is closed", _draft.CloseToTray, v => _draft.CloseToTray = v));

        panel = Section("Privacy", "\uE72E");
        panel.Children.Add(Toggle("Hide conversations Messages filed as spam", _draft.HideSpam, v => _draft.HideSpam = v));
        panel.Children.Add(Toggle("Hide unknown senders", _draft.HideUnknown, v => _draft.HideUnknown = v));
        panel.Children.Add(Note("These filters apply to conversations and message search."));
        panel.Children.Add(Toggle("Automatically preview web links", _draft.AutoLinkPreviews, v => _draft.AutoLinkPreviews = v));
        panel.Children.Add(Note("Fetching a preview shares your IP address with the site and its image host. Leave this off to load previews individually. Cards from Messages always appear."));
        panel = Section("Messages", "\uE8BD");
        panel.Children.Add(Toggle("Tapbacks (right-click a bubble)", _draft.Tapbacks, v => _draft.Tapbacks = v));
        panel.Children.Add(Toggle("Inline replies (right-click a bubble)", _draft.Replies, v => _draft.Replies = v));
        panel.Children.Add(Toggle("Undo Send (direct iMessage text, within two minutes)", _draft.Unsend, v => _draft.Unsend = v));
        panel.Children.Add(Note("Tapbacks, replies and Undo Send press Messages' own buttons on the Mac through Accessibility. They take a few seconds and briefly bring Messages forward there."));
        panel.Children.Add(Toggle("Mark a conversation read on the Mac when I open it here", _draft.PushReadOnOpen, v => _draft.PushReadOnOpen = v));
        panel.Children.Add(Note("Off: opening a conversation clears its dot on this PC only, and no read receipt is sent. On: Messages on the Mac opens the conversation, which syncs to your phone and sends a receipt if you have receipts enabled."));

        panel = Section("Storage", "\uEDA2");
        _cacheSize = Note("");
        var clear = new Button { Content = "Clear cached photos and attachments" };
        clear.Click += (_, _) => { host.Media?.Clear(); ShowCacheSize(); };
        panel.Children.Add(_cacheSize);
        panel.Children.Add(clear);
        ShowCacheSize();

        sidebar.SelectionChanged += (_, _) =>
        {
            if (sidebar.SelectedIndex < 0) return;
            compact.SelectedIndex = sidebar.SelectedIndex;
            for (int i = 0; i < pages.Children.Count; i++)
                pages.Children[i].Visibility = i == sidebar.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        };
        compact.SelectionChanged += (_, _) => sidebar.SelectedIndex = compact.SelectedIndex;
        sidebar.SelectedIndex = showMessages ? compact.Items.IndexOf("Messages") : 0;
        void Resize()
        {
            if (XamlRoot is null) return;
            layout.Width = Math.Clamp(XamlRoot.Size.Width - 100, 220, 690);
            layout.Height = Math.Clamp(XamlRoot.Size.Height - 220, 160, 470);
            var narrow = layout.Width < 550;
            sidebar.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            compact.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumn(pages, narrow ? 0 : 1);
            Grid.SetColumnSpan(pages, narrow ? 2 : 1);
        }
        void OnResize(XamlRoot sender, XamlRootChangedEventArgs args) => Resize();
        XamlRoot? window = null;
        Loading += (_, _) => { Resize(); window = XamlRoot; window.Changed += OnResize; };
        Unloaded += (_, _) => { if (window is not null) window.Changed -= OnResize; };
        Content = layout;
        PrimaryButtonClick += (_, _) => Collect();
    }

    private static TextBlock Heading(string text) => new()
    {
        Text = text,
        Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
        Margin = new Thickness(0, 10, 0, 0),
    };

    private static TextBlock Note(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
    };

    private static ToggleSwitch Toggle(string label, bool value, Action<bool> set)
    {
        var toggle = new ToggleSwitch { Header = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, HorizontalAlignment = HorizontalAlignment.Stretch, IsOn = value, OnContent = "On", OffContent = "Off" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, label);
        toggle.Toggled += (_, _) => set(toggle.IsOn);
        return toggle;
    }

    private void Collect()
    {
        _draft.Host = _hostBox.Text.Trim();
        _draft.User = _userBox.Text.Trim();
        _draft.Port = double.IsNaN(_portBox.Value) ? 22 : (int)_portBox.Value;
        _draft.KeyPath = _keyBox.Text.Trim();
        _draft.Transport = (_transport.SelectedItem as ComboBoxItem)?.Tag as string ?? "builtin";
        // user@host typed into the address box is what most people will try first.
        if (_draft.Host.Contains('@'))
        {
            var at = _draft.Host.IndexOf('@');
            if (_draft.User.Length == 0) _draft.User = _draft.Host[..at];
            _draft.Host = _draft.Host[(at + 1)..];
        }
    }

    private void ShowFingerprint() =>
        _fingerprint.Text = _draft.HostKeyFingerprint.Length > 0
            ? $"Trusted host key: SHA256:{_draft.HostKeyFingerprint}"
            : "No host key saved yet: the Mac's key is trusted and remembered the first time it connects.";

    private void ShowCacheSize()
    {
        var bytes = _host.Media?.SizeOnDisk() ?? 0;
        _cacheSize.Text = $"Contact photos and attachments from conversations you opened are kept on this PC ({bytes / 1048576.0:0.#} MB). Message text never is.";
    }

    private async Task TestAsync()
    {
        Collect();
        _hostBox.Text = _draft.Host;
        _userBox.Text = _draft.User;
        if (_draft.Host.Length == 0 || _draft.User.Length == 0)
        {
            _testResult.Text = "Enter the Mac's address and your user name on it first.";
            return;
        }
        _testButton.IsEnabled = false;
        _testResult.Text = "Connecting…";
        string? learned = null;
        var transport = AppHost.CreateTransport(_draft, fp => learned = fp);
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await transport.ConnectAsync(limit.Token);
            var ping = await transport.ExecAsync("ping", [], default, TimeSpan.FromSeconds(12), limit.Token);
            var confined = System.Text.Encoding.UTF8.GetString(ping.Stdout).Trim() == "pong";
            var chats = await transport.ExecAsync("imsg", ["--json", "chats", "1"], default, TimeSpan.FromSeconds(20), limit.Token);
            if (learned is not null) { _draft.HostKeyFingerprint = learned; ShowFingerprint(); }
            if (chats.Ok)
            {
                _testResult.Text = confined
                    ? "Connected. The key is confined to the Blip bridge tools, and Messages is readable."
                    : "Connected, and Messages is readable. Note: this key gets a full shell on the Mac; the setup script enrols one that can only run the bridge tools.";
            }
            else
            {
                var why = chats.ErrorLine("imsg failed");
                _testResult.Text = why.Contains("not found", StringComparison.OrdinalIgnoreCase) || why.Contains("No such file", StringComparison.OrdinalIgnoreCase)
                    ? $"Connected, but the bridge tools are not installed on the Mac ({why}). Choose Set up a Mac from the main menu."
                    : $"Connected, but the Mac could not read Messages: {why}. Grant Full Disk Access to /usr/libexec/sshd-keygen-wrapper in System Settings on the Mac.";
            }
        }
        catch (OperationCanceledException) { _testResult.Text = "Timed out. Is the Mac awake and on the network?"; }
        catch (Exception e) { _testResult.Text = e.Message; }
        finally
        {
            await transport.DisposeAsync();
            _testButton.IsEnabled = true;
        }
    }
}
