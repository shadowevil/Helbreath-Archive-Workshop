using System;
using System.Buffers.Binary;
using Hba.Core;

namespace Hba.Workbench;

// A cheap logical fingerprint of an archive: paths, types, per-entry content hashes and meta
// (frame tables etc.) - NOT the raw pixels, so it is fast. Compared against the fingerprint
// taken at open/save to detect unsaved changes (and clears itself if edits are reverted).
// Touches no window state: the open path computes it on the thread pool, the dirty check on the UI thread.
//
// The bytes are fed to a streaming XXH128 (the same digest and byte order as Hashing.HashContent over
// their concatenation), so a dirty check allocates almost nothing whatever the archive's size. It used
// to gather them in a List<byte> first: about 220 bytes of large-object garbage per entry on every
// dirty check, which every edit, every save and every MCP get_state runs (WB-0048).
internal static class ArchiveFingerprint
{
    public static byte[] Compute(Archive archive)
    {
        var hash = new System.IO.Hashing.XxHash128();
        Span<byte> field = stackalloc byte[12];
        byte[]? pathBuffer = null;
        try
        {
            foreach (var e in archive.EntriesUnsorted())
            {
                int pathBytes = System.Text.Encoding.UTF8.GetByteCount(e.Path);
                if (pathBuffer is null || pathBuffer.Length < pathBytes)
                {
                    if (pathBuffer is not null)
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(pathBuffer);
                    }
                    pathBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Max(256, pathBytes));
                }
                int written = System.Text.Encoding.UTF8.GetBytes(e.Path, pathBuffer);
                hash.Append(pathBuffer.AsSpan(0, written));
                field[0] = (byte)e.Type;
                hash.Append(field[..1]);
                hash.Append(e.ContentHash);
                switch (e.Type)
                {
                    case EntryType.Spritesheet when e.Sheet is { } s:
                        U16(field, 0, s.SheetW); U16(field, 2, s.SheetH); U16(field, 4, s.LogicalW); U16(field, 6, s.LogicalH);
                        BinaryPrimitives.WriteUInt32LittleEndian(field[8..], (uint)s.Frames.Count);
                        hash.Append(field[..12]);
                        foreach (var f in s.Frames)
                        {
                            U16(field, 0, f.X); U16(field, 2, f.Y); U16(field, 4, f.W); U16(field, 6, f.H);
                            U16(field, 8, (ushort)f.PivotX); U16(field, 10, (ushort)f.PivotY);
                            hash.Append(field[..12]);
                        }
                        break;
                    case EntryType.Image when e.Image is { } im:
                        U16(field, 0, im.Width); U16(field, 2, im.Height); U16(field, 4, im.LogicalW); U16(field, 6, im.LogicalH);
                        hash.Append(field[..8]);
                        break;
                    case EntryType.Audio when e.Audio is { } au:
                        BinaryPrimitives.WriteUInt32LittleEndian(field, au.SampleRate);
                        U16(field, 4, au.Channels); U16(field, 6, (ushort)au.Codec);
                        BinaryPrimitives.WriteUInt32LittleEndian(field[8..], au.FrameCount);
                        hash.Append(field[..12]);
                        break;
                }
            }
        }
        finally
        {
            if (pathBuffer is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(pathBuffer);
            }
        }
        // Laid out as Hashing.HashContent lays out its digest (low half, then high half, little-endian).
        UInt128 digest = hash.GetCurrentHashAsUInt128();
        var result = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(0, 8), (ulong)digest);
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(8, 8), (ulong)(digest >> 64));
        return result;
    }

    private static void U16(Span<byte> b, int at, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b[at..], v);
}
