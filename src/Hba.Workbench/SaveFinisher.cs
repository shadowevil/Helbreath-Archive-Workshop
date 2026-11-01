using System.Collections.Generic;
using System.Linq;
using Hba.Core;

namespace Hba.Workbench;

// What MainWindow.FinishSaveAsync did (WB-0015).
//   Ok: Archive.FinishSave ran and returned, finished or refused (a refusal changes nothing on disk).
//     False when the Workbench refused before calling it (the set is open in the workspace, no such
//     file) or it threw (a swap or the final verify failed; Detail has the library's message).
//   Finished: the kept ".tmp" files were swapped into place and the set verifies from its final names.
//   Reason: the FinishSaveRefusal name (NoTmp, CurrentSetVerifies, CandidatesInvalid, KeyRequired)
//     when it refused; "" when it finished; "ArchiveOpen" / "NotFound" / "Error" for the Workbench's
//     own refusals and a thrown failure ("SaveInProgress" while a save is writing).
//   Swapped / Removed: the final paths swapped in and the stale parts removed (empty unless Finished).
//   Detail: the library's detail (or exception message), null when there is none.
internal sealed record FinishOutcome(bool Ok, string Message, bool Finished, string Reason,
    IReadOnlyList<string> Swapped, IReadOnlyList<string> Removed, string? Detail);

// The off-thread half of finishing an interrupted save, free of any window state: picks the key and
// runs Archive.FinishSave. The caller (MainWindow.FinishSaveAsync) has already checked that no part of
// the set is open in the workspace.
internal static class SaveFinisher
{
    // The primary path of the set a picked file belongs to: "x.hba.tmp" -> "x.hba",
    // "x.hbap2" / "x.hbap2.tmp" -> "x.hba" (when that primary or its ".tmp" exists), else the path.
    public static string PrimaryOf(string picked)
    {
        string path = System.IO.Path.GetFullPath(picked);
        if (path.EndsWith(".tmp", System.StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }
        var m = System.Text.RegularExpressions.Regex.Match(path, @"^(.+)p\d+$");
        if (m.Success)
        {
            string primary = m.Groups[1].Value;
            if (System.IO.File.Exists(primary) || System.IO.File.Exists(primary + ".tmp"))
            {
                return primary;
            }
        }
        return path;
    }

    // Finishes the save of the set at `path`. With `key` given only that key is used. With no key and
    // an encrypted set, the stored keys are tried in the order given (most recently used first): a
    // CandidatesInvalid answer moves on to the next key, since under a wrong key neither set verifies
    // and FinishSave changes nothing. (No cheaper key check is used first: a half-swapped set can
    // fail VerifyKey under the right key, its index pointing into parts that are not yet swapped.)
    // No keys at all for an encrypted set is KeyRequired. `usedKey` is the key behind the answer.
    public static FinishOutcome Finish(string path, byte[]? key, IReadOnlyList<byte[]> storedKeys, out byte[]? usedKey)
    {
        usedKey = null;
        string name = System.IO.Path.GetFileName(path);
        if (!System.IO.File.Exists(path) && !System.IO.File.Exists(path + ".tmp"))
        {
            return Refused("NotFound", $"Finish save: {path} does not exist (nor its .tmp).");
        }
        bool encrypted = KeyProbe.HeaderSaysEncrypted(path + ".tmp") || KeyProbe.HeaderSaysEncrypted(path);
        IReadOnlyList<byte[]> keys = key is not null ? new[] { key }
            : encrypted ? storedKeys
            : new[] { System.Array.Empty<byte>() };
        if (keys.Count == 0)
        {
            // No key to try: let the library say KeyRequired in its own words.
            keys = new[] { System.Array.Empty<byte>() };
        }

        FinishOutcome? last = null;
        foreach (var k in keys)
        {
            FinishSaveResult result;
            try
            {
                result = Archive.FinishSave(path, k);
            }
            catch (System.Exception ex)
            {
                usedKey = k;
                return new FinishOutcome(false, $"Finish save of {name} failed: {ex.Message}", false, "Error",
                    System.Array.Empty<string>(), System.Array.Empty<string>(), ex.Message);
            }
            usedKey = k;
            last = FromResult(name, result);
            if (result.Reason != FinishSaveRefusal.CandidatesInvalid || key is not null)
            {
                return last;
            }
        }
        // Every stored key gave CandidatesInvalid: a wrong key, or the .tmp files really are not a
        // whole set. The answer names how many keys were tried.
        return keys.Count > 1
            ? last! with { Message = $"{last!.Message} (tried {keys.Count} stored keys)" }
            : last!;
    }

    private static FinishOutcome FromResult(string name, FinishSaveResult r)
    {
        if (r.Finished)
        {
            string removed = r.Removed.Count == 0 ? "" : $", removed {r.Removed.Count} stale part(s)";
            return new FinishOutcome(true, $"Finished the interrupted save of {name}: swapped in {r.Swapped.Count} file(s){removed}; the set verifies.",
                true, "", r.Swapped.ToList(), r.Removed.ToList(), r.Detail);
        }
        string reason = r.Reason?.ToString() ?? "";
        string message = r.Reason switch
        {
            FinishSaveRefusal.NoTmp => $"Nothing to finish for {name}: {r.Detail}",
            FinishSaveRefusal.CurrentSetVerifies => $"{name} was left as it is: {r.Detail}",
            FinishSaveRefusal.CandidatesInvalid => $"Cannot finish the save of {name}: {r.Detail}. Nothing was changed.",
            FinishSaveRefusal.KeyRequired => $"Finish save of {name} needs its key: {r.Detail}",
            _ => $"Finish save of {name} refused: {r.Detail}",
        };
        return new FinishOutcome(true, message, false, reason, System.Array.Empty<string>(), System.Array.Empty<string>(), r.Detail);
    }

    // A refusal by the Workbench itself, before FinishSave is called.
    public static FinishOutcome Refused(string reason, string message) =>
        new(false, message, false, reason, System.Array.Empty<string>(), System.Array.Empty<string>(), null);
}
