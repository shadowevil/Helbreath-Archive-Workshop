using System.Collections.Generic;

namespace Hba.Workbench;

// The save's disk proof, free of any window state (MainWindow.SaveArchiveAsync runs it on the thread
// pool while it still holds the save guard): every file the save swapped into place is read back from
// disk and hashed. Streamed through a fixed buffer, so memory stays constant whatever the volume size
// (a whole-file read peaked at the largest volume and could not read a file over 2 GB, WB-0019).
internal static class DiskProof
{
    private const int BufferSize = 1 << 20;

    public static IReadOnlyList<SavedFile> Read(IEnumerable<string> written)
    {
        var list = new List<SavedFile>();
        byte[] buffer = new byte[BufferSize];
        foreach (string f in written)
        {
            var (bytes, sha256) = Hash(f, buffer);
            list.Add(new SavedFile(System.IO.Path.GetFullPath(f), bytes, sha256));
        }
        return list;
    }

    // SHA-256 of the file's bytes (lower-case hex) and how many bytes were hashed: the size reported is
    // the count actually read, not a length taken separately.
    public static (long Bytes, string Sha256) Hash(string path, byte[] buffer)
    {
        using var fs = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read,
            System.IO.FileShare.Read, 1, System.IO.FileOptions.SequentialScan);
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        long total = 0;
        int n;
        while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            sha.AppendData(buffer, 0, n);
            total += n;
        }
        return (total, System.Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
    }
}
