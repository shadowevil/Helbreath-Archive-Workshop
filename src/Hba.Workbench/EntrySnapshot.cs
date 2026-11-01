using System.Collections.Generic;
using Hba.Core;

namespace Hba.Workbench;

// A restorable snapshot of an entry's editable state for undo / redo, free of any window state.
// Raw is shared by reference (it is only ever REPLACED wholesale, never mutated in place), so
// frame-only edits cost no pixel copy; the frame list is deep-copied because it is mutated in place.
//
// Raw is captured only when the payload is already resident. An entry whose payload is still on disk
// gets a metadata-only snapshot (Raw null): taking it never reads the file, so an edit of an entry
// that is unreadable on disk cannot throw here, and a metadata edit by path does not load a payload
// just to keep it for undo (WB-0020). ContentHash says which payload the metadata belongs to.
internal sealed class EntrySnapshot
{
    public EntryType Type;
    public byte[]? Raw; // null: metadata only, the payload was not resident
    public byte[] ContentHash = System.Array.Empty<byte>();
    public ushort SheetW, SheetH, SheetLogicalW, SheetLogicalH;
    public List<Frame>? Frames;
    public ImageMeta? Image;

    public static ImageMeta? CloneImageMeta(ImageMeta? im) => im is null
        ? null
        : new ImageMeta { Width = im.Width, Height = im.Height, LogicalW = im.LogicalW, LogicalH = im.LogicalH };

    // `payload`, when given, is the entry's current payload as the caller already read it (an edit
    // that is about to replace the pixels): it is kept whether or not the entry is still resident.
    public static EntrySnapshot Take(Entry e, byte[]? payload = null) => new()
    {
        Type = e.Type,
        Raw = payload ?? ResidentRaw(e),
        ContentHash = (byte[])e.ContentHash.Clone(),
        SheetW = e.Sheet?.SheetW ?? 0,
        SheetH = e.Sheet?.SheetH ?? 0,
        SheetLogicalW = e.Sheet?.LogicalW ?? 0,
        SheetLogicalH = e.Sheet?.LogicalH ?? 0,
        Frames = e.Sheet is { } s ? new List<Frame>(s.Frames) : null,
        Image = CloneImageMeta(e.Image),
    };

    // The snapshot an undo / redo step records of the current state before it restores `restoring`.
    // When that restore replaces the pixels, the current payload is read even if it is not resident
    // (a save unloads it): otherwise the opposite step would be metadata-only over a payload that is
    // about to go, and could never be taken back. An entry whose payload cannot be read gives a
    // metadata-only snapshot, which CanRestoreInto later refuses rather than mixing states.
    public static EntrySnapshot TakeForStep(Entry e, EntrySnapshot restoring)
    {
        byte[]? payload = null;
        if (!restoring.SameContentAs(e) && !e.IsMaterialized)
        {
            try
            {
                payload = e.Raw;
            }
            catch (System.Exception)
            {
                payload = null;
            }
        }
        return Take(e, payload);
    }

    // The payload when it is resident, else null. Never decodes: an Unload landing between the
    // check and the read would make Raw read the file, so that read's failure also gives null.
    private static byte[]? ResidentRaw(Entry e)
    {
        if (!e.IsMaterialized)
        {
            return null;
        }
        try
        {
            return e.Raw;
        }
        catch (System.Exception)
        {
            return null;
        }
    }

    // True when the snapshot's content is the entry's content now (same content hash).
    public bool SameContentAs(Entry e) => e.ContentHash.AsSpan().SequenceEqual(ContentHash);

    // A metadata-only snapshot describes the payload it was taken over; it can be restored only while
    // the entry still holds that payload. The payload is replaced outside the history by Replace entry.
    public bool CanRestoreInto(Entry e) => Raw is not null || SameContentAs(e);

    // Restores the snapshot into `e` (CanRestoreInto must hold). Raw is assigned only when the content
    // differs: an unchanged payload stays as it is (still on disk, so the next save copies it rather
    // than encoding it again). Returns whether the pixels and the type changed.
    public (bool PixelsChanged, bool TypeChanged) RestoreInto(Entry e)
    {
        bool pixelsChanged = !SameContentAs(e);
        bool typeChanged = e.Type != Type;

        e.Type = Type;
        if (pixelsChanged)
        {
            e.Raw = Raw!;
            e.ContentHash = Hashing.HashContent(e.Raw);
        }
        e.Image = CloneImageMeta(Image);
        if (Frames is not null)
        {
            e.Sheet ??= new SpritesheetMeta();
            e.Sheet.SheetW = SheetW;
            e.Sheet.SheetH = SheetH;
            e.Sheet.LogicalW = SheetLogicalW;
            e.Sheet.LogicalH = SheetLogicalH;
            e.Sheet.Frames.Clear();
            e.Sheet.Frames.AddRange(Frames); // in place: keeps the list the canvas/editor hold
        }
        else
        {
            e.Sheet = null;
        }
        return (pixelsChanged, typeChanged);
    }
}
