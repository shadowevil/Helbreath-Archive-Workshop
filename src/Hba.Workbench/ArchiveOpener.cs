using System.Collections.Generic;
using Hba.Core;

namespace Hba.Workbench;

// Why an open failed, for the interactive open paths that answer a key problem with a keyfile
// prompt: no key was available for an encrypted archive, no offered key fitted, or anything else.
internal enum OpenFailure { Other, NeedsKey, WrongKey }

// What the off-thread half of an open produced: the archive that opened (null on failure), the
// key and store entry that opened it, its clean fingerprint, and on failure why, for StatusText.
internal sealed record OpenAttempt(
    Archive? Archive, byte[] Key, StoredKey? Stored, byte[]? CleanHash, OpenFailure Failure, string? Error);

internal static class ArchiveOpener
{
    // The off-thread half of an open: peeks at the header, opens the archive with each candidate key in
    // turn, checks an encrypted one for a wrong key (Archive.VerifyKey), and fingerprints the one that opens. Touches no
    // UI or window state (`keys` is a copy of the store taken on the UI thread). An archive it refuses
    // is disposed here; one it returns belongs to the caller. MainWindow.LoadArchiveCoreAsync runs it
    // inside Task.Run.
    public static OpenAttempt Open(
        string path, string name, bool keyGiven, List<(byte[] Bytes, StoredKey? Stored)> keys)
    {
        Archive? archive = null;
        try
        {
            // The keys to try. An unencrypted archive needs none (its one attempt passes an empty key).
            List<(byte[] Bytes, StoredKey? Stored)> candidates;
            if (keyGiven)
            {
                candidates = keys;
            }
            else if (KeyProbe.HeaderSaysEncrypted(path))
            {
                candidates = keys;
                if (candidates.Count == 0)
                {
                    return new OpenAttempt(null, System.Array.Empty<byte>(), null, null, OpenFailure.NeedsKey,
                        $"{name} is encrypted: a 32-byte keyfile is required to open it.");
                }
            }
            else
            {
                candidates = new List<(byte[] Bytes, StoredKey? Stored)> { (System.Array.Empty<byte>(), null) };
            }

            byte[] usedKey = System.Array.Empty<byte>();
            StoredKey? usedStored = null;
            string wrongKeyText = $"Wrong key for {name}: its dictionary failed to decrypt.";
            foreach (var (bytes, stored) in candidates)
            {
                Archive candidate;
                try
                {
                    candidate = Archive.Open(path, bytes);
                }
                catch (WrongKeyException)
                {
                    // Only an encrypted dictionary is read (and so can fail) inside Open itself: its tag
                    // does not authenticate under this key (the trailer hash already ruled out damage).
                    // Caught by type, before the outer handler that reports any other IOException.
                    wrongKeyText = $"Wrong key for {name}: its dictionary failed to decrypt.";
                    continue;
                }
                if (candidate.Encryption != EncryptionAlgo.None && KeyProbe.Probe(candidate) is var probed and > 0)
                {
                    candidate.Dispose(); // opened but refused: do not leave its files held
                    wrongKeyText = $"Wrong key for {name}: its {probed} smallest encrypted entries all failed to decrypt.";
                    continue;
                }
                archive = candidate;
                usedKey = bytes;
                usedStored = stored;
                break;
            }
            if (archive is null)
            {
                return new OpenAttempt(null, System.Array.Empty<byte>(), null, null, OpenFailure.WrongKey, wrongKeyText);
            }
            // An unencrypted archive keeps an empty key and no store id, whatever key was offered.
            if (archive.Encryption == EncryptionAlgo.None)
            {
                usedKey = System.Array.Empty<byte>();
                usedStored = null;
            }
            return new OpenAttempt(archive, usedKey, usedStored, ArchiveFingerprint.Compute(archive), OpenFailure.Other, null);
        }
        catch (System.Exception ex)
        {
            archive?.Dispose(); // opened but never handed back: do not leave its files held
            return new OpenAttempt(null, System.Array.Empty<byte>(), null, null, OpenFailure.Other, $"Could not open: {ex.Message}");
        }
    }
}
