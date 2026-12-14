using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinBlip.Core.Model;
using WinBlip.Core.Services;

namespace WinBlip.ViewModels;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>One sidebar row. The same instance lives as long as the conversation is listed, so selection survives refreshes.</summary>
public sealed class ConversationVM : Observable
{
    private Conversation _model;
    private ImageSource? _avatar;
    private bool _avatarAsked;
    private bool _isActive;

    public ConversationVM(Conversation model) => _model = model;

    // Not public: the XAML compiler would try to generate setters for the model's init-only properties.
    internal Conversation Model => _model;
    public string Id => _model.Id;
    public string Title => _model.Title;
    public string Preview => _model.Preview;
    public string Time => TextUtil.ListTime(TextUtil.ParseTs(_model.LastTs), DateTime.Now);
    public bool IsGroup => _model.IsGroup;
    /// <summary>What PersonPicture derives initials from; a bare number gets the generic glyph instead.</summary>
    public string AvatarName => _model.IsGroup || TextUtil.Initials(_model.Title).Length == 0 ? "" : _model.Title;
    public Visibility UnreadVisibility => _model.Unread > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MutedVisibility => _model.Muted ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HiddenVisibility => _model.Hidden ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PinnedVisibility => _model.Pinned ? Visibility.Visible : Visibility.Collapsed;
    public Windows.UI.Text.FontWeight TitleWeight =>
        _model.Unread > 0 ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.SemiBold;

    /// <summary>True for the conversation that is open. A pinned tile draws its own selection from this.</summary>
    public bool IsActive
    {
        get => _isActive;
        set { if (Set(ref _isActive, value)) Raise(nameof(ActiveOpacity)); }
    }
    public double ActiveOpacity => _isActive ? 1 : 0;
    public Windows.UI.Text.FontWeight TileWeight =>
        _model.Unread > 0 ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
    public string AccessibleName => ToString();

    /// <summary>What a screen reader announces for the row.</summary>
    public override string ToString() =>
        $"{Title}{(_model.Pinned ? ", pinned" : "")}{(_model.Unread > 0 ? ", unread" : "")}{(_model.Hidden ? ", hidden" : "")}, {Time}, {Preview}";

    public ImageSource? Avatar
    {
        get => _avatar;
        private set => Set(ref _avatar, value);
    }

    public void Update(Conversation model)
    {
        var changed = model.Signature != _model.Signature;
        _model = model;
        if (changed) Raise(string.Empty);       // empty name: every binding re-reads
    }

    /// <summary>Re-read the time column, which drifts ("4:42 PM" becomes "Yesterday") with no data change.</summary>
    public void Tick() => Raise(nameof(Time));

    public async void EnsureAvatar(MediaCache? media)
    {
        if (_avatarAsked || media is null) return;
        _avatarAsked = true;
        try
        {
            var path = await media.AvatarAsync(_model.Id, _model.IsGroup);
            if (path is not null) Avatar = Imaging.FromFile(path, 128);
        }
        catch (Exception) { _avatarAsked = false; }     // offline: ask again next time the row is shown
    }
}

public static class Imaging
{
    /// <summary>A bitmap decoded at roughly the size it is drawn, not the size it was shot.</summary>
    public static BitmapImage FromFile(string path, int decodeWidth = 0)
    {
        var image = new BitmapImage { CreateOptions = BitmapCreateOptions.None };
        if (decodeWidth > 0) image.DecodePixelWidth = decodeWidth;
        image.UriSource = new Uri(path);
        return image;
    }
}
