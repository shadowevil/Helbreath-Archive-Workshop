using System.Collections.ObjectModel;
using System.Text;
using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// The explorer tree built from an archive's entry list. Icons are null here (a Bitmap needs the
// Avalonia platform); which icon a type gets is a lookup, the tree's shape is what is tested.
public sealed class ArchiveTreeTests
{
    private static readonly TreeIcons NoIcons = new(null, null, null, null);

    private static Entry Data(string path) =>
        new() { Path = path, Type = EntryType.Data, Raw = Encoding.UTF8.GetBytes(path) };

    private static Entry Sheet(string path, int frames)
    {
        var meta = new SpritesheetMeta { SheetW = 4, SheetH = 4, LogicalW = 4, LogicalH = 4 };
        for (int i = 0; i < frames; i++)
        {
            meta.Frames.Add(new Frame { W = 1, H = 1 });
        }
        return new Entry { Path = path, Type = EntryType.Spritesheet, Sheet = meta, Raw = new byte[64] };
    }

    // An in-memory archive wrapped as an open workspace archive with an empty root node.
    private static OpenArchive Owner(params Entry[] entries)
    {
        var a = new Archive();
        foreach (var e in entries)
        {
            a.Add(e);
        }
        var owner = new OpenArchive("C:\\x\\test.hba", a, Array.Empty<byte>());
        owner.Root = new TreeNode { Name = "test.hba", IsArchiveRoot = true, IsExpanded = true, Owner = owner };
        return owner;
    }

    private static ObservableCollection<TreeNode> Build(OpenArchive owner)
    {
        var level0 = new ObservableCollection<TreeNode>();
        ArchiveTree.BuildInto(level0, owner, NoIcons);
        return level0;
    }

    [Fact]
    public void Manifest_is_the_first_node()
    {
        var level0 = Build(Owner(Data("a.txt")));
        Assert.True(level0[0].IsManifest);
        Assert.Equal("manifest", level0[0].Name);
        Assert.Equal("", level0[0].FullPath);
        Assert.Equal("a.txt", level0[1].Name);
    }

    [Fact]
    public void Sibling_paths_share_their_folders()
    {
        var level0 = Build(Owner(Data("a/b/c.txt"), Data("a/b/d.txt"), Data("a/e.txt")));
        var a = Assert.Single(level0, n => n.Name == "a");
        Assert.True(a.IsFolder);
        Assert.Equal("a", a.FullPath);
        var b = Assert.Single(a.Children, n => n.Name == "b");
        Assert.Equal("a/b", b.FullPath);
        Assert.Equal(new[] { "c.txt", "d.txt" }, b.Children.Select(n => n.Name));
        Assert.Equal(new[] { "a/b/c.txt", "a/b/d.txt" }, b.Children.Select(n => n.FullPath));
        Assert.All(b.Children, n => Assert.NotNull(n.Entry));
    }

    [Fact]
    public void Leaves_follow_the_sorted_entry_order_not_insertion_order()
    {
        var level0 = Build(Owner(Data("z.txt"), Data("B.txt"), Data("a.txt")));
        // Entries() sorts ordinally: upper case before lower case.
        Assert.Equal(new[] { "manifest", "B.txt", "a.txt", "z.txt" }, level0.Select(n => n.Name));
    }

    [Fact]
    public void Every_node_carries_its_owner()
    {
        var owner = Owner(Data("a/b.txt"), Sheet("s/hero", 2));
        var level0 = Build(owner);
        void Check(TreeNode n)
        {
            Assert.Same(owner, n.Owner);
            foreach (var c in n.Children)
            {
                Check(c);
            }
        }
        foreach (var n in level0)
        {
            Check(n);
        }
    }

    [Fact]
    public void Sheet_frames_are_built_on_first_expand()
    {
        var level0 = Build(Owner(Sheet("s/hero", 3)));
        var sheet = level0.Single(n => n.Name == "s").Children.Single();
        var placeholder = Assert.Single(sheet.Children);
        Assert.Equal("", placeholder.Name);

        sheet.IsExpanded = true;
        Assert.Equal(new[] { "frame 00", "frame 01", "frame 02" }, sheet.Children.Select(n => n.Name));
        Assert.Equal(new[] { "s/hero#0", "s/hero#1", "s/hero#2" }, sheet.Children.Select(n => n.FullPath));
        Assert.Equal(new[] { 0, 1, 2 }, sheet.Children.Select(n => n.FrameIndex));
        Assert.All(sheet.Children, n => Assert.Same(sheet.Entry, n.Entry));

        sheet.IsExpanded = false;
        sheet.IsExpanded = true; // built once: a second expand does not duplicate
        Assert.Equal(3, sheet.Children.Count);
    }

    [Fact]
    public void Sheet_without_frames_has_no_children()
    {
        var level0 = Build(Owner(Sheet("hero", 0)));
        Assert.Empty(level0.Single(n => n.Name == "hero").Children);
    }

    [Fact]
    public void Rebuild_keeps_expanded_folders_and_picks_up_new_entries()
    {
        var owner = Owner(Data("a/b/c.txt"), Data("x/y.txt"), Sheet("s/hero", 2));
        ArchiveTree.BuildInto(owner.Root.Children, owner, NoIcons);
        var a = owner.Root.Children.Single(n => n.Name == "a");
        a.IsExpanded = true;
        a.Children.Single(n => n.Name == "b").IsExpanded = true;
        var s = owner.Root.Children.Single(n => n.Name == "s");
        s.IsExpanded = true;
        s.Children.Single().IsExpanded = true; // the sheet itself

        owner.Archive.Add(Data("a/b/new.txt"));
        ArchiveTree.Rebuild(owner, NoIcons);

        Assert.True(owner.Root.IsExpanded);
        var a2 = owner.Root.Children.Single(n => n.Name == "a");
        Assert.NotSame(a, a2); // rebuilt, not reused
        Assert.True(a2.IsExpanded);
        var b2 = a2.Children.Single(n => n.Name == "b");
        Assert.True(b2.IsExpanded);
        Assert.Equal(new[] { "c.txt", "new.txt" }, b2.Children.Select(n => n.Name));
        Assert.False(owner.Root.Children.Single(n => n.Name == "x").IsExpanded);
        // An expanded sheet comes back expanded, with its frames built.
        var sheet2 = owner.Root.Children.Single(n => n.Name == "s").Children.Single();
        Assert.True(sheet2.IsExpanded);
        Assert.Equal(new[] { "frame 00", "frame 01" }, sheet2.Children.Select(n => n.Name));
    }

    [Fact]
    public void Rebuild_keeps_a_collapsed_root_collapsed()
    {
        var owner = Owner(Data("a.txt"));
        ArchiveTree.BuildInto(owner.Root.Children, owner, NoIcons);
        owner.Root.IsExpanded = false;
        ArchiveTree.Rebuild(owner, NoIcons);
        Assert.False(owner.Root.IsExpanded);
        Assert.Equal(new[] { "manifest", "a.txt" }, owner.Root.Children.Select(n => n.Name));
    }

    [Theory]
    [InlineData("fonts/main.ttf", true)]
    [InlineData("fonts/MAIN.OTF", true)]
    [InlineData("fonts/main.ttf.bak", false)]
    [InlineData("readme.txt", false)]
    public void Font_paths_are_told_by_extension(string path, bool expected)
    {
        Assert.Equal(expected, ArchiveTree.IsFontPath(path));
    }
}
