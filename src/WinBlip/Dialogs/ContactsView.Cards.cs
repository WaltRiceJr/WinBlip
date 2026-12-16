using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using WinBlip.Core.Bridge;
using WinBlip.Core.Model;
using WinBlip.Core.Services;

namespace WinBlip.Dialogs;

public sealed partial class ContactsView
{
    private Task ReviewAsync(string handle, StackPanel section) => RunAsync("Checking matching cards\u2026", async ct =>
    {
        section.Children.Clear();
        var result = await Client.MatchesAsync(handle, ct);
        ct.ThrowIfCancellationRequested();
        ShowMatches(result, section);
        if (Section.SelectedIndex != 2)
            section.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0 });
    });

    private void ShowMatches(ContactMatch match, StackPanel? target = null)
    {
        var panel = target ?? Details;
        panel.Children.Add(Heading(TextUtil.PrettyHandle(match.Handle)));
        var cards = match.Candidates.SelectMany(candidate =>
            candidate.Cards.Select(card => (candidate.Name, Card: card))).ToList();
        if (cards.Count == 0)
        {
            panel.Children.Add(Note("No matching card in Mac Contacts."));
            panel.Children.Add(ActionButton("Save as new contact", () => CreateForm(match.Handle)));
            return;
        }
        if (cards.Count > 1)
            panel.Children.Add(Note("Multiple cards share this address. Select the card you want to inspect or export."));
        var select = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        for (int i = 0; i < cards.Count; i++)
        {
            var (name, card) = cards[i];
            select.Items.Add($"{i+1}. {name} \u00b7 {card.SourceName}");
        }
        select.SelectedIndex = 0;
        if (cards.Count > 1) panel.Children.Add(select);
        var chosen = new StackPanel { Spacing = 8 };
        panel.Children.Add(chosen);
        void Render()
        {
            var (name, card) = cards[select.SelectedIndex];
            chosen.Children.Clear();
            chosen.Children.Add(Heading(name));
            var fields = card.MatchCount == 1 ? "1 matching field" : $"{card.MatchCount} matching fields";
            chosen.Children.Add(Note($"{card.SourceName} \u00b7 Account {card.AccountNumber} \u00b7 {fields} \u00b7 {(card.HasPhoto ? "Photo" : "No photo")}"));
            var extra = new StackPanel { Spacing = 8 };
            chosen.Children.Add(ActionButton("View all fields", () => _ = RunAsync("Reading contact details\u2026", async ct =>
            {
                var values = await Client.FieldsAsync(match.Handle, card.Token, ct);
                ct.ThrowIfCancellationRequested();
                extra.Children.Clear();
                if (values.Length == 0) extra.Children.Add(Note("No additional fields."));
                foreach (var field in values)
                {
                    var label = Regex.Replace(field.Key, "([A-Z])", " $1").Trim();
                    if (label.Length > 0) label = char.ToUpperInvariant(label[0]) + label[1..];
                    AddField(label + TextUtil.ContactLabelSuffix(field.Label), field.Value, name, field.Key is "phone" or "email", extra);
                }
            })));
            chosen.Children.Add(extra);
            chosen.Children.Add(ActionButton("Open in Contacts on Mac", () => _ = RunAsync("Opening card\u2026", async ct =>
            {
                await Client.OpenAsync(match.Handle, card.Token, ct);
                ct.ThrowIfCancellationRequested();
                Status.Text = _demo ? "Demo card selected. No Mac was contacted." : "Opened the selected card on the Mac.";
            })));
            var actions = new Grid { ColumnSpacing = 6 };
            actions.ColumnDefinitions.Add(new ColumnDefinition());
            actions.ColumnDefinitions.Add(new ColumnDefinition());
            actions.Children.Add(ActionButton("Copy vCard", () => _ = ExportAsync(match.Handle, card.Token, name, false)));
            var save = ActionButton("Save vCard\u2026", () => _ = ExportAsync(match.Handle, card.Token, name, true));
            Grid.SetColumn(save, 1);
            actions.Children.Add(save);
            chosen.Children.Add(actions);
            chosen.Children.Add(Note("The vCard includes all fields exported by the Mac, possibly including notes and a photo."));
        }
        select.SelectionChanged += (_, _) => { Cancel(); if (select.SelectedIndex >= 0) Render(); };
        Render();
        // The city is tied to a handle, not one of several similarly named contact cards.
        if (match.Candidates.Length == 1)
        {
            var city = Note("");
            panel.Children.Add(ActionButton("Check shared city in Find My", () => _ = RunAsync("Checking existing location sharing\u2026", async ct =>
            {
                var result = await Client.CityAsync(match.Handle, ct);
                ct.ThrowIfCancellationRequested();
                city.Text = result.City is { Length: > 0 } value && result.ExpiresAt > DateTimeOffset.UtcNow
                    ? $"{value} \u00b7 {result.ObservedAt?.ToLocalTime():g}" : "No current shared city available.";
            })));
            panel.Children.Add(city);
        }
    }

    private Task ExportAsync(string handle, string token, string name, bool save) =>
        RunAsync("Getting vCard\u2026", async ct =>
        {
            var bytes = await Client.VCardAsync(handle, token, ct);
            ct.ThrowIfCancellationRequested();
            if (!save) { Copy(Encoding.UTF8.GetString(bytes)); return; }
            var picker = new Windows.Storage.Pickers.FileSavePicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads,
                SuggestedFileName = MediaCache.SafeName(name)
            };
            picker.FileTypeChoices.Add("Contact", [".vcf"]);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;
            ct.ThrowIfCancellationRequested();
            await FileIO.WriteBytesAsync(file, bytes);
            Status.Text = "Saved vCard.";
        });

    private Task AccountsAsync() => RunAsync("Reading contact accounts\u2026", async ct =>
    {
        var sources = await Client.SourcesAsync(ct);
        ct.ThrowIfCancellationRequested();
        Details.Children.Add(Heading("Accounts on this Mac"));
        Details.Children.Add(Note("Counts include separate cards for the same person."));
        if (sources.Length == 0) Details.Children.Add(Note("No readable accounts found. Check Full Disk Access on the Mac."));
        foreach (var source in sources)
            Details.Children.Add(new TextBlock { Text = $"{source.Name}  \u00b7  {(source.Error ?? $"{source.Records:N0} records")}", TextWrapping = TextWrapping.Wrap });
    });

    private void ScanIntro()
    {
        var handles = DirectoryEntry.AuditHandles(_session.Conversations);
        Details.Children.Add(Heading("Review duplicate cards"));
        Details.Children.Add(Note($"Check {handles.Length} addresses from recent conversations and groups, up to 200. " +
            "The Mac looks for multiple cards with the same name or different people sharing an address. No cards will be merged or changed."));
        if (handles.Length == 0) return;
        Details.Children.Add(ActionButton("Scan contacts", () => _ = RunAsync("Checking contacts on the Mac\u2026", async ct =>
        {
            var audit = await Client.AuditAsync(handles, ct);
            ct.ThrowIfCancellationRequested();
            foreach (var match in audit.Conflicts.Concat(audit.Duplicates))
            {
                var title = match.Candidates.Length > 1 ? "Shared address" : "Duplicate cards";
                var entry = Entry($"{title} \u00b7 {string.Join(", ", match.Candidates.Select(c => c.Name))}", match.Handle);
                _issues[entry] = match;
                _entries.Add(entry);
            }
            if (_entries.Count > 0)
            {
                _single = false;
                Details.Children.Clear();
                Layout();
                FilterList();
            }
            Status.Text = $"{audit.HandleCount} checked \u00b7 {audit.NoMatchCount} unsaved \u00b7 Possible duplicates: {audit.Duplicates.Length} \u00b7 Shared addresses: {audit.Conflicts.Length}";
        })));
    }

    private void AddContact(object sender, RoutedEventArgs e) =>
        CreateForm(DirectoryEntry.ValidAddress(Filter.Text.Trim()) ? Filter.Text.Trim() : "");

    private void CreateForm(string handle)
    {
        Cancel();
        _single = true;
        Toolbar.Visibility = Visibility.Collapsed;
        Layout();
        Details.Children.Clear();
        Scroll.ChangeView(null, 0, null, true);
        Details.Children.Add(Heading("New contact"));
        Details.Children.Add(Note(_demo ? "Demo contacts last until you exit the demo." :
            "Save creates a new card in the default Contacts account on your Mac. Existing cards stay unchanged."));
        TextBox Input(string label, int max, string initial = "")
        {
            var input = new TextBox { Header = label, MaxLength = max, Text = initial };
            Details.Children.Add(input);
            return input;
        }
        var first = Input("First name", 160);
        var last = Input("Last name", 160);
        var phone = Input("Mobile phone", 80, handle.Contains('@') ? "" : handle);
        var email = Input("Home email", 254, handle.Contains('@') ? handle : "");
        Details.Children.Add(Note("Enter at least one name and one phone number or email."));
        var save = ActionButton(_demo ? "Save demo contact" : "Save to Mac Contacts", () => _ = SaveAsync(
            new(first.Text.Trim(), last.Text.Trim(), phone.Text.Trim(), email.Text.Trim())));
        save.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        Details.Children.Add(save);
        Details.Children.Add(ActionButton("Cancel", () => { Toolbar.Visibility = Visibility.Visible; LoadSection(); }));
        first.Focus(FocusState.Programmatic);
    }

    private async Task SaveAsync(ContactDraft draft)
    {
        if (_saving) return;
        _saving = true;
        IsEnabled = false;
        var created = false;
        try
        {
            await RunAsync("Saving contact\u2026", async ct =>
            {
                await Client.CreateAsync(draft, ct);
                created = true;
            });
        }
        finally { _saving = false; IsEnabled = true; }
        if (!created) return;
        Toolbar.Visibility = Visibility.Visible;
        _session.RequestRefresh();
        _directory = null;
        _saved = draft;
        if (Section.SelectedIndex == 0) LoadSection();
        else Section.SelectedIndex = 0;
    }
}
