namespace Hba.Workbench;

// A spanned save whose part size Hba.Core cannot use (WB-0023), free of any window state. Hba.Core
// refuses, before it writes anything, a cap smaller than the primary file's fixed overhead (header,
// footer, parts table and the archive directory) with PartSizeTooSmallException, which carries the
// smallest workable size (HBA-0062). The Workbench sets part sizes in whole MB, so the message names
// that minimum rounded up to the next MB, and the fix.
internal static class SplitLimit
{
    private const long MiB = 1024 * 1024;

    // The smallest whole-MB part size that holds `minimumBytes`.
    public static int MinimumMB(long minimumBytes) => (int)System.Math.Max(1, (minimumBytes + MiB - 1) / MiB);

    // The save's answer for that refusal. `fromArchive` says the part size is the archive's own (read
    // from it when it was opened) rather than one picked in Tools > Archive splitting.
    public static string Message(string name, int partSizeMB, bool fromArchive, long minimumBytes) =>
        $"Save refused: {name} is split into {partSizeMB} MB parts " +
        $"({(fromArchive ? "its own part size, read from the archive" : "set in Tools > Archive splitting")}), " +
        $"too small to hold its archive directory: the smallest workable part size is {MinimumMB(minimumBytes)} MB " +
        $"({minimumBytes:N0} bytes). Re-split it with a part size of at least {MinimumMB(minimumBytes)} MB " +
        "(Tools > Archive splitting...), then save. Nothing was written.";
}
