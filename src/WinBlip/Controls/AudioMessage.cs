using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NAudio.Wave;
using WinBlip.Core.Services;
using WinBlip.Core.Wire;

namespace WinBlip.Controls;

/// <summary>A single active output device across the transcript. Recycled rows release their PCM.</summary>
public sealed class AudioMessage : UserControl
{
    private static AudioMessage? _active;
    private readonly MediaCache _cache;
    private readonly WireAttachment _attachment;
    private readonly FontIcon _icon = new() { Glyph = "\uE768", FontSize = 16 };
    private readonly Button _play;
    private readonly TextBlock _time = new() { FontSize = 11, Text = "Audio message" };
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1, StepFrequency = 0.1, IsEnabled = false, Height = 24 };
    private readonly Grid _wave = new() { Height = 28 };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly Brush _played = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];
    private readonly Brush _remaining = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"];
    private WaveOutEvent? _output;
    private RawSourceWaveStream? _source;
    private CancellationTokenSource? _loading;
    private bool _updating;
    private WeakReference<AudioClip>? _prepared;
    private bool _failed;
    private readonly Action _open;

    public AudioMessage(MediaCache cache, WireAttachment attachment, HorizontalAlignment side, Action open)
    {
        _cache = cache;
        _attachment = attachment;
        _open = open;
        HorizontalAlignment = side;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        MaxWidth = 300;
        MinWidth = 170;
        IsTabStop = false;
        _play = new Button { Content = _icon, CornerRadius = new CornerRadius(20), Width = 36, Height = 36,
            Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        SetButton("Play audio", "\uE768");
        _play.Click += async (_, _) => await ToggleAsync();
        AutomationProperties.SetName(_seek, "Audio position in seconds");
        _seek.ValueChanged += (_, e) =>
        {
            if (!_updating && _source is { } source)
            {
                source.CurrentTime = TimeSpan.FromSeconds(e.NewValue);
                UpdateTime();
            }
        };
        _timer.Tick += (_, _) => UpdateTime();
        var layout = new Grid { ColumnSpacing = 10 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        layout.Children.Add(_play);
        var details = new StackPanel();
        Grid.SetColumn(details, 1);
        details.Children.Add(_wave);
        details.Children.Add(_seek);
        details.Children.Add(_time);
        layout.Children.Add(details);
        Content = new Border { Background = (Brush)Application.Current.Resources["BubbleInBrush"], CornerRadius = new CornerRadius(16),
            Padding = new Thickness(10, 8, 14, 8), Child = layout };
        _wave.Visibility = _seek.Visibility = Visibility.Collapsed;
        Loaded += (_, _) =>
        {
            if (!_failed && _wave.Children.Count == 0 && attachment.Bytes is > 0 and <= 2097152)
                _ = PrepareAsync(false);
        };
        Unloaded += (_, _) => Release();
    }

    private void SetButton(string label, string glyph)
    {
        _icon.Glyph = glyph;
        AutomationProperties.SetName(_play, label);
        ToolTipService.SetToolTip(_play, label);
    }

    private async Task ToggleAsync()
    {
        if (_failed) { _open(); return; }
        if (_output?.PlaybackState == PlaybackState.Playing)
        {
            _output.Pause();
            _timer.Stop();
            SetButton("Resume audio", "\uE768");
            return;
        }
        if (_active != this) _active?.Release();
        _active = this;
        if (_source is null) { await PrepareAsync(true); return; }
        try { Play(); }
        catch (Exception) { Failed(); }
    }

    private async Task PrepareAsync(bool play)
    {
        _loading?.Cancel();
        using var request = new CancellationTokenSource();
        _loading = request;
        _time.Text = "Loading audio\u2026";
        _play.IsEnabled = !play;
        try
        {
            var path = await _cache.OriginalAsync(_attachment);
            request.Token.ThrowIfCancellationRequested();
            if (_prepared is null || !_prepared.TryGetTarget(out var clip))
            {
                clip = await AudioClip.ReadAsync(path ?? throw new IOException(), request.Token);
                request.Token.ThrowIfCancellationRequested();
                _prepared = new(clip);
            }
            if (_wave.Children.Count == 0)
            {
                var levels = await Task.Run(() => clip.Peaks(40), request.Token);
                request.Token.ThrowIfCancellationRequested();
                foreach (var level in levels)
                {
                    var bar = new Border { Background = _remaining, CornerRadius = new CornerRadius(2),
                        Height = 3 + 25 * level, Margin = new Thickness(0.8, 0, 0.8, 0), VerticalAlignment = VerticalAlignment.Center };
                    Grid.SetColumn(bar, _wave.ColumnDefinitions.Count);
                    _wave.ColumnDefinitions.Add(new ColumnDefinition());
                    _wave.Children.Add(bar);
                }
            }
            _wave.Visibility = _seek.Visibility = Visibility.Visible;
            _seek.Maximum = clip.Duration.TotalSeconds;
            _time.Text = Clock(clip.Duration);
            if (play)
            {
                _source = new RawSourceWaveStream(new MemoryStream(clip.Pcm, writable: false), clip.Format);
                _seek.IsEnabled = true;
                Play();
            }
        }
        catch (Exception) { if (!request.IsCancellationRequested) Failed(); }
        finally { if (_loading == request) { _loading = null; _play.IsEnabled = true; } }
    }

    private void Play()
    {
        if (_output is null)
        {
            var output = _output = new WaveOutEvent { DesiredLatency = 120 };
            output.Init(_source!);
            output.PlaybackStopped += (_, args) => DispatcherQueue.TryEnqueue(() =>
            {
                if (_output != output) return;
                if (args.Exception != null) Failed();
                else Release();
            });
        }
        _output.Play();
        _timer.Start();
        SetButton("Pause audio", "\uE769");
    }

    private static string Clock(TimeSpan t) => $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    private void UpdateTime()
    {
        if (_source is null) return;
        _updating = true;
        _seek.Value = _source.CurrentTime.TotalSeconds;
        _updating = false;
        _time.Text = $"{Clock(_source.CurrentTime)} / {Clock(_source.TotalTime)}";
        for (int i = 0; i < _wave.Children.Count; i++)
            ((Border)_wave.Children[i]).Background = i < _seek.Value / _seek.Maximum * _wave.Children.Count ? _played : _remaining;
    }

    private void Failed()
    {
        Release();
        _failed = true;
        _wave.Visibility = _seek.Visibility = Visibility.Collapsed;
        _time.Text = "Open audio in another app";
        SetButton("Open audio file", "\uE8A7");
    }

    private void Release()
    {
        if (_active == this) _active = null;
        _timer.Stop();
        _loading?.Cancel();
        _loading = null;
        var output = _output;
        _output = null;
        output?.Dispose();
        _source?.Dispose();
        _source = null;
        _play.IsEnabled = true;
        _seek.IsEnabled = false;
        _seek.Value = 0;
        if (_failed) return;
        _time.Text = _wave.Children.Count == 0 ? "Audio message" : Clock(TimeSpan.FromSeconds(_seek.Maximum));
        foreach (Border bar in _wave.Children) bar.Background = _remaining;
        SetButton("Play audio", "\uE768");
    }
}
