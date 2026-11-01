namespace Hba.Workbench;

// Window-free validation for the audio_control tool arguments (WB-0060).
public static class AudioArgs
{
    public static readonly string[] Actions = { "play", "pause", "stop", "seek", "state" };

    // Returns the normalised (lower-case) action, or an error message. positionSec must be >= 0 and finite;
    // the upper bound (the duration) is checked by the host, which knows the track.
    public static (string? Action, string? Error) Validate(string? action, double? positionSec)
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            return (null, "'action' is required.");
        }
        string act = action.Trim().ToLowerInvariant();
        if (Array.IndexOf(Actions, act) < 0)
        {
            return (null, $"unknown action '{action}' - valid actions: {string.Join(", ", Actions)}.");
        }
        if (positionSec is double p && (double.IsNaN(p) || double.IsInfinity(p) || p < 0))
        {
            return (null, "'positionSec' must be a number >= 0.");
        }
        if (act == "seek" && positionSec is null)
        {
            return (null, "'positionSec' is required for seek.");
        }
        return (act, null);
    }
}
