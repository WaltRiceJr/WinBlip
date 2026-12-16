using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinBlip.Core.Model;
using WinBlip.Core.Services;
using WinBlip.Core.Wire;

namespace WinBlip.Dialogs;

public sealed class MessageSearchDialog : ContentDialog
{
    private readonly BlipSession _session;
    private readonly Conversation? _scope;
    private readonly TextBox _query = new() { PlaceholderText = "Find words in messages" };
    private readonly CheckBox _onlyHere = new();
    private readonly ListView _results = new() { MaxHeight = 300, SelectionMode = ListViewSelectionMode.Single };
    private readonly TextBlock _status = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private CancellationTokenSource? _search;
    public WireMessage? Hit => (_results.SelectedItem as StackPanel)?.Tag as WireMessage;

    public MessageSearchDialog(BlipSession session, Conversation? scope, string initial)
    {
        _session = session;
        _scope = scope;
        Title = "Search messages";
        Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"];
        PrimaryButtonText = "Open conversation";
        CloseButtonText = "Cancel";
        IsPrimaryButtonEnabled = false;
        DefaultButton = ContentDialogButton.Primary;
        var panel = new StackPanel { Spacing = 8, Width = 430 };
        panel.Children.Add(_query);
        if (scope is not null)
        {
            _onlyHere.Content = $"Only in {scope.Title}";
            _onlyHere.IsChecked = true;
            panel.Children.Add(_onlyHere);
        }
        panel.Children.Add(_status);
        panel.Children.Add(_results);
        Content = panel;
        _query.Text = initial;
        _query.TextChanged += (_, _) => Search();
        _onlyHere.Click += (_, _) => Search();
        _results.SelectionChanged += (_, _) => IsPrimaryButtonEnabled = Hit is not null;
        Opened += (_, _) => { _query.Focus(FocusState.Programmatic); _query.SelectAll(); Search(); };
        Closed += (_, _) => _search?.Cancel();
    }

    private async void Search()
    {
        _search?.Cancel();
        using var request = new CancellationTokenSource();
        _search = request;
        _results.Items.Clear();
        IsPrimaryButtonEnabled = false;
        var query = _query.Text.Trim();
        try
        {
            if (query.Length == 0) { _status.Text = "Type to search message history on the Mac."; return; }
            _status.Text = "Searching\u2026";
            await Task.Delay(320, request.Token);
            var hits = await _session.Bridge.SearchAsync(query, _onlyHere.IsChecked == true ? _scope?.Id : null, request.Token);
            request.Token.ThrowIfCancellationRequested();
            foreach (var hit in hits)
            {
                var name = _session.Conversations.FirstOrDefault(c => c.Matches(hit.Chat))?.Title ?? hit.Chat;
                var row = new StackPanel { Tag = hit, Spacing = 3, Padding = new Thickness(0, 6, 0, 6) };
                row.Children.Add(new TextBlock { Text = $"{name}  \u00b7  {TextUtil.ParseTs(hit.Ts):g}", FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis });
                var text = TextUtil.OneLine(hit.Text);
                var start = Math.Max(0, text.IndexOf(query, StringComparison.OrdinalIgnoreCase) - 28);
                if (start > 0 && char.IsLowSurrogate(text[start])) start--;
                row.Children.Add(new TextBlock { Text = (hit.FromMe ? "You: " : "") + (start > 0 ? "\u2026" : "") + text[start..],
                    TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
                _results.Items.Add(row);
            }
            _status.Text = hits.Count switch { 0 => "No matching messages.", 1 => "1 message", 100 => "100 most recent matches", _ => $"{hits.Count} messages" };
            if (hits.Count > 0) _results.SelectedIndex = 0;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception e) { if (!request.IsCancellationRequested) _status.Text = e.Message; }
        finally { if (_search == request) _search = null; }
    }
}
