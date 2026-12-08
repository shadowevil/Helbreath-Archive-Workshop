using System;
using System.Collections.Generic;

namespace Hba.Workbench;

// get_clipboard's reply (WB-0065). The clipboard may hold a secret copied in another app, so Text is
// returned only when the Workbench made the current clipboard content (FromWorkbench); otherwise Text is
// null and TextWithheld is true, and TextLength / TextSha256 are null too (a hash or length of a short
// password gives it away). Text is cut at MaxTextChars UTF-16 chars
// (TextTruncated says so). Image size and hash are always returned.
public sealed record ClipboardResult(
    bool Ok,
    IReadOnlyList<string> Formats,
    string? Text,
    bool TextTruncated,
    bool TextWithheld,
    int? TextLength,
    string? TextSha256,
    int? ImageWidth,
    int? ImageHeight,
    string? ImageRgbaSha256,
    string? Error = null)
{
    public const int MaxTextChars = 64 * 1024;

    public static ClipboardResult Failed(string error) =>
        new(false, Array.Empty<string>(), null, false, false, null, null, null, null, null, error);

    // Cuts text to MaxTextChars without splitting a surrogate pair.
    public static (string? Text, bool Truncated) Truncate(string? text, int max = MaxTextChars)
    {
        if (text is null || text.Length <= max)
        {
            return (text, false);
        }
        int cut = max;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }
        return (text.Substring(0, cut), true);
    }

    public static ClipboardResult From(ClipboardContent c)
    {
        bool hasText = c.Text is not null || c.TextSha256 is not null;
        bool withheld = hasText && !c.FromWorkbench;
        var (text, truncated) = withheld ? ((string?)null, false) : Truncate(c.Text);
        // A hash or length of foreign text would give a short secret away: only the Workbench's own text gets them.
        int? length = withheld ? null : c.TextLength ?? c.Text?.Length;
        string? sha = withheld ? null : c.TextSha256;
        return new ClipboardResult(true, c.Formats ?? Array.Empty<string>(), text, truncated, withheld,
            length, sha, c.ImageWidth, c.ImageHeight, c.ImageRgbaSha256);
    }
}
