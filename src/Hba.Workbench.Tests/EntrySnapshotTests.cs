using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// Undo snapshots (WB-0020): metadata only while the payload is not resident, so taking and restoring
// one never reads the file (an entry corrupt on disk cannot throw), and a frame-only restore leaves the
// payload on disk.
public sealed class EntrySnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public EntrySnapshotTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static Entry Sheet(string path) => new()
    {
        Path = path,
        Type = EntryType.Spritesheet,
        Compress = false,
        Raw = Enumerable.Range(0, 2 * 2 * 4).Select(i => (byte)i).ToArray(),
        Sheet = new SpritesheetMeta
        {
            SheetW = 2, SheetH = 2, LogicalW = 2, LogicalH = 2,
            Frames = new List<Frame> { new() { X = 0, Y = 0, W = 2, H = 2, PivotX = -1, PivotY = -1 } },
        },
    };

    // A one-sheet archive on disk; `corrupt` flips a byte of the sheet's stored payload.
    private string Make(string name, bool corrupt)
    {
        string file = Path.Combine(_root, name);
        using (var a = new Archive())
        {
            a.Add(Sheet("s"));
            a.Save(file);
        }
        if (corrupt)
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.ReadWrite);
            fs.Position = Format.HeaderSize + 4;
            int b = fs.ReadByte();
            fs.Position = Format.HeaderSize + 4;
            fs.WriteByte((byte)(b ^ 0xFF));
        }
        return file;
    }

    private static void SetPivot(Entry e, short x)
    {
        var f = e.Sheet!.Frames[0];
        f.PivotX = x;
        e.Sheet.Frames[0] = f;
    }

    [Fact]
    public void Snapshot_and_restore_of_a_corrupt_entry_never_read_its_payload()
    {
        using var a = Archive.Open(Make("corrupt.hba", corrupt: true));
        var e = a.Find("s")!;
        Assert.ThrowsAny<Exception>(() => e.Raw); // really unreadable
        Assert.False(e.IsMaterialized);

        var snap = EntrySnapshot.Take(e);
        Assert.Null(snap.Raw);
        SetPivot(e, -7);

        Assert.True(snap.CanRestoreInto(e));
        var (pixels, type) = snap.RestoreInto(e);
        Assert.False(pixels);
        Assert.False(type);
        Assert.Equal(-1, e.Sheet!.Frames[0].PivotX);
        Assert.False(e.IsMaterialized);
    }

    [Fact]
    public void Metadata_edit_by_path_does_not_load_the_payload()
    {
        using var a = Archive.Open(Make("lazy.hba", corrupt: false));
        var e = a.Find("s")!;
        var snap = EntrySnapshot.Take(e);
        Assert.Null(snap.Raw);
        Assert.False(e.IsMaterialized);
    }

    [Fact]
    public void Frame_only_restore_keeps_the_payload_on_disk()
    {
        using var a = Archive.Open(Make("resident.hba", corrupt: false));
        var e = a.Find("s")!;
        byte[] raw = e.Raw; // on screen: resident, still backed by its blob
        var snap = EntrySnapshot.Take(e);
        Assert.Same(raw, snap.Raw);
        SetPivot(e, -9);

        var (pixels, _) = snap.RestoreInto(e);
        Assert.False(pixels);
        Assert.Equal(-1, e.Sheet!.Frames[0].PivotX);
        // Raw was not re-assigned: the entry still has its blob, so Unload can drop the payload.
        e.Unload();
        Assert.False(e.IsMaterialized);
    }

    [Fact]
    public void A_full_snapshot_restores_replaced_pixels_and_their_hash()
    {
        var e = Sheet("s");
        e.ContentHash = Hashing.HashContent(e.Raw);
        byte[] before = e.Raw;
        var snap = EntrySnapshot.Take(e);
        Assert.Same(before, snap.Raw);

        e.Raw = new byte[16];
        e.ContentHash = Hashing.HashContent(e.Raw);
        e.Sheet!.SheetW = 4;

        Assert.True(snap.CanRestoreInto(e));
        var (pixels, _) = snap.RestoreInto(e);
        Assert.True(pixels);
        Assert.Same(before, e.Raw);
        Assert.Equal(Hashing.HashContent(before), e.ContentHash);
        Assert.Equal(2, e.Sheet.SheetW);
    }

    [Fact]
    public void A_metadata_only_snapshot_cannot_restore_over_a_replaced_payload()
    {
        using var a = Archive.Open(Make("replaced.hba", corrupt: true));
        var e = a.Find("s")!;
        var snap = EntrySnapshot.Take(e);
        Assert.Null(snap.Raw);

        e.Raw = new byte[4 * 4 * 4]; // Replace entry: new pixels, outside the history
        e.ContentHash = Hashing.HashContent(e.Raw);
        e.Sheet!.SheetW = 4;
        e.Sheet.SheetH = 4;

        Assert.False(snap.CanRestoreInto(e));
    }

    [Fact]
    public void Redo_after_a_save_brings_back_the_replaced_pixels()
    {
        string file = Make("redo.hba", corrupt: false);
        using var a = Archive.Open(file);
        var e = a.Find("s")!;
        byte[] r0 = e.Raw; // on screen: resident
        var undoStep = EntrySnapshot.Take(e); // what the pixel edit pushes

        byte[] r1 = Enumerable.Repeat((byte)0xAB, 16).ToArray();
        e.Raw = r1;
        e.ContentHash = Hashing.HashContent(r1);
        a.SaveSplit(file, long.MaxValue); // the save re-points the entry at the new file
        a.UnloadAll();                    // and the app drops what is resident
        Assert.False(e.IsMaterialized);

        // Without reading the payload the redo step would be metadata-only and unusable after undo.
        Assert.Null(EntrySnapshot.Take(e).Raw);

        var redoStep = EntrySnapshot.TakeForStep(e, undoStep); // Undo records the current state first
        Assert.Equal(r1, redoStep.Raw);
        var (pixels, _) = undoStep.RestoreInto(e);
        Assert.True(pixels);
        Assert.Equal(r0, e.Raw);

        Assert.True(redoStep.CanRestoreInto(e));
        redoStep.RestoreInto(e); // Redo
        Assert.Equal(r1, e.Raw);
        Assert.Equal(Hashing.HashContent(r1), e.ContentHash);
    }

    [Fact]
    public void A_step_that_does_not_change_pixels_reads_nothing()
    {
        using var a = Archive.Open(Make("frames.hba", corrupt: true));
        var e = a.Find("s")!;
        var undoStep = EntrySnapshot.Take(e);
        SetPivot(e, -3);
        var redoStep = EntrySnapshot.TakeForStep(e, undoStep); // same content: a frame-only step
        Assert.Null(redoStep.Raw);
        Assert.False(e.IsMaterialized);
    }

    [Fact]
    public void A_given_payload_is_kept_even_when_the_entry_is_not_resident()
    {
        // A pixel edit passes the bytes it read (an arrange dialog's input); an auto-save may have
        // unloaded the entry since, but the step must still be able to restore those pixels.
        using var a = Archive.Open(Make("given.hba", corrupt: false));
        var e = a.Find("s")!;
        byte[] read = e.Raw;
        a.UnloadAll();
        Assert.False(e.IsMaterialized);

        var step = EntrySnapshot.Take(e, read);
        Assert.Same(read, step.Raw);

        e.Raw = new byte[16]; // the arrange result
        e.ContentHash = Hashing.HashContent(e.Raw);
        Assert.True(step.CanRestoreInto(e));
        step.RestoreInto(e);
        Assert.Equal(read, e.Raw);
    }

    [Fact]
    public void Restore_brings_back_the_type_and_image_meta()
    {
        var e = new Entry
        {
            Path = "i", Type = EntryType.Image, Raw = new byte[16],
            Image = new ImageMeta { Width = 2, Height = 2, LogicalW = 2, LogicalH = 2 },
        };
        e.ContentHash = Hashing.HashContent(e.Raw);
        var snap = EntrySnapshot.Take(e);

        // Promote to a sheet (what auto rectangle does), then restore.
        e.Sheet = new SpritesheetMeta { SheetW = 2, SheetH = 2 };
        e.Image = null;
        e.Type = EntryType.Spritesheet;

        var (pixels, type) = snap.RestoreInto(e);
        Assert.False(pixels);
        Assert.True(type);
        Assert.Equal(EntryType.Image, e.Type);
        Assert.Null(e.Sheet);
        Assert.Equal(2, e.Image!.Width);
    }
}
