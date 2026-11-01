using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// The dirty rule (WB-0021): content changes and a pending split-policy change are unsaved; the
// Compression level (a global setting) never is.
public sealed class OpenArchiveTests
{
    private static OpenArchive Opened(SplitConfig split)
    {
        var archive = new Archive();
        var owner = new OpenArchive("x.hba", archive, System.Array.Empty<byte>())
        {
            CleanHash = ArchiveFingerprint.Compute(archive),
            Split = split,
            BaselineLevel = 19,
        };
        owner.SavedSplit = owner.Split; // as the open path does
        return owner;
    }

    [Fact]
    public void A_freshly_opened_archive_is_clean()
    {
        var o = Opened(new SplitConfig(true, 99));
        Assert.False(o.LayoutPending);
        Assert.False(o.IsDirtyGiven(ArchiveFingerprint.Compute(o.Archive)));
    }

    [Fact]
    public void A_split_policy_change_is_dirty_and_changing_it_back_is_clean()
    {
        var o = Opened(new SplitConfig(true, 99));
        o.Split = new SplitConfig(true, 50);
        Assert.True(o.IsDirtyGiven(ArchiveFingerprint.Compute(o.Archive)));
        o.Split = new SplitConfig(false, 99);
        Assert.True(o.IsDirtyGiven(ArchiveFingerprint.Compute(o.Archive)));
        o.Split = new SplitConfig(true, 99);
        Assert.False(o.IsDirtyGiven(ArchiveFingerprint.Compute(o.Archive)));
    }

    [Fact]
    public void Changing_the_part_size_with_splitting_off_is_not_pending()
    {
        var o = Opened(new SplitConfig(false, 99));
        o.Split = new SplitConfig(false, 10);
        Assert.False(o.LayoutPending);
        Assert.False(o.IsDirtyGiven(ArchiveFingerprint.Compute(o.Archive)));
    }

    [Theory]
    [InlineData(false, 99, false, 10, true)]  // splitting off: the part size is unused
    [InlineData(true, 99, true, 99, true)]
    [InlineData(true, 99, true, 10, false)]
    [InlineData(true, 99, false, 99, false)]
    public void Split_policies_compare_by_what_a_save_writes(bool e1, int mb1, bool e2, int mb2, bool equal)
    {
        var a = new SplitConfig(e1, mb1);
        var b = new SplitConfig(e2, mb2);
        Assert.Equal(equal, a == b);
        Assert.Equal(equal, a.Equals(b));
        if (equal)
        {
            Assert.Equal(a.GetHashCode(), b.GetHashCode());
        }
    }

    [Fact]
    public void A_successful_save_clears_the_pending_layout()
    {
        var o = Opened(new SplitConfig(false, 99));
        o.Split = new SplitConfig(true, 10);
        o.SavedSplit = o.Split; // what SaveArchiveAsync does on success
        Assert.False(o.IsDirtyGiven(ArchiveFingerprint.Compute(o.Archive)));
    }

    [Fact]
    public void A_content_change_is_dirty_without_a_layout_change()
    {
        var o = Opened(new SplitConfig(false, 99));
        o.Archive.Add(new Entry { Path = "a.txt", Type = EntryType.Data, Raw = new byte[] { 1 } });
        Assert.False(o.LayoutPending);
        Assert.True(o.IsDirtyGiven(ArchiveFingerprint.Compute(o.Archive)));
    }

    [Fact]
    public void A_compression_level_difference_is_not_dirty()
    {
        var o = Opened(new SplitConfig(false, 99));
        o.BaselineLevel = 3; // the setting moved on; the archive is still as stored
        Assert.False(o.IsDirtyGiven(ArchiveFingerprint.Compute(o.Archive)));
    }
}
