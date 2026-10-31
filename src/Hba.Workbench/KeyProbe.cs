using System.Linq;
using Hba.Core;

namespace Hba.Workbench;

// The open path's key checks, free of any window state (they run on the thread pool inside
// ArchiveOpener). Kept in one place so the interim probe can be swapped for the library's own key
// check (Archive.PeekHeader / VerifyKey, WB-0042) without touching the open path's callers.
internal static class KeyProbe
{
    // How many of the smallest encrypted entries Probe reads.
    public const int MaxProbes = 3;

    // Reads the file's header (not the archive) and reports whether it names an encryption algorithm,
    // the same test Archive.Open applies. Lets "encrypted, no key" be told apart without the library's
    // exception text. An unreadable or non-archive file returns false: the open reports its own error.
    public static bool HeaderSaysEncrypted(string path)
    {
        try
        {
            using var fs = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read,
                System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
            var head = new byte[Format.HeaderSize];
            fs.ReadExactly(head);
            for (int i = 0; i < Format.Magic.Length; i++)
            {
                if (head[i] != Format.Magic[i])
                {
                    return false;
                }
            }
            // magic(4) version(2) flags(2) uuid(16), then the encryption algorithm as a little-endian u32
            return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(24)) != (uint)EncryptionAlgo.None;
        }
        catch (System.Exception)
        {
            return false;
        }
    }

    // True when `ex`, or any exception it wraps, is the library's AEAD authentication failure.
    public static bool IsAuthFailure(System.Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is System.IO.InvalidDataException && e.Message.Contains("decrypt/authentication failed"))
            {
                return true;
            }
        }
        return false;
    }

    // Interim wrong-key check (hba-lib has no key-check tag yet, upstream HBA-0054): Archive.Open
    // accepts any 32-byte key, and a wrong one only fails when an entry is read. Reads the smallest
    // few encrypted entries; returns how many were probed when ALL of them failed authentication
    // (a wrong key), else 0. One failing entry among readable ones is a damaged entry, not a wrong key.
    public static int Probe(Archive archive)
    {
        var probes = archive.EntriesUnsorted()
            .Where(e => (e.OnDiskFlags & Format.EntryFlagEncrypted) != 0 && !e.IsMaterialized)
            .OrderBy(e => e.StoredSize)
            .Take(MaxProbes)
            .ToList();
        if (probes.Count == 0)
        {
            return 0;
        }
        int failed = 0;
        foreach (var e in probes)
        {
            try
            {
                _ = e.Raw;
                e.Unload(); // residency stays as it was
            }
            catch (System.Exception ex)
            {
                if (IsAuthFailure(ex))
                {
                    failed++;
                }
            }
        }
        return Classify(probes.Count, failed);
    }

    // The probe's verdict: `probed` (a wrong key) when every probed entry failed authentication,
    // else 0 (the key is right; a lone failure is a damaged entry, reported when it is read).
    public static int Classify(int probed, int failed) =>
        probed > 0 && failed == probed ? probed : 0;
}
