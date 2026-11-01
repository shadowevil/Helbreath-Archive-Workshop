using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Hba.Core;
using NAudio.Wave;

namespace Hba.Workbench;

// Transport for an audio entry: play / pause / stop plus a seekable scrub bar with a live position
// readout. It serves an Audio entry and a Data entry whose bytes AudioProbe detects as audio
// (WB-0060); the decoder is picked by content (AudioDecoders). The decoder is opened on the thread
// pool as soon as the view is built, so the info line can show the real duration (or why the
// format cannot play) without blocking the UI; the output device is opened on the first Play. Both
// are torn down when the view is navigated away from, so nothing keeps playing or holds the payload
// once another entry is shown.
public sealed class AudioPlayerView : Border
{
    private readonly byte[] _data;
    private readonly AudioInfo _format;
    private readonly string _fileName;

    private Task<AudioDecoders.Decoded>? _opening;
    private AudioDecoders.Decoded? _decoded;
    private WaveOutEvent? _output;
    private string? _error;      // why it cannot play, once known
    private string _state = "stopped";
    private bool _tornDown;
    private bool _playWhenOpen;  // Play pressed while the decoder was still opening

    private readonly Button _playButton;
    private readonly Slider _scrub;
    private readonly TextBlock _time;
    private readonly TextBlock _info;
    private readonly DispatcherTimer _timer;

    private bool _programmaticSeek; // slider value being set by the tick, not the user
    private bool _dragging;         // pointer held on the scrub bar

    // The entry this player serves; MainWindow.AudioControl drives the player only for the current one.
    internal Entry Entry { get; }

    // `format` is AudioProbe's verdict on the entry's bytes; for an Audio entry it can be omitted
    // (or be null when the bytes are not recognised), and the stored codec is used instead.
    public AudioPlayerView(Entry entry, AudioInfo? format = null)
    {
        Entry = entry;
        _data = entry.Raw;
        _format = format ?? AudioProbe.Detect(_data, entry.Path) ?? FromMeta(entry.Audio);

        _fileName = entry.Path;
        int slash = _fileName.LastIndexOf('/');
        if (slash >= 0) _fileName = _fileName[(slash + 1)..];

        _info = new TextBlock
        {
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#8C8C92")),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 560,
            TextAlignment = TextAlignment.Center,
        };

        _playButton = new Button { Content = "Play", MinWidth = 82 };
        _playButton.Classes.Add("flat");
        _playButton.Click += (_, _) => TogglePlay();

        var stopButton = new Button { Content = "Stop", MinWidth = 64 };
        stopButton.Classes.Add("flat");
        stopButton.Click += (_, _) => Stop();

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
            if (e.Property == RangeBase.ValueProperty && !_programmaticSeek && _decoded != null)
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

        UpdateInfo();
        UpdateTimeLabel();

        // Open the decoder off the UI thread now; Play (or AudioControl) waits for it if it has not
        // finished by then.
        byte[] data = _data;
        AudioInfo fmt = _format;
        _opening = Task.Run(() => AudioDecoders.Open(data, fmt));
        _opening.ContinueWith(_ => Dispatcher.UIThread.Post(OnOpened), TaskScheduler.Default);

        DetachedFromVisualTree += (_, _) => Teardown();
    }

    // What an Audio entry's stored meta says, for bytes AudioProbe does not recognise: the player
    // then tries the stored codec's decoder and reports its refusal.
    // An unknown codec id is reported as such ("codec <n>"), and the decoder refuses it by name.
    private static AudioInfo FromMeta(AudioMeta? meta)
    {
        int rate = (int)(meta?.SampleRate ?? 0);
        int channels = meta?.Channels ?? 0;
        return meta?.Codec switch
        {
            AudioCodec.WavPcm => new AudioInfo(AudioFormat.WavPcm, "wav pcm", rate, channels, null),
            AudioCodec.OggVorbis => new AudioInfo(AudioFormat.OggVorbis, "ogg vorbis", rate, channels, null),
            null => new AudioInfo(AudioFormat.Unknown, "unknown audio", rate, channels, null),
            AudioCodec codec => new AudioInfo(AudioFormat.Unknown, $"codec {(ushort)codec}", rate, channels, null),
        };
    }

    // True while the decoder is still being opened on the thread pool.
    internal bool IsOpening => _decoded == null && _error == null && _opening is { IsCompleted: false };

    // Waits at most `max` for the decoder to open (automation's short, bounded wait, so a small
    // file answers at once). Returns at once when it is already open or failed. UI thread.
    internal void WaitForOpen(TimeSpan max)
    {
        if (_opening is { IsCompleted: false } opening)
        {
            ((IAsyncResult)opening).AsyncWaitHandle.WaitOne(max);
        }
        EnsureOpen();
    }

    // Takes the opened decoder or records why it could not open, once the open has finished; never
    // waits for it. True when the player can play. UI thread.
    private bool EnsureOpen()
    {
        if (_decoded != null)
        {
            return true;
        }
        if (_error != null || _tornDown || _opening is not { IsCompleted: true } opening)
        {
            return false;
        }
        try
        {
            _decoded = opening.GetAwaiter().GetResult(); // completed: does not block
            double total = _decoded.Reader.TotalTime.TotalSeconds;
            _scrub.Maximum = total > 0 ? total : 1;
            SetScrub(0);
        }
        catch (Exception ex)
        {
            _error = ex is AudioDecodeException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
        }
        _opening = null;
        UpdateInfo();
        UpdateTimeLabel();
        return _decoded != null;
    }

    // Posted when the open finishes: takes the result, and starts a Play the button asked for
    // while it was opening.
    private void OnOpened()
    {
        bool ready = EnsureOpen();
        if (ready && _playWhenOpen)
        {
            Play();
        }
        _playWhenOpen = false;
    }

    // Opens the output device on first use. False (with the reason recorded) when there is none.
    private bool EnsureOutput()
    {
        if (_output != null)
        {
            return true;
        }
        try
        {
            var output = new WaveOutEvent();
            output.Init(_decoded!.Output);
            output.PlaybackStopped += OnPlaybackStopped;
            _output = output;
            return true;
        }
        catch (Exception ex)
        {
            _error = $"the audio output device could not be opened ({ex.Message})";
            UpdateInfo();
            return false;
        }
    }

    // --- the transport, also driven by MainWindow.AudioControl --------------------------------------

    // Null when it can play; "'<path>' is still opening; try again" while the decoder opens;
    // otherwise "cannot play <format>: <reason>".
    internal string? Refusal => EnsureOpen() ? null
        : IsOpening ? $"'{Entry.Path}' is still opening; try again"
        : $"cannot play {_format.Name}: {_error}";

    internal string? Play()
    {
        if (Refusal is { } refusal)
        {
            return refusal;
        }
        if (_state == "playing")
        {
            return null;
        }
        if (!EnsureOutput())
        {
            return $"cannot play {_format.Name}: {_error}";
        }
        _output!.Play();
        _state = "playing";
        _playButton.Content = "Pause";
        _timer.Start();
        return null;
    }

    internal string? Pause()
    {
        if (Refusal is { } refusal)
        {
            return refusal;
        }
        if (_state == "playing")
        {
            _output?.Pause();
            _state = "paused";
            _playButton.Content = "Play";
            _timer.Stop();
            Tick();
        }
        return null;
    }

    // Stops and rewinds to the start.
    internal string? Stop()
    {
        _playWhenOpen = false;
        if (Refusal is { } refusal)
        {
            return refusal;
        }
        _timer.Stop();
        _state = "stopped";
        _output?.Stop();
        _decoded!.Reader.CurrentTime = TimeSpan.Zero;
        SetScrub(0);
        _playButton.Content = "Play";
        UpdateTimeLabel();
        return null;
    }

    // Moves to `seconds` (clamped to the duration); keeps playing if it was. A stopped player
    // becomes paused at the new position.
    internal string? Seek(double seconds)
    {
        if (Refusal is { } refusal)
        {
            return refusal;
        }
        SeekTo(seconds);
        SetScrub(_decoded!.Reader.CurrentTime.TotalSeconds);
        if (_state == "stopped" && seconds > 0)
        {
            _state = "paused";
        }
        return null;
    }

    // The player's state for automation: "opening" until the decoder has opened (the duration is
    // then the header's, or 0), else "playing" / "paused" / "stopped". Never waits.
    internal AudioStatus Status()
    {
        EnsureOpen();
        string state = IsOpening ? "opening" : _state;
        var reader = _decoded?.Reader;
        return new AudioStatus(
            Entry.Path,
            _format.Name,
            _format.SampleRate > 0 ? _format.SampleRate : reader?.WaveFormat.SampleRate ?? 0,
            _format.Channels > 0 ? _format.Channels : reader?.WaveFormat.Channels ?? 0,
            DurationSec,
            reader?.CurrentTime.TotalSeconds ?? 0,
            state,
            _error is null ? null : $"cannot play {_format.Name}: {_error}");
    }

    internal double DurationSec => _decoded?.Reader.TotalTime.TotalSeconds ?? _format.DurationSec ?? 0;

    private void TogglePlay()
    {
        if (_state == "playing")
        {
            Pause();
        }
        else if (IsOpening)
        {
            _playWhenOpen = true; // starts when the open lands (OnOpened)
        }
        else
        {
            Play();
        }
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
        if (_decoded == null) return;
        var reader = _decoded.Reader;
        double clamped = Math.Clamp(seconds, 0, reader.TotalTime.TotalSeconds);
        reader.CurrentTime = TimeSpan.FromSeconds(clamped);
        UpdateTimeLabel();
    }

    private void Tick()
    {
        if (_decoded == null || _dragging) return;
        SetScrub(_decoded.Reader.CurrentTime.TotalSeconds);
        UpdateTimeLabel();
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        // WaveOutEvent raises this on its own thread for both an explicit Stop and reaching the
        // end of the stream; either way the transport returns to a stopped state, rewound at the end.
        // It is delivered late (through the UI sync context): after a quick stop-then-play the old
        // event arrives while the device is playing again. So an event that finds the device
        // playing is stale and ignored; only a device that has really stopped resets the transport.
        Dispatcher.UIThread.Post(() =>
        {
            if (_tornDown || _decoded == null || _output?.PlaybackState == PlaybackState.Playing)
            {
                return;
            }
            _timer.Stop();
            _playButton.Content = "Play";
            if (_state == "playing")
            {
                _state = "stopped";
            }
            var reader = _decoded.Reader;
            if (reader.CurrentTime >= reader.TotalTime - TimeSpan.FromMilliseconds(120))
            {
                reader.CurrentTime = TimeSpan.Zero;
                SetScrub(0);
            }
            if (e.Exception is { } ex)
            {
                _error = $"playback failed ({ex.Message})";
                UpdateInfo();
            }
            UpdateTimeLabel();
        });
    }

    // "<name>    <format>  <rate> Hz  <ch> ch  <duration>", or the reason it cannot play.
    private void UpdateInfo()
    {
        if (_error != null)
        {
            _info.Text = $"{_fileName}    cannot play {_format.Name}: {_error}";
            return;
        }
        var wf = _decoded?.Reader.WaveFormat;
        int rate = _format.SampleRate > 0 ? _format.SampleRate : wf?.SampleRate ?? 0;
        int channels = _format.Channels > 0 ? _format.Channels : wf?.Channels ?? 0;
        double? duration = _decoded is null ? _format.DurationSec : DurationSec;
        var text = new System.Text.StringBuilder($"{_fileName}    {_format.Name}");
        if (rate > 0) text.Append($"  {rate} Hz");
        if (channels > 0) text.Append($"  {channels} ch");
        if (duration is double d && d > 0) text.Append($"  {Fmt(d)}");
        _info.Text = text.ToString();
    }

    private void UpdateTimeLabel()
    {
        double cur = _decoded?.Reader.CurrentTime.TotalSeconds ?? 0;
        _time.Text = $"{Fmt(cur)} / {Fmt(DurationSec)}";
    }

    private static string Fmt(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds)) seconds = 0;
        int total = (int)seconds;
        return $"{total / 60}:{total % 60:D2}";
    }

    private void Teardown()
    {
        _tornDown = true;
        _timer.Stop();
        if (_output != null)
        {
            _output.PlaybackStopped -= OnPlaybackStopped;
            _output.Dispose();
            _output = null;
        }
        _decoded?.Dispose();
        _decoded = null;
        // A decoder still opening is disposed when it finishes: nothing will show it.
        _opening?.ContinueWith(t =>
        {
            if (t.Status == TaskStatus.RanToCompletion)
            {
                t.Result.Dispose();
            }
        }, TaskScheduler.Default);
        _opening = null;
        _state = "stopped";
        _error ??= "the player was closed";
    }
}
