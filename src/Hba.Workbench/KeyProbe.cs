using System.Linq;
using Hba.Core;

namespace Hba.Workbench;

// The open path's key checks, free of any window state (they run on the thread pool inside
// ArchiveOpener). Thin wrappers over the library's own checks (Archive.PeekHeader and
// Archive.VerifyKey, WB-0042) that turn their answers into what the open path words for the user.
// A wrong key failing an encrypted dictionary is Archive.Open's own WrongKeyException (ArchiveOpener).
internal static class KeyProbe
{
    // How many of the smallest encrypted entries Archive.VerifyKey trial-decrypts (its private
    // KeyProbeCount); only used to word the wrong-key message.
    public const int MaxProbes = 3;

    // True when the file's header names an encryption algorithm (HeaderInfo.Encrypted, the same test
    // Archive.Open applies; AnyEntryEncrypted is a per-entry flag and not what decides a key is needed).
    // Lets "encrypted, no key" be told apart without the library's exception text. A non-archive file
    // gives false from PeekHeader; an unreadable one throws there and gives false here: the open that
    // follows reports its own error.
    public static bool HeaderSaysEncrypted(string path)
    {
        try
        {
            return Archive.PeekHeader(path).Encrypted;
        }
        catch (System.Exception ex) when (ex is System.IO.IOException or System.UnauthorizedAccessException)
        {
            return false;
        }
    }

    // The wrong-key check after Archive.Open (which accepts any 32-byte key unless it has a dictionary
    // to authenticate). Returns how many entries were probed when Archive.VerifyKey says the key is
    // wrong (every probed entry failed authentication), else 0. Any other failure of the check (a probe
    // that could not be read at all) says nothing about the key: the open goes ahead and that entry
    // reports its own error when it is read, as a damaged entry, not a wrong key.
    public static int Probe(Archive archive)
    {
        try
        {
            archive.VerifyKey();
            return 0;
        }
        catch (WrongKeyException)
        {
            // At least 1: a 0 here would read as "not a wrong key" and accept the key.
            return System.Math.Max(1, ProbeCount(archive));
        }
        catch (System.Exception)
        {
            return 0;
        }
    }

    // How many entries VerifyKey trial-decrypts: the encrypted entries on disk, capped at MaxProbes.
    public static int ProbeCount(Archive archive) =>
        System.Math.Min(MaxProbes, archive.EntriesUnsorted().Count(e => (e.OnDiskFlags & Format.EntryFlagEncrypted) != 0));
}
