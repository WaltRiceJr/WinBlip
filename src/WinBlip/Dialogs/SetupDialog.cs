using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Renci.SshNet.Common;
using WinBlip.Core.Services;

namespace WinBlip.Dialogs;

public sealed class SetupDialog : ContentDialog
{
    private enum Step { Address, Trust, Install, Permissions, Ready }
    private Step _step;
    private readonly AppSettings _saved;
    private readonly StackPanel _page = new() { Spacing = 12 };
    private readonly TextBox _address = new() { Header = "Mac name or IP address", PlaceholderText = "my-mac.local" };
    private readonly TextBox _user = new() { Header = "Mac account name", PlaceholderText = "Short name from whoami in Terminal" };
    private readonly NumberBox _port = new() { Header = "SSH port", Minimum = 1, Maximum = 65535, Width = 110, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly PasswordBox _password = new() { Header = "Mac login password" };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _progress = new() { Visibility = Visibility.Collapsed, IsIndeterminate = true };
    private CancellationTokenSource? _operation;
    public AppSettings Result { get; }

    public SetupDialog(AppSettings saved)
    {
        _saved = saved;
        Result = saved.Clone();
        Result.KeyPath = AppPaths.DefaultKeyPath;
        Result.Transport = "builtin";
        _address.Text = saved.Host;
        _user.Text = saved.User;
        _port.Value = saved.Port;
        Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"];
        CloseButtonText = "Cancel";
        var panel = new StackPanel { Width = 406, Spacing = 12, Children = { _page, _progress, _status } };
        Content = new ScrollViewer { Content = panel, Padding = new Thickness(0, 0, 14, 0) };
        PrimaryButtonClick += Advance;
        SecondaryButtonClick += (_, args) => { args.Cancel = true; ShowStep(Step.Address); };
        Closing += (_, args) =>
        {
            if (_operation == null) return;
            args.Cancel = true;
            _operation.Cancel();
        };
        ShowStep(Step.Address);
    }

    private void Note(string text) => _page.Children.Add(new TextBlock
        { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });

    private void ShowStep(Step step)
    {
        _step = step;
        _page.Children.Clear();
        _status.Text = "";
        _password.Password = "";
        SecondaryButtonText = step is Step.Address or Step.Ready ? "" : "Start over";
        switch (step)
        {
            case Step.Address:
                Title = "Connect your Mac";
                Note("Sign in to Messages and keep the Mac awake. In System Settings → General → Sharing, turn on Remote Login for your account.");
                Note("Use the address shown under Remote Login. Both devices must be on the same network or connected through a VPN such as Tailscale.");
                _page.Children.Add(_address);
                _page.Children.Add(_user);
                _page.Children.Add(_port);
                PrimaryButtonText = "Find Mac";
                break;
            case Step.Trust:
                Title = "Verify your Mac";
                Note($"Before trusting {Result.Host}, compare its SSH fingerprint with the output of this command in Terminal on your Mac.");
                Note("for key in /etc/ssh/ssh_host_*_key.pub; do ssh-keygen -lf \"$key\"; done");
                Note("SHA256:" + Result.HostKeyFingerprint);
                Note("Continue only if a fingerprint matches. WinBlip will remember it for future connections.");
                PrimaryButtonText = "Trust Mac";
                break;
            case Step.Install:
                Title = "Install the Blip bridge";
                Note($"WinBlip will connect as {Result.User}@{Result.Host} and install Fred Nix’s Blip tools in ~/.blip/bin if missing. An existing bridge stays in place.");
                Note("Setup adds a dedicated public key to ~/.ssh/authorized_keys, restricted to the bridge. Your password is used for this login only and is never saved.");
                _page.Children.Add(_password);
                PrimaryButtonText = "Install";
                break;
            case Step.Permissions:
                Title = "Allow access to Messages";
                Note("On the Mac, open System Settings → Privacy & Security → Full Disk Access. Click + and press Command + Shift + G. Enter this path and turn the entry on.");
                Note("/usr/libexec/sshd-keygen-wrapper");
                Note("This grants SSH sessions broad access to files on the Mac. Limit Remote Login to trusted accounts.");
                Note("WinBlip will check that it can read the conversation list without sending a message.");
                PrimaryButtonText = "Check access";
                break;
            case Step.Ready:
                Title = "Your Mac is connected";
                Note($"WinBlip can read Messages on {Result.Host}. Choose Finish to save this connection.");
                Note("When you first send a message, click Allow on the Mac within two minutes so sshd-keygen-wrapper can control Messages.");
                Note("For optional features such as tapbacks, also grant the same helper Accessibility access in Privacy & Security.");
                PrimaryButtonText = "Finish";
                break;
        }
    }

    private async void Advance(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_step == Step.Ready) return;
        args.Cancel = true;
        if (_operation != null) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        _operation = limit;
        _page.IsHitTestVisible = IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = false;
        _progress.Visibility = Visibility.Visible;
        _status.Text = "";
        try
        {
            var ct = limit.Token;
            switch (_step)
            {
                case Step.Address:
                    Result.Host = _address.Text.Trim();
                    Result.User = _user.Text.Trim();
                    if (Result.Host.Length == 0 || Result.Host.Any(char.IsWhiteSpace) || Result.Host.Contains('@') ||
                        Result.User.Length == 0 || Result.User.Any(char.IsWhiteSpace) || !double.IsInteger(_port.Value))
                        throw new ArgumentException("Enter a host, a separate short account name and a whole port number.");
                    Result.Port = (int)_port.Value;
                    Result.HostKeyFingerprint = string.Equals(Result.Host, _saved.Host, StringComparison.OrdinalIgnoreCase)
                        && Result.Port == _saved.Port ? _saved.HostKeyFingerprint : "";
                    _status.Text = "Contacting the Mac…";
                    Result.HostKeyFingerprint = await MacSetup.ProbeAsync(Result.ToSshOptions(), ct);
                    ShowStep(Step.Trust);
                    break;
                case Step.Trust:
                    _status.Text = "Checking for an existing pairing…";
                    ShowStep(await MacSetup.PairedAsync(Result.ToSshOptions(), ct) ? Step.Permissions : Step.Install);
                    break;
                case Step.Install:
                    if (_password.Password.Length == 0) throw new ArgumentException("Enter your Mac login password.");
                    _status.Text = "Installing the bridge and checking the dedicated key…";
                    var install = MacSetup.InstallAsync(Result.ToSshOptions(), _password.Password, ct);
                    _password.Password = "";
                    await install;
                    if (!await MacSetup.PairedAsync(Result.ToSshOptions(), ct))
                        throw new IOException("The Mac did not accept the restricted key. Check ~/.ssh/authorized_keys and retry.");
                    ShowStep(Step.Permissions);
                    break;
                case Step.Permissions:
                    _status.Text = "Checking Messages access…";
                    await MacSetup.CheckAsync(Result.ToSshOptions(), ct);
                    ShowStep(Step.Ready);
                    break;
            }
        }
        catch (OperationCanceledException) { _status.Text = "Setup stopped. Check that the Mac is awake and try again."; }
        catch (SshAuthenticationException) { _status.Text = "Login failed. Check your Mac account name, password and Remote Login permissions."; }
        catch (Exception e) { _status.Text = e.Message; }
        finally
        {
            _operation = null;
            _progress.Visibility = Visibility.Collapsed;
            _page.IsHitTestVisible = IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = true;
        }
    }
}
