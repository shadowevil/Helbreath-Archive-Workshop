using System.Globalization;
using Hba.Core;

namespace Hba.Workbench;

// The audio player of the current entry, driven by automation (WB-0060, audio_control). Playback
// changes nothing in the archive: no undo history, no dirty mark.
public partial class MainWindow
{
    // Acts on the audio player of the CURRENT entry (the one select_entry / a tree click shows).
    // action: "play" | "pause" | "stop" | "seek" (needs positionSec) | "state". UI thread.
    // Refusals (Ok=false, Status may be null):
    //   "no entry is selected"
    //   "current entry '<path>' is not audio"
    //   "cannot play <format>: <reason>"   (decoder missing or failed; Status carries Error)
    //   "'positionSec' is required for seek" / "'positionSec' must be between 0 and <duration>"
    //   "'<path>' is still opening; try again"   (the decoder opens off the UI thread; Status.State "opening")
    // "state" on a player that cannot play is not a refusal: Ok=true, and Status.Error says why.
    // Status.State is "opening" | "playing" | "paused" | "stopped".
    internal (bool Ok, string Message, AudioStatus? Status) AudioControl(string action, double? positionSec)
    {
        if (_currentEntry is not { } entry)
        {
            return (false, "no entry is selected", null);
        }
        AudioPlayerView? player;
        try
        {
            player = CurrentAudioPlayer(entry);
        }
        catch (System.Exception ex)
        {
            return (false, $"could not read '{entry.Path}': {ex.Message}", null);
        }
        if (player is null)
        {
            return (false, $"current entry '{entry.Path}' is not audio", null);
        }

        // A short, bounded wait for the decoder (opened on the thread pool when the view was
        // built), so a just-selected small file answers at once. A slow open (a long mp3's seek
        // table, Media Foundation) is not waited for: state reports "opening" and the transport
        // actions refuse with "still opening; try again".
        player.WaitForOpen(OpenWait);

        string verb = action.ToLowerInvariant();
        string? refusal;
        switch (verb)
        {
            case "play": refusal = player.Play(); break;
            case "pause": refusal = player.Pause(); break;
            case "stop": refusal = player.Stop(); break;
            case "state": refusal = null; break;
            case "seek":
                if (positionSec is not double pos)
                {
                    return (false, "'positionSec' is required for seek", player.Status());
                }
                refusal = player.Refusal;
                if (refusal is null)
                {
                    double duration = player.DurationSec;
                    if (double.IsNaN(pos) || pos < 0 || pos > duration)
                    {
                        return (false, $"'positionSec' must be between 0 and {Num(duration)}", player.Status());
                    }
                    refusal = player.Seek(pos);
                }
                break;
            default:
                return (false, $"unknown action '{action}' - use play, pause, stop, seek or state.", player.Status());
        }

        var status = player.Status();
        if (refusal is not null)
        {
            return (false, refusal, status);
        }
        string message = status.Error is { } error && verb == "state"
            ? $"state: {error}"
            : $"{verb}: {status.State} at {Num(status.PositionSec)}s of {Num(status.DurationSec)}s ({status.Format})";
        return (true, message, status);
    }

    // The player on screen for `entry`; when the view is not built yet (still loading) or shows
    // something else, a player is built and shown now if the entry is audio. Null when it is not.
    private AudioPlayerView? CurrentAudioPlayer(Entry entry)
    {
        if (ViewerHost.Content is AudioPlayerView shown && ReferenceEquals(shown.Entry, entry))
        {
            return shown;
        }
        if (entry.Type is not (EntryType.Audio or EntryType.Data))
        {
            return null;
        }
        AudioInfo? info = AudioProbe.Detect(entry.Raw, entry.Path);
        if (info is null && entry.Type == EntryType.Data)
        {
            return null;
        }
        // Drop a view still being decoded for it, so it does not replace this player when it lands.
        SupersedeView();
        var player = new AudioPlayerView(entry, info);
        ViewerHost.Content = player;
        return player;
    }

    private static readonly System.TimeSpan OpenWait = System.TimeSpan.FromMilliseconds(250);

    private static string Num(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
