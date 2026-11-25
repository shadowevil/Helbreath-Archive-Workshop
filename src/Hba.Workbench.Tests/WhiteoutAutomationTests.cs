using System.Text;
using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// WB-0063: the automation surface meets whiteout entries (hba-lib spec sect. 5). Window-free parts only:
// the extract_all core and the shared refusal wording. The host tools themselves are driven over MCP.
public sealed class WhiteoutAutomationTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static Archive MakeArchive()
    {
        var a = new Archive();
        a.Add(new Entry { Path = "keep/a.txt", Type = EntryType.Data, Raw = Encoding.UTF8.GetBytes("alpha") });
        a.AddWhiteout("hidden/b.txt");
        a.Add(new Entry { Path = "keep/c.txt", Type = EntryType.Data, Raw = Encoding.UTF8.GetBytes("gamma") });
        return a;
    }

    [Fact]
    public void ExtractorSkipsWhiteoutsAndCountsThem()
    {
        using var a = MakeArchive();
        Assert.Contains(a.Entries(), e => e.Type == EntryType.Whiteout);
        string dest = Path.Combine(_root, "out");
        Directory.CreateDirectory(dest);

        var r = ArchiveExtractor.Run(a.Entries().ToList(), dest, "png", _ => null, (b, w, h, f) => b, 2);

        Assert.Null(r.Error);
        Assert.Equal(2, r.Count);
        Assert.Equal(1, r.SkippedWhiteouts);
        Assert.Equal(2, Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories).Count());
        Assert.False(File.Exists(Path.Combine(dest, "hidden", "b.txt")));
        Assert.False(Directory.Exists(Path.Combine(dest, "hidden")));
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(dest, "keep", "a.txt")));
    }

    [Fact]
    public void ExtractorWithOnlyWhiteoutsWritesNothingAndDoesNotFail()
    {
        using var a = new Archive();
        a.AddWhiteout("x/one");
        a.AddWhiteout("x/two");
        string dest = Path.Combine(_root, "only");
        Directory.CreateDirectory(dest);

        var r = ArchiveExtractor.Run(a.Entries().ToList(), dest, "png", _ => null, (b, w, h, f) => b, 2);

        Assert.Null(r.Error);
        Assert.Equal(0, r.Count);
        Assert.Equal(2, r.SkippedWhiteouts);
        Assert.Empty(Directory.EnumerateFileSystemEntries(dest));
    }

    [Fact]
    public void RawOnAWhiteoutThrowsSoCallersMustGuard()
    {
        using var a = MakeArchive();
        var w = a.Find("hidden/b.txt")!;
        Assert.Throws<InvalidDataException>(() => w.Raw);
        Assert.True(Whiteouts.Is(w));
        Assert.False(Whiteouts.Is(a.Find("keep/a.txt")!));
    }

    [Fact]
    public void RefuseNamesThePathAndTheActionAndIsNullForOtherEntries()
    {
        using var a = MakeArchive();
        string? msg = Whiteouts.Refuse(a.Find("hidden/b.txt")!, "replace");
        Assert.NotNull(msg);
        Assert.Contains("'hidden/b.txt' is a whiteout", msg);
        Assert.EndsWith("has no content to replace", msg);
        Assert.Null(Whiteouts.Refuse(a.Find("keep/a.txt")!, "replace"));
    }
}
