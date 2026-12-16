using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using WinBlip.Core.Model;
using WinBlip.Core.Services;
using WinBlip.Core.Wire;
using WinBlip.ViewModels;

namespace WinBlip.Controls;

/// <summary>What a transcript row needs from the window that owns it.</summary>
public interface IMessageRowHost
{
    MediaCache? Media { get; }
    bool AutoLinkPreviews { get; }
    bool IsGroup { get; }
    bool TapbacksEnabled { get; }
    bool UnsendEnabled { get; }
    void Unsend(ThreadItem item);
    bool RepliesEnabled { get; }
    void React(ThreadItem item, string tapback, bool remove);
    void BeginReply(ThreadItem item);
    /// <summary>Put the bubble's text in the composer as a quotation.</summary>
    void Quote(ThreadItem item);
    void CopyImage(WireAttachment attachment);
    void OpenSettings();
    void Retry(PendingSend pending);
    void Discard(PendingSend pending);
    void OpenAttachment(WireAttachment attachment, bool saveAs);
}

/// <summary>
/// One row of the transcript: a centered stamp, or a bubble with everything that can hang
/// off it (sender, quoted reply, photos, files, a link card, tapbacks, a receipt). Built in
/// code because almost every part is optional and the list recycles its containers.
/// </summary>
public sealed partial class MessageRow : UserControl
{
    public static IMessageRowHost? Host { get; set; }

    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item), typeof(object), typeof(MessageRow),
        new PropertyMetadata(null, (d, _) => ((MessageRow)d).Rebuild()));

    private static readonly (string Kind, string Emoji, string Label)[] TapbackChoices =
    [
        ("love", "❤️", "Love"), ("like", "👍", "Like"), ("dislike", "👎", "Dislike"),
        ("laugh", "😂", "Laugh"), ("emphasize", "‼️", "Emphasize"), ("question", "❓", "Question"),
    ];

    private FrameworkElement? _column;
    private readonly List<FrameworkElement> _mediaCards = [];
    private const double CardWidth = 300;

    /// <summary>
    /// The <see cref="ThreadItem"/> to draw. Typed as object on purpose: the XAML compiler
    /// generates setters for every property of a type it can see, and the model's are init-only.
    /// </summary>
    public object? Item
    {
        get => GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    public MessageRow()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        IsTabStop = false;
        SizeChanged += (_, e) =>
        {
            var width = BubbleWidth(e.NewSize.Width);
            if (_column is not null) _column.MaxWidth = width;
            foreach (var card in _mediaCards) card.Width = Math.Min(CardWidth, width);
        };
    }

    private static double BubbleWidth(double rowWidth) =>
        rowWidth <= 0 ? 460 : Math.Clamp(rowWidth * 0.72, 180, 560);

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    private void Rebuild()
    {
        _column = null;
        _mediaCards.Clear();
        if (Item is not ThreadItem item) { Content = null; return; }

        if (item.IsDivider)
        {
            Content = new TextBlock
            {
                Text = item.DividerText,
                FontSize = 11.5,
                Foreground = Res("TextFillColorTertiaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 14, 0, 4),
            };
            return;
        }

        var host = Host;
        var mine = item.FromMe;
        var side = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        var gutter = host?.IsGroup == true && !mine;

        var row = new Grid { Margin = new Thickness(14, item.FirstInRun ? 7 : 1, 14, item.LastInRun ? 1 : 0) };
        var column = new StackPanel
        {
            HorizontalAlignment = side,
            Spacing = 2,
            Margin = new Thickness(gutter ? 36 : 0, item.Tapbacks.Count > 0 || item.Stickers.Any(s => s.Reaction) ? 12 : 0, 0, 0),
            MaxWidth = BubbleWidth(ActualWidth),
        };
        _column = column;
        row.Children.Add(column);

        if (gutter && item.LastInRun) row.Children.Add(SenderPicture(item, host));

        if (item.SenderLabel.Length > 0)
        {
            column.Children.Add(new TextBlock
            {
                Text = item.SenderLabel,
                FontSize = 11.5,
                Foreground = Res("TextFillColorSecondaryBrush"),
                Margin = new Thickness(12, 0, 12, 1),
            });
        }

        if (item.ReplyQuote.Length > 0) column.Children.Add(ReplyQuote(item, side));

        foreach (var attachment in item.Attachments)
            column.Children.Add(Attachment(item, attachment, side, host));

        FrameworkElement? body = null;
        if (item.Tombstone)
        {
            body = new TextBlock
            {
                Text = item.Text,
                FontSize = 12,
                FontStyle = Windows.UI.Text.FontStyle.Italic,
                Foreground = Res("TextFillColorTertiaryBrush"),
                HorizontalAlignment = side,
                Margin = new Thickness(12, 2, 12, 2),
            };
        }
        else if (item.BigEmoji > 0)
        {
            body = new TextBlock
            {
                Text = item.Text,
                FontSize = item.BigEmoji == 1 ? 46 : 38,
                HorizontalAlignment = side,
                Margin = new Thickness(4, 0, 4, 0),
            };
        }
        else if (item.Text.Length > 0)
        {
            body = Bubble(item, mine, side);
        }

        if (body is not null)
        {
            if (item.Time is { } time) ToolTipService.SetToolTip(body, time.ToString("f"));
            if (body is Border { Child: TextBlock words } bubble)
            {
                var url = MessageActions.FirstUrl(item.Text);
                words.ContextFlyout = null;         // ours, not the text control's Copy / Select all
                Hook(words, item, link: url, text: words);
                Hook(bubble, item, link: url);
            }
            else Hook(body, item);
            column.Children.Add(WithTapbacks(body, item, mine, side));
        }
        if (item.Link is not null) column.Children.Add(LinkCard(item, item.Link, side, host));

        if (body is null && (item.Tapbacks.Count > 0 || item.Stickers.Count > 0) && column.Children.Count > 0)
        {
            // A photo or card with reactions and no text: hang the pill off the last part.
            var last = (FrameworkElement)column.Children[^1];
            column.Children.RemoveAt(column.Children.Count - 1);
            column.Children.Add(WithTapbacks(last, item, mine, side));
        }

        AddLooseStickers(column, item, side);
        if (!item.Tombstone && item.Pending is null && host?.Media is { } cache && item.Text.Contains("://"))
        {
            var links = TextUtil.Linkify(item.Text).Select(s => s.Url).OfType<string>()
                .Where(u => u != item.Link?.Url && Uri.TryCreate(u, UriKind.Absolute, out var uri) && WebPreviews.Allowed(uri))
                .Distinct().Take(3).ToList();
            foreach (var address in links)
                column.Children.Add(WebPreview(item, address, side, cache.Web, host.AutoLinkPreviews, links.Count > 1));
        }

        if (item.Caption.Length > 0) column.Children.Add(Caption(item, side, host));

        Content = row;
    }

    // ---------------------------------------------------------------- parts

    private static Border Bubble(ThreadItem item, bool mine, HorizontalAlignment side)
    {
        var foreground = mine ? Res("BubbleOutTextBrush") : Res("BubbleInTextBrush");
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            FontSize = 14,
            LineHeight = 19,
            Foreground = foreground,
        };
        foreach (var span in TextUtil.Linkify(item.Text))
        {
            if (span.Url is null || !Uri.TryCreate(span.Url, UriKind.Absolute, out var uri))
            {
                text.Inlines.Add(new Run { Text = span.Text });
                continue;
            }
            var link = new Hyperlink { NavigateUri = uri, UnderlineStyle = UnderlineStyle.Single };
            if (mine) link.Foreground = foreground;      // the accent colour vanishes on a blue bubble
            link.Inlines.Add(new Run { Text = span.Text });
            text.Inlines.Add(link);
        }

        const double round = 18, tail = 5;
        return new Border
        {
            Background = !mine ? Res("BubbleInBrush") : item.Sms ? Res("BubbleSmsBrush") : Res("BubbleOutBrush"),
            CornerRadius = new CornerRadius(round, round, mine && item.LastInRun ? tail : round, !mine && item.LastInRun ? tail : round),
            Padding = new Thickness(12, 7, 12, 8),
            HorizontalAlignment = side,
            Opacity = item.Pending is { State: PendingState.Sending } ? 0.6 : 1,
            Child = text,
        };
    }

    private FrameworkElement WithTapbacks(FrameworkElement body, ThreadItem item, bool mine, HorizontalAlignment side)
    {
        if (item.Tapbacks.Count == 0 && item.Stickers.Count == 0) return body;
        var grid = new Grid { HorizontalAlignment = side };
        grid.Children.Add(body);
        AddStickerLayer(grid, item);
        var pills = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            // The pill sits on the corner facing the other person, like Messages.
            HorizontalAlignment = mine ? HorizontalAlignment.Left : HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = mine ? new Thickness(-12, -11, 0, 0) : new Thickness(0, -11, -12, 0),
        };
        foreach (var t in item.Tapbacks)
        {
            var pill = new Border
            {
                Background = t.Mine ? Res("TapbackPillMineBrush") : Res("TapbackPillBrush"),
                BorderBrush = Res("TapbackPillBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(6, 1, 6, 2),
                Child = new TextBlock
                {
                    Text = t.Count > 1 ? $"{t.Emoji} {t.Count}" : t.Emoji,
                    FontSize = 12,
                    Foreground = t.Mine ? Res("BubbleOutTextBrush") : Res("TextFillColorPrimaryBrush"),
                },
            };
            ToolTipService.SetToolTip(pill, t.Who);
            pills.Children.Add(pill);
        }
        foreach (var sticker in item.Stickers.Where(s => s.Reaction).Take(3))
            pills.Children.Add(Sticker(item, sticker, 30));
        grid.Children.Add(pills);
        return grid;
    }

    private static Border ReplyQuote(ThreadItem item, HorizontalAlignment side) => new()
    {
        BorderBrush = Res("ControlStrokeColorDefaultBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(14),
        Padding = new Thickness(10, 4, 10, 5),
        HorizontalAlignment = side,
        Opacity = 0.85,
        Child = new TextBlock
        {
            Text = item.ReplyQuote,
            FontSize = 12,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Res("TextFillColorSecondaryBrush"),
        },
    };

    private FrameworkElement SenderPicture(ThreadItem item, IMessageRowHost? host)
    {
        var name = item.SenderLabel.Length > 0 ? item.SenderLabel : "";
        var picture = new PersonPicture
        {
            Width = 28,
            Height = 28,
            DisplayName = TextUtil.Initials(name).Length > 0 ? name : "",
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, item.Caption.Length > 0 ? 16 : 0),
        };
        if (host?.Media is { } media && item.SenderHandle.Length > 0)
        {
            _ = LoadAsync();
            async Task LoadAsync()
            {
                try
                {
                    var path = await media.AvatarAsync(item.SenderHandle, group: false);
                    if (path is not null && ReferenceEquals(Item, item)) picture.ProfilePicture = Imaging.FromFile(path, 64);
                }
                catch (Exception) { /* initials will do */ }
            }
        }
        return picture;
    }

    private FrameworkElement Attachment(ThreadItem item, WireAttachment a, HorizontalAlignment side, IMessageRowHost? host)
    {
        if (host?.Media is { } audioCache && a.Id is { Length: > 0 }
            && (a.IsAudio || item.Message?.Audio == true && !a.IsImage && !a.IsVideo && !a.IsSticker))
        {
            var player = new AudioMessage(audioCache, a, side, () => host.OpenAttachment(a, false));
            player.Width = Math.Min(CardWidth, BubbleWidth(ActualWidth));
            _mediaCards.Add(player);
            Hook(player, item, attachment: a);
            return player;
        }
        if (a.IsSticker && string.IsNullOrEmpty(a.Id))
            return new TextBlock { Text = StickerName(a), FontStyle = Windows.UI.Text.FontStyle.Italic, HorizontalAlignment = side };
        var inline = (a.IsImage || a.IsSticker) && !string.IsNullOrEmpty(a.Id) && (a.Bytes ?? 0) <= MediaCache.AutoLoadBytes;
        if (!inline || host?.Media is not { } media) return FileChip(item, a, side, host, null);

        var sticker = a.IsSticker;
        var frame = new Border
        {
            CornerRadius = new CornerRadius(sticker ? 6 : 14),
            Background = sticker ? null : Res("BubbleInBrush"),
            Width = sticker ? 120 : 240,
            Height = sticker ? 120 : 180,
            HorizontalAlignment = side,
            Child = new ProgressRing { Width = 22, Height = 22, IsActive = true },
        };
        frame.Tapped += (_, _) => host.OpenAttachment(a, saveAs: false);
        Hook(frame, item, attachment: a);
        if (item.Time is { } time) ToolTipService.SetToolTip(frame, time.ToString("f"));

        _ = LoadAsync();
        return frame;

        async Task LoadAsync()
        {
            try
            {
                var path = await media.PreviewAsync(a);
                if (path is null || !ReferenceEquals(Item, item)) return;
                var image = new Image
                {
                    Source = Imaging.FromFile(path),
                    Stretch = Stretch.Uniform,
                    MaxWidth = sticker ? 140 : 340,
                    MaxHeight = sticker ? 140 : 360,
                };
                frame.Width = double.NaN;
                frame.Height = double.NaN;
                frame.Background = null;
                frame.Child = image;
            }
            catch (Exception e)
            {
                if (!ReferenceEquals(Item, item)) return;
                // The Mac's own reason ("not downloaded on the Mac yet") is the useful one.
                frame.Width = double.NaN;
                frame.Height = double.NaN;
                frame.Background = null;
                frame.Child = FileChip(item, a, side, host, e.Message.Replace("error: ", ""));
            }
        }
    }

    private FrameworkElement FileChip(ThreadItem item, WireAttachment a, HorizontalAlignment side, IMessageRowHost? host, string? note)
    {
        var glyph = a.IsImage ? "" : a.IsVideo ? "" : a.IsAudio ? "" : "";
        var detail = note ?? (a.Bytes is > 0 ? Size(a.Bytes.Value) : "");
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(a.Name) ? "Attachment" : a.Name,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 240,
        });
        if (detail.Length > 0)
            text.Children.Add(new TextBlock { Text = detail, FontSize = 11.5, Foreground = Res("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap, MaxWidth = 240 });

        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 20, Foreground = Res("TextFillColorSecondaryBrush") });
        content.Children.Add(text);

        var chip = new Border
        {
            Background = Res("BubbleInBrush"),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 9, 14, 10),
            HorizontalAlignment = side,
            Child = content,
        };
        if (!string.IsNullOrEmpty(a.Id) && host is not null)
        {
            chip.Tapped += (_, _) => host.OpenAttachment(a, saveAs: false);
            Hook(chip, item, attachment: a);
            ToolTipService.SetToolTip(chip, "Click to open");
        }
        return chip;
    }

    private FrameworkElement LinkCard(ThreadItem item, WireLink link, HorizontalAlignment side, IMessageRowHost? host)
    {
        var stack = new StackPanel();
        var card = new Border
        {
            Background = Res("BubbleInBrush"),
            CornerRadius = new CornerRadius(14),
            Width = Math.Min(CardWidth, BubbleWidth(ActualWidth)),      // a fixed width, but never wider than the column in a narrow window
            HorizontalAlignment = side,
            Child = stack,
        };
        _mediaCards.Add(card);
        var words = new StackPanel { Padding = new Thickness(12, 8, 12, 10), Spacing = 1 };
        var title = string.IsNullOrWhiteSpace(link.Title) ? link.Url! : link.Title!;
        words.Children.Add(new TextBlock
        {
            Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
            MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Res("BubbleInTextBrush"),
        });
        if (!string.IsNullOrWhiteSpace(link.Summary))
            words.Children.Add(new TextBlock { Text = link.Summary, FontSize = 12, MaxLines = 3,
                TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.Wrap });
        words.Children.Add(new TextBlock { Text = TextUtil.HostOf(link.Url), FontSize = 11.5, Foreground = Res("TextFillColorSecondaryBrush") });
        stack.Children.Add(words);

        if (Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            card.Tapped += async (_, _) => await Windows.System.Launcher.LaunchUriAsync(uri);
            ToolTipService.SetToolTip(card, link.Url);
        }
        Hook(card, item, link: link.Url);

        if (!string.IsNullOrEmpty(link.ImageId) && host?.Media is { } media)
        {
            _ = LoadAsync();
            async Task LoadAsync()
            {
                try
                {
                    var path = await media.RawImageAsync(link.ImageId!);
                    if (path is null || !ReferenceEquals(Item, item)) return;
                    stack.Children.Insert(0, new Image { Source = Imaging.FromFile(path, 600), Stretch = Stretch.UniformToFill, Height = 150 });
                }
                catch (Exception) { /* a card without its picture is still a card */ }
            }
        }
        return card;
    }

    private FrameworkElement Caption(ThreadItem item, HorizontalAlignment side, IMessageRowHost? host)
    {
        var caption = new TextBlock
        {
            Text = item.Caption,
            FontSize = 11,
            Foreground = item.CaptionIsError ? Res("ErrorTextBrush") : Res("TextFillColorTertiaryBrush"),
            HorizontalAlignment = side,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(8, 1, 8, 2),
        };
        if (item.Pending is { State: PendingState.Failed } failed && host is not null)
        {
            caption.Tapped += (_, _) => host.Retry(failed);
            Hook(caption, item);
        }
        return caption;
    }

    // ---------------------------------------------------------------- the right-click menu

    /// <summary>
    /// Right-click (or the Menu key, or a long press) on any part of a message opens one menu
    /// for the whole message, with the entries for the part that was hit listed first.
    /// Built when asked for: most rows are never right-clicked.
    /// </summary>
    private void Hook(FrameworkElement part, ThreadItem item, WireAttachment? attachment = null, string? link = null, TextBlock? text = null)
    {
        part.ContextRequested += (_, e) =>
        {
            if (Host is not { } host || !ReferenceEquals(Item, item)) return;
            var flyout = Menu(item, host, attachment, link, text?.SelectedText ?? "");
            if (flyout is null) return;
            e.Handled = true;
            var options = new FlyoutShowOptions { ShowMode = FlyoutShowMode.Standard };
            if (e.TryGetPosition(part, out var at)) options.Position = at;
            flyout.ShowAt(part, options);
        };
    }

    private static CommandBarFlyout? Menu(ThreadItem item, IMessageRowHost host, WireAttachment? attachment, string? link, string selection)
    {
        var flyout = new CommandBarFlyout { AlwaysExpanded = true };
        var list = flyout.SecondaryCommands;
        void Add(string label, string glyph, Action act)
        {
            var entry = new AppBarButton { Label = label, Icon = new FontIcon { Glyph = glyph } };
            entry.Click += (_, _) => { flyout.Hide(); act(); };
            list.Add(entry);
        }
        void Rule()
        {
            if (list.Count > 0 && list[^1] is not AppBarSeparator) list.Add(new AppBarSeparator());
        }

        if (item.Pending is { State: PendingState.Failed } failed)
        {
            Add("Try again", "", () => host.Retry(failed));
            Add("Discard", "", () => host.Discard(failed));
            Rule();
        }

        // Tapbacks across the top, the way Messages offers them; the ones already given are lit.
        var canReact = MessageActions.CanReact(item);
        if (canReact && host.TapbacksEnabled)
        {
            foreach (var (kind, emoji, label) in TapbackChoices)
            {
                var mine = item.Tapbacks.Any(t => t.Mine && t.Emoji == emoji);
                // A plain toggle in a container, not an AppBarToggleButton: that one draws its icon at 16 px,
                // and these want to be the size Messages shows them.
                var choice = new ToggleButton
                {
                    Content = new TextBlock { Text = emoji, FontSize = 18, FontFamily = new FontFamily("Segoe UI Emoji") },
                    IsChecked = mine,
                    Width = 32,                 // the strip is 40 high; anything taller is clipped
                    Height = 32,
                    Padding = new Thickness(0),
                    Margin = new Thickness(4),
                    CornerRadius = new CornerRadius(16),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                };
                ToolTipService.SetToolTip(choice, mine ? $"Remove {label}" : label);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(choice, mine ? $"Remove {label}" : label);
                choice.Click += (_, _) => { flyout.Hide(); host.React(item, kind, remove: mine); };
                flyout.PrimaryCommands.Add(new AppBarElementContainer { Content = choice });
            }
        }

        if (attachment is { Id.Length: > 0 })
        {
            Add("Open", "", () => host.OpenAttachment(attachment, saveAs: false));
            if (attachment.IsImage || attachment.IsSticker) Add("Copy image", "", () => host.CopyImage(attachment));
            Add("Save as…", "", () => host.OpenAttachment(attachment, saveAs: true));
            Rule();
        }

        if (Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            Add("Open link", "", () => _ = Windows.System.Launcher.LaunchUriAsync(uri));
            Add("Copy link", "", () => Copy(link!));
            Rule();
        }

        if (host.UnsendEnabled && MessageActions.CanUnsend(item, host.IsGroup, DateTime.UtcNow))
            Add("Undo Send", "\uE7A7", () => host.Unsend(item));
        var canReply = MessageActions.CanReply(item, host.IsGroup);
        if (canReply && host.RepliesEnabled) Add("Reply", "", () => host.BeginReply(item));
        if (item.Pending is null && MessageActions.QuoteText(item).Length > 0) Add("Quote and reply", "", () => host.Quote(item));
        if (!item.Tombstone && item.Text.Length > 0)
        {
            if (selection.Length > 0) Add("Copy selection", "", () => Copy(selection));
            Add(selection.Length > 0 ? "Copy message" : "Copy", "", () => Copy(item.Text));
        }

        // Both drive the Messages window on the Mac, so they are opt-in; say where the switch is.
        var needTapbacks = canReact && !host.TapbacksEnabled;
        var needReplies = canReply && !host.RepliesEnabled;
        if (needTapbacks || needReplies)
        {
            Rule();
            Add(needTapbacks && needReplies ? "Turn on tapbacks and replies…" : needTapbacks ? "Turn on tapbacks…" : "Turn on replies…",
                "", host.OpenSettings);
        }

        if (list.Count > 0 && list[^1] is AppBarSeparator) list.RemoveAt(list.Count - 1);
        return list.Count == 0 && flyout.PrimaryCommands.Count == 0 ? null : flyout;
    }

    private static void Copy(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
    }

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1 << 20 => $"{bytes / 1024.0:0} KB",
        < 1 << 30 => $"{bytes / 1048576.0:0.#} MB",
        _ => $"{bytes / 1073741824.0:0.##} GB",
    };
}
