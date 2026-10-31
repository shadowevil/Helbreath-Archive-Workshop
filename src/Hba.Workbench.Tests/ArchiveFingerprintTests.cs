using System.Text;
using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// The dirty-state fingerprint: what it covers (paths, types, content hashes, frame tables) and what
// it deliberately leaves out (the pixels themselves, which are covered by the content hash).
public sealed class ArchiveFingerprintTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public ArchiveFingerprintTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static Archive Sample()
    {
        var a = new Archive();
        a.Add(new Entry { Path = "docs/readme.txt", Type = EntryType.Data, Raw = Encoding.UTF8.GetBytes("hello") });
        var sheet = new SpritesheetMeta { SheetW = 8, SheetH = 4, LogicalW = 8, LogicalH = 4 };
        sheet.Frames.Add(new Frame { X = 0, Y = 0, W = 4, H = 4, PivotX = -2, PivotY = -4 });
        sheet.Frames.Add(new Frame { X = 4, Y = 0, W = 4, H = 4, PivotX = -2, PivotY = -4 });
        a.Add(new Entry { Path = "sprites/hero", Type = EntryType.Spritesheet, Sheet = sheet, Raw = new byte[8 * 4 * 4] });
        return a;
    }

    [Fact]
    public void Same_archive_hashes_the_same_twice()
    {
        using var a = Sample();
        byte[] first = ArchiveFingerprint.Compute(a);
        Assert.Equal(first, ArchiveFingerprint.Compute(a));
    }

    [Fact]
    public void Two_archives_with_equal_content_hash_the_same()
    {
        using var a = Sample();
        using var b = Sample();
        Assert.Equal(ArchiveFingerprint.Compute(a), ArchiveFingerprint.Compute(b));
    }

    [Fact]
    public void Pivot_change_changes_the_hash_and_reverting_restores_it()
    {
        using var a = Sample();
        byte[] clean = ArchiveFingerprint.Compute(a);
        var frames = a.Find("sprites/hero")!.Sheet!.Frames;

        var f = frames[1];
        f.PivotX = 3;
        frames[1] = f;
        Assert.NotEqual(clean, ArchiveFingerprint.Compute(a));

        f.PivotX = -2;
        frames[1] = f;
        Assert.Equal(clean, ArchiveFingerprint.Compute(a));
    }

    [Fact]
    public void Path_and_frame_count_changes_change_the_hash()
    {
        using var a = Sample();
        byte[] clean = ArchiveFingerprint.Compute(a);

        var doc = a.Find("docs/readme.txt")!;
        doc.Path = "docs/renamed.txt";
        Assert.NotEqual(clean, ArchiveFingerprint.Compute(a));
        doc.Path = "docs/readme.txt";
        Assert.Equal(clean, ArchiveFingerprint.Compute(a));

        a.Find("sprites/hero")!.Sheet!.Frames.RemoveAt(1);
        Assert.NotEqual(clean, ArchiveFingerprint.Compute(a));
    }

    [Fact]
    public void Pixels_alone_are_not_hashed()
    {
        // Raw is covered through ContentHash (set by Archive.Add and by the editors), not read here:
        // replacing the bytes without touching ContentHash leaves the fingerprint as it was.
        using var a = Sample();
        byte[] clean = ArchiveFingerprint.Compute(a);
        var e = a.Find("sprites/hero")!;
        var pixels = new byte[e.Raw.Length];
        pixels[0] = 0xFF;
        e.Raw = pixels;
        Assert.Equal(clean, ArchiveFingerprint.Compute(a));

        e.ContentHash = Hashing.HashContent(pixels);
        Assert.NotEqual(clean, ArchiveFingerprint.Compute(a));
    }

    [Fact]
    public void Hash_survives_a_save_and_reopen()
    {
        string file = Path.Combine(_root, "fp.hba");
        byte[] before;
        using (var a = Sample())
        {
            before = ArchiveFingerprint.Compute(a);
            a.Save(file);
        }

        using var b = Archive.Open(file);
        Assert.Equal(before, ArchiveFingerprint.Compute(b));
    }
}
