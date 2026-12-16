using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinBlip.Core.Model;
using WinBlip.Core.Services;
using WinBlip.Core.Wire;

namespace WinBlip.Controls;

public sealed partial class MessageRow
{
    private FrameworkElement WebPreview(ThreadItem item, string url, HorizontalAlignment side, WebPreviews previews, bool automatic, bool multiple)
    {
        var load = new HyperlinkButton { Content = multiple ? $"Preview {TextUtil.HostOf(url)}" : "Load link preview", FontSize = 12, Padding = new Thickness(6, 3, 6, 3) };
        var container = new Border { HorizontalAlignment = side, Child = load };
        ToolTipService.SetToolTip(load, $"Contact {TextUtil.HostOf(url)} to fetch a preview");
        var original = load.Content;
        load.Click += async (_, _) => await FetchAsync();
        if (automatic) container.Loaded += async (_, _) =>
        {
            if (container.Child == load && load.IsEnabled) await FetchAsync();
        };
        return container;

        async Task FetchAsync()
        {
            load.IsEnabled = false;
            load.Content = "Loading preview\u2026";
            var result = await previews.GetAsync(url);
            if (!ReferenceEquals(Item, item) || !container.IsLoaded) { load.Content = original; load.IsEnabled = true; return; }
            if (result is null)
            {
                load.Content = "Preview unavailable";
                return;
            }
            var link = new WireLink { Url = url, Title = result.Title, Summary = result.Description };
            var card = (Border)LinkCard(item, link, side, Host);
            container.Child = card;
            if (result.Image is not { } data) return;
            try
            {
                using var stream = new MemoryStream(data).AsRandomAccessStream();
                var source = new BitmapImage { DecodePixelWidth = 600 };
                await source.SetSourceAsync(stream);
                if (ReferenceEquals(Item, item) && card.Child is StackPanel panel)
                    panel.Children.Insert(0, new Image { Height = 150, Stretch = Stretch.UniformToFill, Source = source });
            }
            catch (Exception) { /* Keep the card when Windows cannot display its picture. */ }
        }
    }
}
