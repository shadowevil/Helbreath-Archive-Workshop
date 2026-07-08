using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Hba.Core;
using NAudio.Vorbis;
using NAudio.Wave;

namespace Hba.Workbench;

// Transport for an audio entry (ogg vorbis, or wav pcm): play / pause / stop plus a seekable
// scrub bar with a live position readout. Decoding is on-demand (NVorbis for ogg) and the
// output device is torn down when the view is navigated away from, so nothing keeps playing
// or holds the payload once another entry is shown.
public sealed class AudioPlayerView : Border
{
    private readonly byte[] _data;
    private readonly AudioCodec _codec;

    private WaveOutEvent? _output;
    private WaveStream? _reader;
    private MemoryStream? _stream;

    private readonly Button _playButton;
    private readonly Slider _scrub;
    private readonly TextBlock _time;
    private readonly TextBlock _info;
    private readonly DispatcherTimer _timer;

    private bool _programmaticSeek; // slider value being set by the tick, not the user
    private bool _dragging;         // pointer held on the scrub bar

    public AudioPlayerView(Entry entry)
    {
        _data = entry.Raw;
        _codec = entry.Audio?.Codec ?? AudioCodec.OggVorbis;

        _info = new TextBlock
        {
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#8C8C92")),
            HorizontalAlignment = HorizontalAlignment.Center,
            Text = DescribeSource(entry),
        };

        _playButton = new Button { Content = "Play", MinWidth = 82 };
        _playButton.Classes.Add("flat");
        _playButton.Click += (_, _) => TogglePlay();

        var stopButton = new Button { Content = "Stop", MinWidth = 64 };
        stopButton.Classes.Add("flat");
        stopButton.Click += (_, _) => Stop(rewind: true);

        var transport = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        transport.Children.Add(_playButton);
        transport.Children.Add(stopButton);

        _scrub = new Slider { Minimum = 0, Maximum = 1, Value = 0, Width = 420 };
        _scrub.AddHandler(PointerPressedEvent, (_, _) => _dragging = true, RoutingStrategies.Tunnel);
        _scrub.AddHandler(PointerReleasedEvent, (_, _) => _dragging = false, RoutingStrategies.Tunnel);
        _scrub.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && !_programmaticSeek && _reader != null)
            {
                SeekTo(_scrub.Value);
            }
        };

        _time = new TextBlock
        {
            FontSize = 12,
            FontFamily = new FontFamily("Cascadia Code, Consolas, monospace"),
            Foreground = new SolidColorBrush(Color.Parse("#B8B8BE")),
            HorizontalAlignment = HorizontalAlignment.Center,
            Text = "0:00 / 0:00",
        };

        var column = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        column.Children.Add(_info);
        column.Children.Add(transport);
        column.Children.Add(_scrub);
        column.Children.Add(_time);

        Child = column;
        Padding = new Thickness(24);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => Tick();

        DetachedFromVisualTree += (_, _) => Teardown();
    }

    private static string DescribeSource(Entry entry)
    {
        string name = entry.Path;
        int slash = name.LastIndexOf('/');
        if (slash >= 0) name = name[(slash + 1)..];
        if (entry.Audio is { } a)
        {
            string codec = a.Codec == AudioCodec.OggVorbis ? "ogg vorbis" : "wav pcm";
            return a.SampleRate > 0 ? $"{name}    {codec}  {a.SampleRate} Hz  {a.Channels} ch" : $"{name}    {codec}";
        }
        return name;
    }

    private void EnsureReader()
    {
        if (_reader != null) return;
        _stream = new MemoryStream(_data, writable: false);
        _reader = _codec == AudioCodec.WavPcm
            ? new WaveFileReader(_stream)
            : new VorbisWaveReader(_stream);
        _output = new WaveOutEvent();
        _output.Init(_reader);
        _output.PlaybackStopped += OnPlaybackStopped;

        double total = _reader.TotalTime.TotalSeconds;
        _scrub.Maximum = total > 0 ? total : 1;
        SetScrub(0);
        UpdateTimeLabel();
    }

    private void TogglePlay()
    {
        try
        {
            EnsureReader();
        }
        catch (Exception ex)
        {
            _info.Text = $"cannot decode audio: {ex.Message}";
            return;
        }

        if (_output!.PlaybackState == PlaybackState.Playing)
        {
            _output.Pause();
            _playButton.Content = "Play";
            _timer.Stop();
        }
        else
        {
            _output.Play();
            _playButton.Content = "Pause";
            _timer.Start();
        }
    }

    private void Stop(bool rewind)
    {
        _timer.Stop();
        _output?.Stop();
        if (rewind && _reader != null)
        {
            _reader.CurrentTime = TimeSpan.Zero;
        }
        SetScrub(_reader?.CurrentTime.TotalSeconds ?? 0);
        _playButton.Content = "Play";
        UpdateTimeLabel();
    }

    // Moves the scrub thumb without it being read back as a user seek (the ValueProperty handler
    // ignores changes while _programmaticSeek is set).
    private void SetScrub(double value)
    {
        _programmaticSeek = true;
        _scrub.Value = value;
        _programmaticSeek = false;
    }

    private void SeekTo(double seconds)
    {
        if (_reader == null) return;
        double clamped = Math.Clamp(seconds, 0, _reader.TotalTime.TotalSeconds);
        _reader.CurrentTime = TimeSpan.FromSeconds(clamped);
        UpdateTimeLabel();
    }

    private void Tick()
    {
        if (_reader == null || _dragging) return;
        SetScrub(_reader.CurrentTime.TotalSeconds);
        UpdateTimeLabel();
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        // WaveOutEvent raises this on its own thread for both an explicit Stop and reaching the
        // end of the stream; either way the transport returns to a paused-at-position state.
        Dispatcher.UIThread.Post(() =>
        {
            _timer.Stop();
            _playButton.Content = "Play";
            if (_reader != null && _reader.CurrentTime >= _reader.TotalTime - TimeSpan.FromMilliseconds(120))
            {
                _reader.CurrentTime = TimeSpan.Zero;
                SetScrub(0);
            }
            UpdateTimeLabel();
        });
    }

    private void UpdateTimeLabel()
    {
        double cur = _reader?.CurrentTime.TotalSeconds ?? 0;
        double total = _reader?.TotalTime.TotalSeconds ?? 0;
        _time.Text = $"{Fmt(cur)} / {Fmt(total)}";
    }

    private static string Fmt(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds)) seconds = 0;
        int total = (int)seconds;
        return $"{total / 60}:{total % 60:D2}";
    }

    private void Teardown()
    {
        _timer.Stop();
        if (_output != null)
        {
            _output.PlaybackStopped -= OnPlaybackStopped;
            _output.Dispose();
            _output = null;
        }
        _reader?.Dispose();
        _reader = null;
        _stream?.Dispose();
        _stream = null;
    }
}
