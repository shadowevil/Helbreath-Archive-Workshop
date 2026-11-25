using System.Collections.ObjectModel;
using System.Text;
using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// Whiteout entries (WB-0063): a marker with no content. Reading Entry.Raw on one throws, so the
// fingerprint, the tree and the refusals must work without touching it.
public sealed class WhiteoutTests : IDisposable
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "scratch", Guid.NewGuid().ToString("N"));

    public WhiteoutTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static Entry Text(string path, string body) =>
        new() { Path = path, Type = EntryType.Data, Raw = Encoding.UTF8.GetBytes(body) };

    private static Archive WithWhiteout()
    {
        var a = new Archive();
        a.Add(Text("docs/readme.txt", "hello"));
        a.AddWhiteout("docs/old.txt");
        return a;
    }

    [Fact]
    public void Is_and_Refuse_recognise_a_whiteout_only()
    {
        using var a = WithWhiteout();
        var marker = a.Find("docs/old.txt")!;
        var plain = a.Find("docs/readme.txt")!;

        Assert.True(Whiteouts.Is(marker));
        Assert.False(Whiteouts.Is(plain));
        Assert.Equal("'docs/old.txt' is a whiteout (it hides that path in lower layers) and has no content to replace",
            Whiteouts.Refuse(marker, "replace"));
        Assert.Null(Whiteouts.Refuse(plain, "replace"));
    }

    [Fact]
    public void Fingerprint_does_not_throw_and_sees_a_whiteout_added_and_removed()
    {
        using var a = new Archive();
        a.Add(Text("docs/readme.txt", "hello"));
        byte[] before = ArchiveFingerprint.Compute(a);

        a.AddWhiteout("docs/old.txt");
        byte[] with = ArchiveFingerprint.Compute(a);
        Assert.NotEqual(before, with);

        Assert.True(a.Remove("docs/old.txt"));
        Assert.Equal(before, ArchiveFingerprint.Compute(a));
    }

    [Fact]
    public void Fingerprint_tells_a_whiteout_from_a_data_entry_at_the_same_path()
    {
        using var marker = new Archive();
        marker.AddWhiteout("a.txt");
        using var data = new Archive();
        data.Add(Text("a.txt", ""));
        Assert.NotEqual(ArchiveFingerprint.Compute(marker), ArchiveFingerprint.Compute(data));
    }

    [Fact]
    public void Saved_and_reopened_whiteout_survives_and_fingerprint_matches()
    {
        string file = Path.Combine(_root, "layer.hba");
        byte[] saved;
        using (var a = WithWhiteout())
        {
            a.Save(file);
            saved = ArchiveFingerprint.Compute(a);
        }

        using var b = Archive.Open(file);
        var marker = b.Find("docs/old.txt")!;
        Assert.Equal(EntryType.Whiteout, marker.Type);
        Assert.Equal(0UL, marker.RawSize);
        Assert.Throws<InvalidDataException>(() => marker.Raw);
        Assert.Equal("hello", Encoding.UTF8.GetString(b.Find("docs/readme.txt")!.Raw));
        Assert.Equal(saved, ArchiveFingerprint.Compute(b));
    }

    [Fact]
    public void Tree_lists_a_whiteout_as_a_leaf_node_flagged_as_one()
    {
        using var a = WithWhiteout();
        var owner = new OpenArchive("C:\\x\\layer.hba", a, Array.Empty<byte>());
        owner.Root = new TreeNode { Name = "layer.hba", IsArchiveRoot = true, IsExpanded = true, Owner = owner };
        var level0 = new ObservableCollection<TreeNode>();
        ArchiveTree.BuildInto(level0, owner, new TreeIcons(null, null, null, null));

        var docs = level0.Single(n => n.Name == "docs");
        var marker = docs.Children.Single(n => n.Name == "old.txt");
        Assert.True(marker.IsWhiteout);
        Assert.False(docs.Children.Single(n => n.Name == "readme.txt").IsWhiteout);
        Assert.False(docs.IsWhiteout);
    }

    [Fact]
    public void Rename_of_a_whiteout_moves_the_marker()
    {
        using var a = WithWhiteout();
        Assert.Equal(1, a.Move("docs/old.txt", "docs/gone.txt"));
        Assert.Equal(EntryType.Whiteout, a.Find("docs/gone.txt")!.Type);
        Assert.Null(a.Find("docs/old.txt"));
    }
}
