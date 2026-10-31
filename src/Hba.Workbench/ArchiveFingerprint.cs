using System.Collections.Generic;
using Hba.Core;

namespace Hba.Workbench;

// A cheap logical fingerprint of an archive: paths, types, per-entry content hashes and meta
// (frame tables etc.) - NOT the raw pixels, so it is fast. Compared against the fingerprint
// taken at open/save to detect unsaved changes (and clears itself if edits are reverted).
// Touches no window state: the open path computes it on the thread pool, the dirty check on the UI thread.
internal static class ArchiveFingerprint
{
    public static byte[] Compute(Archive archive)
    {
        var buf = new List<byte>();
        foreach (var e in archive.EntriesUnsorted())
        {
            buf.AddRange(System.Text.Encoding.UTF8.GetBytes(e.Path));
            buf.Add((byte)e.Type);
            buf.AddRange(e.ContentHash);
            switch (e.Type)
            {
                case EntryType.Spritesheet when e.Sheet is { } s:
                    AddU16(buf, s.SheetW); AddU16(buf, s.SheetH); AddU16(buf, s.LogicalW); AddU16(buf, s.LogicalH);
                    AddU32(buf, (uint)s.Frames.Count);
                    foreach (var f in s.Frames)
                    {
                        AddU16(buf, f.X); AddU16(buf, f.Y); AddU16(buf, f.W); AddU16(buf, f.H);
                        AddU16(buf, (ushort)f.PivotX); AddU16(buf, (ushort)f.PivotY);
                    }
                    break;
                case EntryType.Image when e.Image is { } im:
                    AddU16(buf, im.Width); AddU16(buf, im.Height); AddU16(buf, im.LogicalW); AddU16(buf, im.LogicalH);
                    break;
                case EntryType.Audio when e.Audio is { } au:
                    AddU32(buf, au.SampleRate); AddU16(buf, au.Channels); AddU16(buf, (ushort)au.Codec); AddU32(buf, au.FrameCount);
                    break;
            }
        }
        return Hba.Core.Hashing.HashContent(buf.ToArray());
    }

    private static void AddU16(List<byte> b, ushort v) { b.Add((byte)v); b.Add((byte)(v >> 8)); }
    private static void AddU32(List<byte> b, uint v) { b.Add((byte)v); b.Add((byte)(v >> 8)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 24)); }
}
