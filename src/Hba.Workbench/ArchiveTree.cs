using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Media.Imaging;
using Hba.Core;

namespace Hba.Workbench;

// The explorer's per-type row icons. Null icons are allowed (the tree still builds; tests use them).
internal sealed record TreeIcons(Bitmap? Json, Bitmap? Image, Bitmap? Sound, Bitmap? Font);

// Builds an archive's explorer tree from its entry list: a synthesized manifest node first, then
// virtual folders from the '/'-split entry paths, then the entry leaves; a spritesheet's per-frame
// nodes are built lazily on first expand. Touches no window state. Called on the UI thread, since the
// nodes it builds are bound to the explorer.
internal static class ArchiveTree
{
    public static bool IsFontPath(string path) =>
        path.EndsWith(".ttf", System.StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".otf", System.StringComparison.OrdinalIgnoreCase);

    public static Bitmap? IconFor(Entry entry, TreeIcons icons)
    {
        if (entry.Type == EntryType.Data && IsFontPath(entry.Path))
        {
            return icons.Font;
        }
        return entry.Type switch
        {
            EntryType.Image or EntryType.Spritesheet => icons.Image,
            EntryType.Audio => icons.Sound,
            _ => icons.Json,
        };
    }

    public static void BuildInto(ObservableCollection<TreeNode> level0, OpenArchive owner, TreeIcons icons)
    {
        // Synthesized manifest listing as the first node (the "physical tree").
        level0.Add(new TreeNode { Name = "manifest", FullPath = "", Owner = owner, IsManifest = true, Icon = icons.Json });

        // Folders by full path: one lookup per path segment instead of a scan of the level's nodes,
        // which grew with the number of siblings (WB-0048).
        var folders = new Dictionary<string, TreeNode>(System.StringComparer.Ordinal);
        foreach (var entry in owner.Archive.Entries())
        {
            var parts = entry.Path.Split('/');
            var level = level0;
            var cur = "";
            for (int i = 0; i < parts.Length; i++)
            {
                cur = cur.Length == 0 ? parts[i] : cur + "/" + parts[i];
                bool leaf = i == parts.Length - 1;
                if (leaf)
                {
                    var leafNode = new TreeNode { Name = parts[i], FullPath = cur, Entry = entry, Icon = IconFor(entry, icons), Owner = owner };
                    if (entry.Type == EntryType.Spritesheet && entry.Sheet is { Frames.Count: > 0 })
                    {
                        AttachLazyFrames(leafNode, entry, owner, icons.Image);
                    }
                    level.Add(leafNode);
                }
                else
                {
                    if (!folders.TryGetValue(cur, out var folder))
                    {
                        folder = new TreeNode { Name = parts[i], FullPath = cur, Owner = owner };
                        folders.Add(cur, folder);
                        level.Add(folder);
                    }
                    level = folder.Children;
                }
            }
        }
    }

    // Rebuilds an open archive's tree under its root after a structural edit, preserving which
    // folders were expanded (by path) so the edit doesn't collapse the whole tree.
    public static void Rebuild(OpenArchive owner, TreeIcons icons)
    {
        var expanded = new HashSet<string>();
        CollectExpanded(owner.Root, expanded);
        bool rootExpanded = owner.Root.IsExpanded;

        owner.Root.Children.Clear();
        BuildInto(owner.Root.Children, owner, icons);

        owner.Root.IsExpanded = rootExpanded;
        RestoreExpanded(owner.Root, expanded);
    }

    // Adds a placeholder child so a spritesheet node shows a chevron; the real per-frame
    // nodes are built the first time it is expanded (keeps huge archives fast to load).
    private static void AttachLazyFrames(TreeNode sheetNode, Entry entry, OpenArchive owner, Bitmap? frameIcon)
    {
        sheetNode.Children.Add(new TreeNode { Name = "", Owner = owner });
        sheetNode.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(TreeNode.IsExpanded) || !sheetNode.IsExpanded)
            {
                return;
            }
            if (sheetNode.Children.Count == 1 && sheetNode.Children[0].Name.Length == 0)
            {
                sheetNode.Children.Clear();
                var frames = entry.Sheet!.Frames;
                for (int fi = 0; fi < frames.Count; fi++)
                {
                    sheetNode.Children.Add(new TreeNode
                    {
                        Name = $"frame {fi:D2}",
                        FullPath = $"{sheetNode.FullPath}#{fi}",
                        Entry = entry,
                        Owner = owner,
                        FrameIndex = fi,
                        Icon = frameIcon,
                    });
                }
            }
        };
    }

    private static void CollectExpanded(TreeNode node, HashSet<string> set)
    {
        foreach (var c in node.Children)
        {
            if (c.IsExpanded && c.FullPath.Length > 0)
            {
                set.Add(c.FullPath);
            }
            CollectExpanded(c, set);
        }
    }

    private static void RestoreExpanded(TreeNode node, HashSet<string> set)
    {
        foreach (var c in node.Children)
        {
            if (c.FullPath.Length > 0 && set.Contains(c.FullPath))
            {
                c.IsExpanded = true;
            }
            RestoreExpanded(c, set);
        }
    }
}
