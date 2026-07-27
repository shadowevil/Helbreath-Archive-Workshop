using Hba.Core;

namespace Hba.Workbench;

// Tracks one archive open in the workspace: its on-disk path, the loaded Archive, the key it
// was opened with (needed to save encrypted archives), and its root tree node. Every TreeNode
// carries a reference to its owner so edits know what to mutate and where to save.
public sealed class OpenArchive
{
    public string Path;
    public Archive Archive;
    public byte[] Key;
    public TreeNode Root = null!;
    public string BaseName = "";
    public byte[] CleanHash = System.Array.Empty<byte>(); // logical fingerprint at last open/save
    public bool Saving; // a save of this archive is writing to disk right now (blocks re-entry)

    // Split policy for this archive: whether saves cap it into <=PartSizeMB volumes. Seeded from
    // the file on open (a spanned .hba reports its own cap) and editable via Tools > Archive splitting.
    public SplitConfig Split = new SplitConfig(false, 99);

    public OpenArchive(string path, Archive archive, byte[] key)
    {
        Path = path;
        Archive = archive;
        Key = key;
    }
}
