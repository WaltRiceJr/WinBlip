using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinBlip.Core.Bridge;
using WinBlip.Core.Model;

namespace WinBlip.Dialogs;

/// <summary>Pick who to write to: a name from the Mac's Contacts, or a number or address typed out.</summary>
public sealed class NewConversationDialog : ContentDialog
{
    private sealed record Choice(string Name, string Handle, string Label)
    {
        public override string ToString() => Name.Length > 0 ? $"{Name}  ·  {TextUtil.PrettyHandle(Handle)}{Label}" : TextUtil.PrettyHandle(Handle);
    }

    private readonly BridgeClient _bridge;
    private readonly TextBox _to;
    private readonly ListView _results;
    private readonly TextBlock _hint;
    private CancellationTokenSource? _search;

    public string? Handle { get; private set; }
    public string Query => _to.Text.Trim();
    public string? DisplayName { get; private set; }

    public NewConversationDialog(BridgeClient bridge)
    {
        _bridge = bridge;
        Title = "New message";
        PrimaryButtonText = "Start";
        SecondaryButtonText = "Contacts";
        CloseButtonText = "Cancel";
        DefaultButton = ContentDialogButton.Primary;
        IsPrimaryButtonEnabled = false;
        Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"];

        _to = new TextBox { Header = "To", PlaceholderText = "Name, phone number or email" };
        _to.TextChanged += (_, _) => OnTyped();
        _results = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 260 };
        _results.SelectionChanged += (_, _) =>
        {
            if (_results.SelectedItem is not Choice c) return;
            Handle = c.Handle;
            DisplayName = c.Name;
            IsPrimaryButtonEnabled = true;
        };
        _hint = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            Text = "Names are looked up in Contacts on the Mac.",
        };

        var panel = new StackPanel { Spacing = 8, Width = 380 };
        panel.Children.Add(_to);
        panel.Children.Add(_results);
        panel.Children.Add(_hint);
        Content = panel;
        Opened += (_, _) => _to.Focus(FocusState.Programmatic);
    }

    private async void OnTyped()
    {
        var text = _to.Text.Trim();
        _search?.Cancel();
        var cts = _search = new CancellationTokenSource();
        _results.SelectedItem = null;

        // Something that is already an address can be used as typed.
        var typed = AsHandle(text);
        Handle = typed;
        DisplayName = null;
        IsPrimaryButtonEnabled = typed is not null;

        if (text.Length < 2) { _results.Items.Clear(); return; }
        try
        {
            await Task.Delay(280, cts.Token);       // let the typing settle before asking the Mac
            var contacts = await _bridge.FindContactsAsync(text, cts.Token);
            if (cts.IsCancellationRequested) return;
            _results.Items.Clear();
            foreach (var c in contacts)
            {
                foreach (var p in c.Phones ?? [])
                    if (AsHandle(p.Number ?? "") is { } h) _results.Items.Add(new Choice(c.Name ?? "", h, TextUtil.ContactLabelSuffix(p.Label)));
                foreach (var e in c.Emails ?? [])
                    if (!string.IsNullOrWhiteSpace(e.Address)) _results.Items.Add(new Choice(c.Name ?? "", e.Address!.Trim(), TextUtil.ContactLabelSuffix(e.Label)));
            }
            _hint.Text = _results.Items.Count == 0 && typed is null
                ? "No contact matches. Type a full phone number or email address to write to someone new."
                : "Names are looked up in Contacts on the Mac.";
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { _hint.Text = $"Contacts could not be searched: {e.Message}"; }
    }

    /// <summary>A phone number or email the Mac can send to, or null when the text is neither.</summary>
    public static string? AsHandle(string text)
    {
        text = text.Trim();
        if (text.Contains('@')) return text.Contains('.') && !text.Contains(' ') && text.Length <= 254 ? text : null;
        var digits = new string([.. text.Where(char.IsDigit)]);
        if (digits.Length < 7 || digits.Length > 15 || text.Any(c => char.IsLetter(c))) return null;
        if (text.StartsWith('+')) return "+" + digits;
        // A bare national number: assume this PC's own country when that is +1.
        var region = RegionInfo.CurrentRegion.TwoLetterISORegionName;
        if (region is "US" or "CA")
        {
            if (digits.Length == 10) return "+1" + digits;
            if (digits.Length == 11 && digits[0] == '1') return "+" + digits;
        }
        return digits;
    }
}
