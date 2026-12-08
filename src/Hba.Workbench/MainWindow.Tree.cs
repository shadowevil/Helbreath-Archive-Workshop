using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Hba.Core;

namespace Hba.Workbench;

public partial class MainWindow
{
    // --- explorer tree ---------------------------------------------------------------

    private void OnTreeTapped(object? sender, TappedEventArgs e)
    {
        Visual? current = e.Source as Visual;
        while (current is not null and not TreeViewItem)
        {
            // Let the chevron toggle itself so the row handler does not double-toggle.
            if (current is Control { Name: "PART_ExpandCollapseChevron" })
            {
                return;
            }
            current = Avalonia.VisualTree.VisualExtensions.GetVisualParent(current);
        }
        if (current is TreeViewItem { DataContext: TreeNode { IsFolder: true } } item)
        {
            item.IsExpanded = !item.IsExpanded;
        }
    }

    // --- frame drag-drop (reorder within one sheet) ----------------------------------

    private void OnTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Remember a frame node under a left press as a potential drag source.
        _dragFrameNode = e.GetCurrentPoint(Explorer).Properties.IsLeftButtonPressed
            && FindTreeViewItem(e.Source as Visual)?.DataContext is TreeNode { IsFrame: true } node
            ? node : null;
        if (_dragFrameNode is not null)
        {
            _dragStart = e.GetPosition(Explorer);
        }
    }

    private async void OnTreePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragFrameNode is not { } src || !e.GetCurrentPoint(Explorer).Properties.IsLeftButtonPressed)
        {
            return;
        }
        var pos = e.GetPosition(Explorer);
        if (Math.Abs(pos.X - _dragStart.X) < 4 && Math.Abs(pos.Y - _dragStart.Y) < 4)
        {
            return; // below the drag threshold - let it stay a click
        }
        _dragFrameNode = null; // begin the drag exactly once
        var data = new DataObject();
        data.Set("hba-frame", src);
        await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
        ClearDropIndicator(); // the drag ended (dropped or cancelled) - remove any lingering line
    }

    private void OnTreeDragOver(object? sender, DragEventArgs e)
    {
        if (DropTargetFrame(e) is { } d && FindTreeViewItem(e.Source as Visual) is { } item)
        {
            // Pointer in the bottom half of the row -> insert below the target, else above. Only
            // move the line when the target/side actually changes, so hovering does not flicker.
            bool below = e.GetPosition(item).Y > item.Bounds.Height / 2;
            if (!ReferenceEquals(_dropIndicatorNode, d.Target) || d.Target.DropBelow != below)
            {
                ClearDropIndicator();
                d.Target.DropAbove = !below;
                d.Target.DropBelow = below;
                _dropIndicatorNode = d.Target;
            }
            e.DragEffects = DragDropEffects.Move;
        }
        else
        {
            ClearDropIndicator();
            e.DragEffects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnTreeDrop(object? sender, DragEventArgs e)
    {
        if (DropTargetFrame(e) is { } d && FindTreeViewItem(e.Source as Visual) is { } item &&
            d.Src.Owner is { } owner && d.Src.Entry is { } entry)
        {
            int from = d.Src.FrameIndex, t = d.Target.FrameIndex;
            bool below = e.GetPosition(item).Y > item.Bounds.Height / 2;
            int gap = below ? t + 1 : t;            // insertion gap in the original list
            int to = from < gap ? gap - 1 : gap;    // adjust for removing the dragged frame first
            MoveFrame(entry, owner, from, to);
        }
        ClearDropIndicator();
        e.Handled = true;
    }

    private void ClearDropIndicator()
    {
        if (_dropIndicatorNode is { } n)
        {
            n.DropAbove = false;
            n.DropBelow = false;
            _dropIndicatorNode = null;
        }
    }

    // The (source, target) frames of a drag, but only when both are frames of the SAME sheet - you
    // can only reorder within one image asset, never drag a frame across assets.
    private (TreeNode Src, TreeNode Target)? DropTargetFrame(DragEventArgs e)
    {
        if (e.Data.Get("hba-frame") is TreeNode { IsFrame: true } src &&
            FindTreeViewItem(e.Source as Visual)?.DataContext is TreeNode { IsFrame: true } target &&
            ReferenceEquals(src.Entry, target.Entry) && !ReferenceEquals(src, target))
        {
            return (src, target);
        }
        return null;
    }

    // --- tree icons and build (ArchiveTree) ------------------------------------------

    private static Bitmap LoadAsset(string file) =>
        new(AssetLoader.Open(new System.Uri($"avares://helbreath_archive_workbench/Assets/{file}")));

    // The tree itself is built by ArchiveTree; these keep the window's call sites as they were.
    private Bitmap IconFor(Entry entry) => ArchiveTree.IconFor(entry, _treeIcons)!;

    private static bool IsFontPath(string path) => ArchiveTree.IsFontPath(path);

    private void BuildInto(ObservableCollection<TreeNode> level0, OpenArchive owner) =>
        ArchiveTree.BuildInto(level0, owner, _treeIcons);

    private void RefreshRoot(OpenArchive owner) => ArchiveTree.Rebuild(owner, _treeIcons);

    // --- reveal an entry by path -----------------------------------------------------

    // Selects an entry's node in the explorer, expanding its folders so it is on screen - a tree
    // click by path. Returns (ok, message).
    private (bool Ok, string Msg) RevealEntry(OpenArchive owner, string path)
    {
        if (!_open.Contains(owner))
        {
            return (false, $"{owner.BaseName} is no longer open.");
        }
        var chain = new List<TreeNode>();
        if (!FindNodeChain(owner.Root, path, chain))
        {
            return (false, $"{path} is no longer in {owner.BaseName}.");
        }
        owner.Root.IsExpanded = true;
        for (int i = 0; i < chain.Count - 1; i++)
        {
            chain[i].IsExpanded = true;
        }
        Explorer.SelectedItem = chain[^1]; // drives OnEntrySelected -> ShowEntry, like a click
        return (true, $"Selected {path}.");
    }

    // Depth-first search for the leaf node of the entry at `path`; fills `chain` with the nodes
    // from the first level under `node` down to that leaf.
    private static bool FindNodeChain(TreeNode node, string path, List<TreeNode> chain)
    {
        foreach (var child in node.Children)
        {
            chain.Add(child);
            if (child.Entry is not null && !child.IsFrame && child.Entry.Path == path)
            {
                return true;
            }
            // Only folders on the way to `path` can hold it; a sheet's frame children never do.
            if (child.Entry is null && !child.IsManifest && path.StartsWith(child.FullPath + "/", System.StringComparison.Ordinal)
                && FindNodeChain(child, path, chain))
            {
                return true;
            }
            chain.RemoveAt(chain.Count - 1);
        }
        return false;
    }

    // --- Context menu ----------------------------------------------------------------

    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var item = FindTreeViewItem(e.Source as Visual);
        if (item?.DataContext is not TreeNode node)
        {
            return;
        }
        if (node.IsManifest)
        {
            return; // the synthesized manifest listing is read-only
        }
        // A sprite frame node gets its own per-frame menu (center pivot / delete that frame).
        if (node.IsFrame)
        {
            if (node.Entry is { } fe && node.Owner is { } fo)
            {
                item.IsSelected = true;
                var fmenu = new ContextMenu();
                AddSingleFrameItems(fmenu.Items, fe, fo, node.FrameIndex);
                fmenu.Open(item);
                e.Handled = true;
            }
            return;
        }
        item.IsSelected = true;
        BuildContextMenu(node).Open(item);
        e.Handled = true;
    }

    private static TreeViewItem? FindTreeViewItem(Visual? visual)
    {
        while (visual is not null and not TreeViewItem)
        {
            visual = Avalonia.VisualTree.VisualExtensions.GetVisualParent(visual);
        }
        return visual as TreeViewItem;
    }

    private static MenuItem Mi(string header, System.Action action)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += (_, _) => action();
        return mi;
    }

    private static MenuItem MiDanger(string header, System.Action action)
    {
        var mi = Mi(header, action);
        mi.Classes.Add("danger");
        return mi;
    }

    private ContextMenu BuildContextMenu(TreeNode node)
    {
        var menu = new ContextMenu();
        if (node.Entry is { } entry)
        {
            if (!Whiteouts.Is(entry)) // a whiteout has no content to copy, replace or extract
            {
                if (CanCopyEntry(entry))
                {
                    menu.Items.Add(Mi("Copy", () => CopyEntry(entry)));
                }
                menu.Items.Add(Mi("Replace...", () => ReplaceEntry(node)));
                if (entry.Type is EntryType.Image or EntryType.Spritesheet)
                {
                    menu.Items.Add(Mi("Replace with frame data...", () => ReplaceEntryWithFrames(node)));
                }
                menu.Items.Add(Mi("Extract...", () => ExtractEntry(node)));
            }
            menu.Items.Add(Mi("Rename...", () => RenameNode(node)));

            // Image tools: auto-detect frame rectangles from the pixels, and batch pivot edits
            // over a sheet's frames. Only shown when the entry actually carries viewable pixels.
            bool hasPixels = entry.Type is EntryType.Image or EntryType.Spritesheet
                             && IsExtractableImage(entry, out _, out _);
            bool hasFrames = entry is { Type: EntryType.Spritesheet, Sheet.Frames.Count: > 0 };
            if (hasPixels || hasFrames)
            {
                menu.Items.Add(new Separator());
                if (hasPixels)
                {
                    menu.Items.Add(Mi("Auto rectangle", () => AutoRectangle(node)));
                    if (!hasFrames)
                    {
                        // No frames yet -> still offer import; it creates them (promoting a plain image).
                        menu.Items.Add(Mi("Import frame data (JSON)...", () => ImportFramesJson(node)));
                    }
                }
                if (hasFrames)
                {
                    var allFrames = new MenuItem { Header = "All frames" };
                    allFrames.Items.Add(Mi("Center pivot", () => CenterAllPivots(node)));
                    allFrames.Items.Add(Mi("Arrange / compact...", () => ArrangeFrames(node)));
                    allFrames.Items.Add(new Separator());
                    allFrames.Items.Add(Mi("Copy frame data", () => CopyFramesJson(entry)));
                    allFrames.Items.Add(Mi("Export frame data (JSON)...", () => ExportFramesJson(node)));
                    allFrames.Items.Add(Mi("Import frame data (JSON)...", () => ImportFramesJson(node)));
                    allFrames.Items.Add(new Separator());
                    allFrames.Items.Add(MiDanger("Delete all frames", () => DeleteAllFramesNode(node)));
                    menu.Items.Add(allFrames);
                }
            }

            menu.Items.Add(new Separator());
            menu.Items.Add(MiDanger("Delete", () => DeleteNode(node)));
        }
        else if (node.IsArchiveRoot)
        {
            menu.Items.Add(Mi("Save", () => { if (node.Owner is not null) SaveOwner(node.Owner); }));
            menu.Items.Add(Mi("Recompress archive", () => RecompressOwner(node.Owner)));
            menu.Items.Add(new Separator());
            menu.Items.Add(Mi("Add File...", () => AddFile(node)));
            menu.Items.Add(Mi("Add File with frame data...", () => AddFileWithFrames(node)));
            menu.Items.Add(Mi("New Folder...", () => NewFolder(node)));
            menu.Items.Add(Mi("Extract All...", () => ExtractFolder(node)));
            menu.Items.Add(Mi("Reveal in Explorer", () => Reveal(node)));
            menu.Items.Add(new Separator());
            menu.Items.Add(Mi("Close", () => CloseArchive(node)));
        }
        else
        {
            menu.Items.Add(Mi("Add File...", () => AddFile(node)));
            menu.Items.Add(Mi("Add File with frame data...", () => AddFileWithFrames(node)));
            menu.Items.Add(Mi("New Folder...", () => NewFolder(node)));
            menu.Items.Add(Mi("Extract Folder...", () => ExtractFolder(node)));
            menu.Items.Add(Mi("Rename...", () => RenameNode(node)));
            menu.Items.Add(new Separator());
            menu.Items.Add(MiDanger("Delete", () => DeleteNode(node)));
        }
        return menu;
    }

    private void Reveal(TreeNode node)
    {
        if (node.Owner is null)
        {
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{node.Owner.Path}\"",
                UseShellExecute = true,
            });
        }
        catch
        {
            // ignore shell failures
        }
    }
}
