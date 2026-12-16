using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinBlip.Core.Model;
using WinBlip.Core.Services;
using WinBlip.Core.Wire;
using WinBlip.ViewModels;

namespace WinBlip.Controls;

public sealed partial class MessageRow
{
    private static string StickerName(WireAttachment a) =>
        a.IsSticker && a.Sticker!.Value.TryGetProperty("label", out var label) && label.ValueKind == System.Text.Json.JsonValueKind.String
            && label.GetString() is { Length: > 0 } name ? name : "Sticker";

    private static bool Placed(WireStickerOverlay s) => !s.Reaction && s.Part == 0 && s.EffectivePlacement is not null;

    private void AddStickerLayer(Grid grid, ThreadItem item)
    {
        var placed = item.Stickers.Where(Placed).Select(s => (Sticker: s, Position: s.EffectivePlacement!)).ToArray();
        if (placed.Length == 0) return;
        var canvas = new Canvas();
        foreach (var s in placed)
        {
            var image = Sticker(item, s.Sticker, 32);
            image.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            image.RenderTransform = new RotateTransform { Angle = s.Position.Rotation * 180 / Math.PI };
            canvas.Children.Add(image);
        }
        canvas.SizeChanged += (_, e) =>
        {
            for (var i = 0; i < placed.Length; i++)
            {
                var box = placed[i].Position.Fit(e.NewSize.Width, e.NewSize.Height);
                var image = (FrameworkElement)canvas.Children[i];
                image.Width = image.Height = box.Size;
                Canvas.SetLeft(image, box.Left);
                Canvas.SetTop(image, box.Top);
            }
        };
        grid.Children.Add(canvas);
    }

    private void AddLooseStickers(StackPanel column, ThreadItem item, HorizontalAlignment side)
    {
        // Unknown placement or a different message part should never obscure unrelated content.
        var loose = item.Stickers.Where(s => !s.Reaction && !Placed(s))
            .Concat(item.Stickers.Where(s => s.Reaction).Skip(3));
        foreach (var group in loose.Chunk(3))
        {
            var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = side };
            foreach (var s in group) strip.Children.Add(Sticker(item, s, 52));
            column.Children.Add(strip);
        }
    }

    private Border Sticker(ThreadItem item, WireStickerOverlay sticker, double size)
    {
        var a = sticker.Attachment!;
        var name = StickerName(a);
        var author = sticker.FromMe ? "You" : sticker.By;
        var label = string.IsNullOrEmpty(author) ? name : $"{author} ? {name}";
        var fallback = new FontIcon { Glyph = "\uE76E", FontSize = 20 };
        var frame = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(6), Child = fallback };
        ToolTipService.SetToolTip(frame, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(frame, label);
        if (Host is not { Media: { } media } host || a.Id is not { Length: > 0 and <= 18 } id || !id.All(char.IsAsciiDigit))
            return frame;
        Hook(frame, item, attachment: a);
        frame.Tapped += (_, e) => { e.Handled = true; host.OpenAttachment(a, false); };
        if (a.Bytes is null or <= MediaCache.AutoLoadBytes) _ = LoadAsync();
        return frame;

        async Task LoadAsync()
        {
            try
            {
                var path = await media.PreviewAsync(a);
                if (path is null || !ReferenceEquals(Item, item)) return;
                var image = new Image { Stretch = Stretch.Uniform };
                image.ImageFailed += (_, _) => frame.Child = fallback;
                frame.Child = image;
                image.Source = Imaging.FromFile(path);
            }
            catch (Exception) { /* Keep the labelled placeholder and the attachment menu. */ }
        }
    }
}
