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
    // --- CRUD handlers ---------------------------------------------------------------

    // An image / spritesheet entry whose decoded payload is exactly w*h*4 RGBA bytes can be
    // re-encoded to a real image file on extract; anything else is written as raw bytes.
    private static bool IsExtractableImage(Entry entry, out int width, out int height)
    {
        width = entry.Type == EntryType.Spritesheet ? entry.Sheet?.SheetW ?? 0
              : entry.Type == EntryType.Image ? entry.Image?.Width ?? 0 : 0;
        height = entry.Type == EntryType.Spritesheet ? entry.Sheet?.SheetH ?? 0
               : entry.Type == EntryType.Image ? entry.Image?.Height ?? 0 : 0;
        return width > 0 && height > 0 && (long)entry.RawSize == (long)width * height * 4;
    }

    // The refusal for an edit, close or reload of an archive that automation's extract_all is reading
    // (OpenArchive.Extracting), also left in the status bar; null when it may go ahead. Checked by
    // every UI edit path right before it mutates (after any dialog), and by the shared cores.
    private string? ExtractBusy(OpenArchive? owner)
    {
        if (owner is not { Extracting: true })
        {
            return null;
        }
        string message = $"{owner.BaseName} is being extracted; retry when it finishes.";
        StatusText.Text = message;
        return message;
    }

    // Reads an entry's payload for an edit that needs its pixels. An entry that cannot be read (corrupt
    // on disk, or its archive closed) gives false and a message for the status bar / tool reply, never
    // an exception out of a menu handler (WB-0020).
    private static bool TryReadPayload(Entry entry, out byte[] raw, out string error)
    {
        try
        {
            raw = entry.Raw;
            error = "";
            return true;
        }
        catch (System.Exception ex)
        {
            raw = System.Array.Empty<byte>();
            error = $"{entry.Path} could not be read: {ex.Message}";
            return false;
        }
    }

    private async void ExtractEntry(TreeNode node)
    {
        if (node.Entry is not { } entry)
        {
            return;
        }
        if (Whiteouts.Refuse(entry, "extract") is { } whiteout)
        {
            StatusText.Text = whiteout;
            return;
        }

        if (IsExtractableImage(entry, out int w, out int h))
        {
            // Offer the transparency-preserving formats; the picked extension decides encoding.
            string baseName = node.Name;
            int dot = baseName.LastIndexOf('.');
            if (dot > 0) baseName = baseName[..dot];
            var choices = new System.Collections.Generic.List<FilePickerFileType>
            {
                new("PNG image") { Patterns = new[] { "*.png" } },
                new("WebP image") { Patterns = new[] { "*.webp" } },
            };
            string preferred = BitmapUtil.NormalizeImageFormat(_settings.ExtractImageFormat);
            if (preferred == "webp") { (choices[0], choices[1]) = (choices[1], choices[0]); }

            var imgFile = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Extract image",
                SuggestedFileName = $"{baseName}.{preferred}",
                FileTypeChoices = choices,
                DefaultExtension = preferred,
            });
            if (imgFile is null)
            {
                return;
            }
            string fmt = imgFile.Path.LocalPath.EndsWith(".webp", System.StringComparison.OrdinalIgnoreCase) ? "webp" : "png";
            bool imgSidecar = await AskFramesSidecar(entry);
            try
            {
                byte[] encoded = BitmapUtil.EncodeRgba(entry.Raw, w, h, fmt);
                await System.IO.File.WriteAllBytesAsync(imgFile.Path.LocalPath, encoded);
                StatusText.Text = $"Extracted {entry.Path} as {fmt.ToUpperInvariant()}"
                    + SidecarNote(imgSidecar, entry, imgFile.Path.LocalPath);
            }
            catch (System.Exception ex)
            {
                StatusText.Text = $"Extract failed: {ex.Message}";
            }
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Extract entry",
            SuggestedFileName = node.Name,
        });
        if (file is null)
        {
            return;
        }
        // Raw bytes, not an image: no frame-data prompt (as extract_entry and Extract All).
        try
        {
            await System.IO.File.WriteAllBytesAsync(file.Path.LocalPath, entry.Raw);
            StatusText.Text = $"Extracted {entry.Path}";
        }
        catch (System.Exception ex)
        {
            // A corrupt entry, an archive closed while the picker was up, or an unwritable target.
            StatusText.Text = $"Extract failed: {ex.Message}";
        }
    }

    // Asks whether a single extract of a framed image also writes its frame data; false (without
    // asking) for an entry with no frames. Only the image branch asks.
    private async System.Threading.Tasks.Task<bool> AskFramesSidecar(Entry entry) =>
        entry.Sheet is { Frames.Count: > 0 } sheet
        && await ConfirmDialog.YesNo(this, "Export frame data",
            $"\"{entry.Path}\" has {sheet.Frames.Count} frame{(sheet.Frames.Count == 1 ? "" : "s")}. Also export frame data?\n\n"
            + "It is written beside the file as <name>.frames.json.");

    // Writes the sidecar after a successful single extract (when asked for) and returns the status
    // suffix that reports it.
    private string SidecarNote(bool wanted, Entry entry, string destFile)
    {
        if (!wanted)
        {
            return "";
        }
        var (ok, msg) = WriteFramesSidecar(entry, destFile);
        return ok ? $" + frame data ({System.IO.Path.GetFileName(FramesSidecarPath(destFile))})" : $"; {msg}";
    }

    private async void ExtractFolder(TreeNode node)
    {
        if (node.Owner is not { } owner)
        {
            return;
        }
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Extract to folder",
            AllowMultiple = false,
        });
        if (folders.Count == 0)
        {
            return;
        }
        string outRoot = folders[0].Path.LocalPath;
        string prefix = node.IsArchiveRoot ? "" : node.FullPath + "/";
        string imgFmt = BitmapUtil.NormalizeImageFormat(_settings.ExtractImageFormat);
        // One question for the whole run, and only when the scope holds a framed image (the entries
        // that get a sidecar below: same prefix and whiteout filter as the loop).
        int framed = owner.Archive.Entries().Count(e =>
            (prefix.Length == 0 || e.Path.StartsWith(prefix)) && !Whiteouts.Is(e)
            && e.Sheet is { Frames.Count: > 0 } && IsExtractableImage(e, out _, out _));
        bool sidecars = framed > 0 && await ConfirmDialog.YesNo(this, "Export frame data",
            $"{framed} image{(framed == 1 ? "" : "s")} in this {(node.IsArchiveRoot ? "archive" : "folder")} "
            + $"{(framed == 1 ? "has" : "have")} frames. Also export frame data?\n\n"
            + "Each is written beside its image as <name>.frames.json.");
        // Where an entry's file goes: images get a real extension so the extracted tree is directly viewable.
        string DestFor(Entry e)
        {
            string rel = prefix.Length > 0 ? e.Path.Substring(prefix.Length) : e.Path;
            if (IsExtractableImage(e, out _, out _))
            {
                rel = rel + "." + imgFmt;
            }
            return System.IO.Path.GetFullPath(System.IO.Path.Combine(outRoot, rel.Replace('/', System.IO.Path.DirectorySeparatorChar)));
        }
        // Every file the run writes for an entry: a sidecar landing on one of them (an entry really named
        // "hero.frames.json" beside the image "hero") is skipped, whichever would be written first.
        var entryOutputs = sidecars
            ? new HashSet<string>(owner.Archive.Entries()
                .Where(e => (prefix.Length == 0 || e.Path.StartsWith(prefix)) && !Whiteouts.Is(e))
                .Select(DestFor), System.StringComparer.OrdinalIgnoreCase)
            : null;
        int count = 0;
        int images = 0;
        int whiteouts = 0;
        int sidecarCount = 0;
        int sidecarFailed = 0;
        int sidecarCollisions = 0;
        try
        {
            foreach (var e in owner.Archive.Entries())
            {
                if (prefix.Length > 0 && !e.Path.StartsWith(prefix))
                {
                    continue;
                }
                if (Whiteouts.Is(e))
                {
                    whiteouts++; // a marker with no content: no file is written for it
                    continue;
                }
                if (!_open.Contains(owner))
                {
                    // Closed (or replaced by a reload) during an await below: its files are
                    // released, so the remaining payloads can no longer be read.
                    StatusText.Text = $"Extract stopped after {count} entries: {owner.BaseName} was closed.";
                    return;
                }
                byte[] bytes;
                bool image = IsExtractableImage(e, out int w, out int h);
                if (image)
                {
                    bytes = BitmapUtil.EncodeRgba(e.Raw, w, h, imgFmt);
                    images++;
                }
                else
                {
                    bytes = e.Raw;
                }

                string dest = DestFor(e);
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
                await System.IO.File.WriteAllBytesAsync(dest, bytes);
                if (sidecars && image && e.Sheet is { Frames.Count: > 0 })
                {
                    if (entryOutputs!.Contains(System.IO.Path.GetFullPath(FramesSidecarPath(dest))))
                    {
                        sidecarCollisions++;
                    }
                    else if (WriteFramesSidecar(e, dest).Ok) { sidecarCount++; }
                    else { sidecarFailed++; }
                }
                e.Unload(); // keep folder extraction of a huge archive from resident-decoding everything
                count++;
            }
        }
        catch (System.Exception ex)
        {
            // A corrupt entry (its payload is hash-checked as it is read) or an unwritable target.
            StatusText.Text = $"Extract failed after {count} entries: {ex.Message}";
            return;
        }
        StatusText.Text = $"Extracted {count} entries ({images} images as {imgFmt.ToUpperInvariant()}) to {outRoot}"
            + (sidecars ? $"; {sidecarCount} frame-data file{(sidecarCount == 1 ? "" : "s")}" : "")
            + (sidecarFailed == 0 ? "" : $" ({sidecarFailed} could not be written)")
            + (sidecarCollisions == 0 ? "" : $"; skipped {sidecarCollisions} sidecar{(sidecarCollisions == 1 ? "" : "s")} that would overwrite an extracted file")
            + (whiteouts == 0 ? "" : $"; skipped {whiteouts} whiteout{(whiteouts == 1 ? "" : "s")}");
    }

    private async void RenameNode(TreeNode node)
    {
        if (node.Owner is not { } owner)
        {
            return;
        }
        string old = node.FullPath;
        int slash = old.LastIndexOf('/');
        string parent = slash >= 0 ? old.Substring(0, slash) : "";
        string current = slash >= 0 ? old.Substring(slash + 1) : old;
        string? name = await InputDialog.Show(this, "Rename", "New name:", current);
        if (name is null || name == current)
        {
            return; // cancelled, or unchanged
        }
        string newPath = parent.Length == 0 ? name : parent + "/" + name;
        // The same rules as rename_entry (WB-0053): refused, not normalised.
        if ((EntryPathRules.CheckNewName(name, "New name") ?? EntryPathRules.CheckNewName(newPath, "New path")) is { } bad)
        {
            StatusText.Text = $"Rename refused: {bad}";
            return;
        }
        if (ExtractBusy(owner) is not null)
        {
            return;
        }
        try
        {
            owner.Archive.Move(old, newPath);
        }
        catch (System.ArgumentException ex)
        {
            // Hba.Core's strict entry-path rules (spec sect. 6); Move checks every target before it renames any.
            StatusText.Text = $"Rename refused: {ex.Message}";
            return;
        }
        catch (System.Exception ex)
        {
            StatusText.Text = $"Rename failed: {ex.Message}";
            return;
        }
        AfterStructuralEdit(owner);
    }

    private async void DeleteNode(TreeNode node)
    {
        if (node.Owner is not { } owner)
        {
            return;
        }
        string what = node.Entry is not null
            ? $"\"{node.FullPath}\""
            : $"folder \"{node.FullPath}\" and everything under it";
        if (!await ConfirmDialog.Ask(this, "Delete", $"Delete {what}?", "Delete"))
        {
            return;
        }
        if (ExtractBusy(owner) is not null)
        {
            return;
        }
        if (node.Entry is { } entry)
        {
            owner.Archive.Remove(entry.Path);
        }
        else
        {
            owner.Archive.RemoveWhere(node.FullPath);
        }
        TabStrip.IsVisible = false;
        Breadcrumb.IsVisible = false;
        AfterStructuralEdit(owner);
    }

    private static bool IsImagePath(string path) =>
        path.EndsWith(".png", System.StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".webp", System.StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".bmp", System.StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".jpg", System.StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".jpeg", System.StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".gif", System.StringComparison.OrdinalIgnoreCase);

    // Builds an archive entry from a file's bytes. An image file (by source extension) is decoded to
    // straight-alpha RGBA and stored as an Image entry, so it renders and can be sliced with Auto
    // rectangle - matching how .hba stores images (decoded pixels, not the encoded file). WAV PCM and
    // Ogg Vorbis become Audio entries (below). Anything else (or an image that fails to decode) is
    // stored as raw Data. The Path is assigned by the
    // caller (which uses the resulting Type to decide whether to keep the extension).
    private static Entry MakeEntry(string sourcePath, byte[] bytes)
    {
        if (IsImagePath(sourcePath))
        {
            try
            {
                var (rgba, w, h) = BitmapUtil.DecodeRgba(bytes);
                if (w > 0 && h > 0)
                {
                    return new Entry
                    {
                        Type = EntryType.Image,
                        Raw = rgba,
                        Image = new ImageMeta { Width = (ushort)w, Height = (ushort)h, LogicalW = (ushort)w, LogicalH = (ushort)h },
                    };
                }
            }
            catch
            {
                // not a decodable image after all - fall through to raw Data
            }
        }
        // Audio by content (WB-0060). WAV PCM and Ogg Vorbis, the codecs Hba.Core has, become Audio
        // entries holding the whole original file with the header's meta; every other audio format
        // stays Data (it still plays in the viewer). Either way the extension is kept.
        if (AudioProbe.Detect(bytes, sourcePath) is { } audio && AudioProbe.MetaFor(bytes, audio) is { } meta)
        {
            return new Entry { Type = EntryType.Audio, Raw = bytes, Audio = meta };
        }
        return new Entry { Type = EntryType.Data, Raw = bytes };
    }

    // The stored entry path: an Image entry becomes raw RGBA (no longer a file format), so it is
    // stored extension-less; anything kept in its own format - data/json, fonts, audio, or an image
    // that failed to decode and stayed raw Data - keeps its extension (the viewer and game paths
    // rely on it). Only strips a trailing image extension.
    private static string NamePathFor(string desiredPath, EntryType type) =>
        type == EntryType.Image && IsImagePath(desiredPath)
            ? desiredPath[..desiredPath.LastIndexOf('.')]
            : desiredPath;

    private void AddFile(TreeNode node) => AddFileFlow(node, withFrames: false);

    // Add File with frame data: an image, then the frame-data JSON for it (explicit, its own menu item).
    private void AddFileWithFrames(TreeNode node) => AddFileFlow(node, withFrames: true);

    // The image file types the framed pickers offer (MakeEntry decodes these).
    private static readonly FilePickerFileType ImageFilesType =
        new("Images") { Patterns = new[] { "*.png", "*.webp", "*.bmp", "*.jpg", "*.jpeg", "*.gif" } };

    private static readonly FilePickerFileType JsonFilesType = new("JSON") { Patterns = new[] { "*.json" } };

    // Picks and parses the frame-data JSON for `imageFile`; null (status bar says why) when cancelled
    // or invalid. Nothing has changed yet when this runs.
    private async System.Threading.Tasks.Task<List<Frame>?> PickFramesJson(string imageFile, string verb)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Frame data (JSON) for {System.IO.Path.GetFileName(imageFile)}",
            AllowMultiple = false,
            FileTypeFilter = new[] { JsonFilesType, FilePickerFileTypes.All },
        });
        if (picked.Count == 0)
        {
            return null;
        }
        string json;
        try { json = await System.IO.File.ReadAllTextAsync(picked[0].Path.LocalPath); }
        catch (System.Exception ex)
        {
            StatusText.Text = $"{verb} refused: could not read the frame data: {ex.Message}";
            return null;
        }
        var (ok, msg, frames) = ParseFramesJson(json);
        if (!ok || frames is null)
        {
            StatusText.Text = $"{verb} refused: {msg}";
            return null;
        }
        return frames;
    }

    private async void AddFileFlow(TreeNode node, bool withFrames)
    {
        if (node.Owner is not { } owner)
        {
            return;
        }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = withFrames ? "Add image with frame data" : "Add file to archive",
            AllowMultiple = false,
            FileTypeFilter = withFrames ? new[] { ImageFilesType, FilePickerFileTypes.All } : null,
        });
        if (files.Count == 0)
        {
            return;
        }
        string local = files[0].Path.LocalPath;
        byte[] bytes = await System.IO.File.ReadAllBytesAsync(local);
        // Decode up-front so the suggested name reflects whether the file actually became a
        // format-less Image (extension dropped) or stayed in its own format (extension kept).
        var entry = MakeEntry(local, bytes);
        List<Frame>? frames = null;
        if (withFrames)
        {
            if (entry.Type != EntryType.Image)
            {
                StatusText.Text = $"Add file refused: {System.IO.Path.GetFileName(local)} is not a decodable image, so it cannot take frame data.";
                return;
            }
            // Parsed and validated before the archive is touched: a bad file refuses the add.
            if ((frames = await PickFramesJson(local, "Add file")) is null)
            {
                return;
            }
        }
        string prefix = node.IsArchiveRoot ? "" : node.FullPath;
        string baseName = entry.Type == EntryType.Image
            ? System.IO.Path.GetFileNameWithoutExtension(local)
            : System.IO.Path.GetFileName(local);
        string suggested = prefix.Length == 0 ? baseName : prefix + "/" + baseName;
        string? target = await InputDialog.Show(this, "Add file", "Entry path in archive:", suggested);
        if (target is null)
        {
            return; // cancelled
        }
        // The same rules as add_file (WB-0053): refused, not normalised.
        if (EntryPathRules.CheckNewName(target, "Entry path") is { } bad)
        {
            StatusText.Text = $"Add file refused: {bad}";
            return;
        }
        entry.Path = NamePathFor(target, entry.Type);
        // The path the archive will store (an image loses its extension) must pass too, before anything is removed.
        if (EntryPathRules.CheckNewName(entry.Path, "Entry path") is { } badStored)
        {
            StatusText.Text = entry.Path != target
                ? $"Add file refused: stored as \"{entry.Path}\" (image extension dropped): {badStored}"
                : $"Add file refused: {badStored}";
            return;
        }
        if (ExtractBusy(owner) is not null)
        {
            return;
        }
        // Named above while still an Image (extension dropped); the frames promote it to a spritesheet.
        if (frames is not null)
        {
            AttachFrames(entry, frames);
        }
        if (owner.Archive.Contains(entry.Path))
        {
            owner.Archive.Remove(entry.Path);
        }
        try
        {
            owner.Archive.Add(entry);
        }
        catch (System.ArgumentException ex)
        {
            // Last line of defence: Hba.Core refused the path (spec sect. 6) despite the check above.
            StatusText.Text = $"Add file refused: {ex.Message}";
            return;
        }
        AfterStructuralEdit(owner);
        StatusText.Text = entry.Type == EntryType.Spritesheet && entry.Sheet is { } sheet
            ? $"Added {entry.Path} (spritesheet {sheet.SheetW}x{sheet.SheetH}, {sheet.Frames.Count} frame{(sheet.Frames.Count == 1 ? "" : "s")})."
              + FrameData.OutOfBoundsNote(sheet.Frames, sheet.SheetW, sheet.SheetH)
            : entry.Type == EntryType.Image
            ? $"Added {entry.Path} (image {entry.Image!.Width}x{entry.Image.Height})"
            : $"Added {entry.Path} ({bytes.Length:N0} bytes)";
    }

    // Creates a virtual folder node in the tree. Folders are path-derived, so an empty one is
    // transient - it becomes real once a file is added under it (Add File defaults into it).
    private async void NewFolder(TreeNode node)
    {
        if (node.Owner is not { } owner)
        {
            return;
        }
        string prefix = node.IsArchiveRoot ? "" : node.FullPath;
        string? name = await InputDialog.Show(this, "New Folder", "Folder name:", "new_folder");
        if (name is null)
        {
            return; // cancelled
        }
        string full = prefix.Length == 0 ? name : prefix + "/" + name;
        // The entry-path rules (WB-0053), on the name as typed: refused, not trimmed into shape.
        if ((EntryPathRules.CheckNewName(name, "Folder name") ?? EntryPathRules.CheckNewName(full, "Folder path")) is { } bad)
        {
            StatusText.Text = $"New folder refused: {bad}";
            return;
        }
        if (node.Children.Any(c => c.IsFolder && !c.IsManifest && c.Name == name))
        {
            StatusText.Text = "A folder with that name already exists.";
            return;
        }
        if (ExtractBusy(owner) is not null)
        {
            return;
        }
        node.Children.Add(new TreeNode { Name = name, FullPath = full, Owner = owner });
        node.IsExpanded = true;
        StatusText.Text = $"Created folder {full}  (add a file to keep it)";
    }

    // Replaces an existing entry's content in place (same path). Images/spritesheets decode the
    // chosen PNG/BMP to RGBA and update dimensions; other types take the raw bytes.
    private async void ReplaceEntry(TreeNode node)
    {
        if (node.Owner is not { } owner || node.Entry is not { } entry)
        {
            return;
        }
        if (Whiteouts.Refuse(entry, "replace") is { } whiteout)
        {
            StatusText.Text = whiteout;
            return;
        }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Replace {node.Name}",
            AllowMultiple = false,
        });
        if (files.Count == 0)
        {
            return;
        }
        // Read and decode first: nothing is changed (or pushed for undo) unless the new content is good.
        byte[] newRaw;
        int w = 0, h = 0;
        bool pixels = entry.Type is EntryType.Image or EntryType.Spritesheet;
        try
        {
            byte[] bytes = await System.IO.File.ReadAllBytesAsync(files[0].Path.LocalPath);
            if (pixels)
            {
                (newRaw, w, h) = BitmapUtil.DecodeRgba(bytes);
            }
            else
            {
                newRaw = bytes;
            }
        }
        catch (System.Exception ex)
        {
            StatusText.Text = $"Replace failed: {ex.Message}";
            return;
        }
        if (ExtractBusy(owner) is not null)
        {
            return;
        }
        // Undoable: the snapshot carries the payload being replaced. An entry that cannot be read
        // (the usual reason to replace it) gets a metadata-only step, which undo then refuses.
        PushUndoFor(entry, false, TryReadPayload(entry, out byte[] before, out _) ? before : null);
        entry.Raw = newRaw;
        if (pixels)
        {
            // The logical size follows the new atlas size, per axis (WB-0026).
            if (entry.Type == EntryType.Spritesheet)
            {
                LogicalSize.Resize(entry.Sheet ??= new SpritesheetMeta(), w, h);
            }
            else
            {
                LogicalSize.Resize(entry.Image ??= new ImageMeta(), w, h);
            }
        }
        entry.ContentHash = Hba.Core.Hashing.HashContent(entry.Raw);
        MarkDirty(owner);
        ShowEntry(entry, owner); // refresh the viewer with the new content
        StatusText.Text = $"Replaced {entry.Path}";
    }

    // Replace with frame data: new pixels from an image plus a new frame table from a JSON file, as
    // ONE undo step (undo brings the old pixels, size, type and frames back together). Both files are
    // read, decoded and parsed before anything changes. A plain image is promoted to a spritesheet.
    private async void ReplaceEntryWithFrames(TreeNode node)
    {
        if (node.Owner is not { } owner || node.Entry is not { } entry)
        {
            return;
        }
        if (Whiteouts.Refuse(entry, "replace") is { } whiteout)
        {
            StatusText.Text = whiteout;
            return;
        }
        if (entry.Type is not (EntryType.Image or EntryType.Spritesheet))
        {
            StatusText.Text = "Replace with frame data needs an image or spritesheet entry.";
            return;
        }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Replace {node.Name} (image)",
            AllowMultiple = false,
            FileTypeFilter = new[] { ImageFilesType, FilePickerFileTypes.All },
        });
        if (files.Count == 0)
        {
            return;
        }
        string local = files[0].Path.LocalPath;
        if (await PickFramesJson(local, "Replace") is not { } frames)
        {
            return;
        }
        byte[] newRaw;
        int w, h;
        try
        {
            (newRaw, w, h) = BitmapUtil.DecodeRgba(await System.IO.File.ReadAllBytesAsync(local));
        }
        catch (System.Exception ex)
        {
            StatusText.Text = $"Replace failed: {ex.Message}";
            return;
        }
        // The entry may have been removed, or its archive closed, while the pickers were up.
        if (!_open.Contains(owner) || !HoldsEntry(owner, entry))
        {
            StatusText.Text = $"Replace not applied: {entry.Path} is no longer open.";
            return;
        }
        if (ExtractBusy(owner) is not null)
        {
            return;
        }
        // One step for both: the snapshot carries the payload being replaced and the old frame table.
        PushUndoFor(entry, false, TryReadPayload(entry, out byte[] before, out _) ? before : null);
        entry.Raw = newRaw;
        // The logical size follows the new atlas size, per axis (WB-0026); AttachFrames then promotes
        // a plain image with that size.
        if (entry.Type == EntryType.Spritesheet)
        {
            LogicalSize.Resize(entry.Sheet ??= new SpritesheetMeta(), w, h);
        }
        else
        {
            LogicalSize.Resize(entry.Image ??= new ImageMeta(), w, h);
        }
        AttachFrames(entry, frames);
        entry.ContentHash = Hba.Core.Hashing.HashContent(entry.Raw);
        MarkDirty(owner);
        RefreshRoot(owner); // the frame nodes (and maybe the type) changed
        ShowEntry(entry, owner);
        _animationWindow?.RefreshFrames();
        StatusText.Text = $"Replaced {entry.Path} ({w}x{h}) with {frames.Count} frame{(frames.Count == 1 ? "" : "s")}."
            + FrameData.OutOfBoundsNote(frames, w, h);
    }
}
