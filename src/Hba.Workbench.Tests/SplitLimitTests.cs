using System.Text;
using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// A spanned save with a part size Hba.Core cannot use is refused by the library before anything is
// written (PartSizeTooSmallException, HBA-0062), and the Workbench answers with a message that names
// the part size, the smallest workable one in whole MB, and the fix (WB-0023).
public sealed class SplitLimitTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public SplitLimitTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static Archive Small()
    {
        var a = new Archive();
        a.Add(new Entry { Path = "a.txt", Type = EntryType.Data, Raw = Encoding.UTF8.GetBytes("payload") });
        return a;
    }

    [Fact]
    public void A_part_below_the_minimum_is_refused_before_anything_is_written()
    {
        string file = Path.Combine(_root, "tiny.hba");
        using var a = Small();
        long minimum = a.MinPartSizeBytes();
        var ex = Assert.Throws<PartSizeTooSmallException>(() => a.SaveSplit(file, minimum - 1));
        Assert.Equal(minimum, ex.MinimumBytes);
        Assert.Empty(Directory.GetFiles(_root)); // no .hba, no .tmp, no part
    }

    [Fact]
    public void A_1_MB_part_saves_a_small_archive()
    {
        string file = Path.Combine(_root, "one.hba");
        using var a = Small();
        var written = a.SaveSplit(file, 1L << 20);
        Assert.Contains(written, w => Path.GetFullPath(w) == Path.GetFullPath(file));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1024 * 1024, 1)]
    [InlineData(1024 * 1024 + 1, 2)]
    [InlineData(5 * 1024 * 1024 - 7, 5)]
    public void Minimum_is_rounded_up_to_whole_MB(long bytes, int mb)
    {
        Assert.Equal(mb, SplitLimit.MinimumMB(bytes));
    }

    [Theory]
    [InlineData(true, "its own part size, read from the archive")]
    [InlineData(false, "set in Tools > Archive splitting")]
    public void Message_names_the_part_size_where_it_came_from_the_minimum_and_the_fix(bool fromArchive, string origin)
    {
        string m = SplitLimit.Message("big.hba", 1, fromArchive, 3 * 1024 * 1024 + 5);
        Assert.Contains("big.hba is split into 1 MB parts", m);
        Assert.Contains(origin, m);
        Assert.Contains("the smallest workable part size is 4 MB", m);
        Assert.Contains("Re-split it with a part size of at least 4 MB", m);
        Assert.Contains("Nothing was written", m);
    }
}
