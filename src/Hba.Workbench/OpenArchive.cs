using System.Collections.Generic;
using Hba.Core;

namespace Hba.Workbench;

// One entry a refused save named as corrupt: its archive path and the library's reason.
public sealed record CorruptEntry(string Path, string Error);

// Why the last save of an archive failed. Message is the text also shown in the status bar;
// CorruptEntries is non-null only when the save was refused for corrupt entries
// (Hba.Core.CorruptEntriesException), in the library's order (sorted by path).
public sealed record SaveFailure(string Message, System.Collections.Generic.IReadOnlyList<CorruptEntry>? CorruptEntries);

// How one MainWindow.LoadArchiveAsync call ended. Message is the text it left in the status bar
// (the workspace summary on success, the reason on failure), captured as that open finished.
// PendingSaveFiles: when the open itself failed and ".tmp" files of an interrupted save stand next
// to the set (Archive.FindSaveTempFiles), their full paths; null otherwise (WB-0015).
internal sealed record LoadOutcome(bool Ok, string Message, IReadOnlyList<string>? PendingSaveFiles = null);

// Tracks one archive open in the workspace: its on-disk path, the loaded Archive, the key it
// was opened with (needed to save encrypted archives), and its root tree node. Every TreeNode
// carries a reference to its owner so edits know what to mutate and where to save.
public sealed class OpenArchive
{
    public string Path;
    public Archive Archive;
    public byte[] Key;
    public string? KeyId; // the key store id of the key that opened it; null for an unencrypted archive or a key no longer in the store
    public TreeNode Root = null!;
    public string BaseName = "";
    public byte[] CleanHash = System.Array.Empty<byte>(); // logical fingerprint at last open/save
    public bool Saving; // a save of this archive is writing to disk right now (blocks re-entry)
    // Automation's extract_all is reading it right now: saves and edits are refused (auto-save waits).
    // Set and cleared on the UI thread; ExtractingChanged lets an open editor go read-only and back.
    public bool Extracting
    {
        get => _extracting;
        set
        {
            if (_extracting != value)
            {
                _extracting = value;
                ExtractingChanged?.Invoke();
            }
        }
    }

    private bool _extracting;

    public event System.Action? ExtractingChanged;
    public int EditStamp; // bumped by every MarkDirty: a reload that started earlier sees it moved
    public int SaveStamp; // bumped as every save starts: a reload that started earlier sees it moved

    // Split policy for this archive: whether saves cap it into <=PartSizeMB volumes. Seeded from
    // the file on open (a spanned .hba reports its own cap) and editable via Tools > Archive splitting.
    public SplitConfig Split = new SplitConfig(false, 99);

    // The split policy the files on disk were last written (or opened) under. A Split that differs
    // from it is a pending change the next save applies, so it counts as unsaved (WB-0021).
    public SplitConfig SavedSplit = new SplitConfig(false, 99);

    // True when the split policy was changed since the last open / save (records compare by value,
    // so changing it back clears it).
    public bool LayoutPending => Split != SavedSplit;

    // The dirty rule, given the archive's current logical fingerprint: unsaved when the content differs
    // from the last open / save, or the split policy is pending. The Compression level is a global
    // setting and never makes an archive dirty.
    public bool IsDirtyGiven(System.ReadOnlySpan<byte> stateHash) =>
        LayoutPending || !stateHash.SequenceEqual(CleanHash);

    // The compression level this archive is ASSUMED to be stored at: the Compression setting when it
    // was opened / reloaded, then the level of every successful save. A save at another level
    // recompresses the whole archive (an ordinary save copies unchanged entries as they are stored).
    public int BaselineLevel;

    // The last successful save: the level passed to SaveSplit, and whether it recompressed every entry.
    public int LastSaveLevel;
    public bool LastSaveRecompressed;

    // The last save's failure: cleared when a save starts, set when it fails. Left alone by the
    // "already saving" busy return, which is not a save.
    public SaveFailure? LastSaveFailure;

    public OpenArchive(string path, Archive archive, byte[] key)
    {
        Path = path;
        Archive = archive;
        Key = key;
    }
}
