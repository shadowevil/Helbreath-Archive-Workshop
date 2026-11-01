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
    private async void SaveOwner(OpenArchive owner) => await SaveArchiveAsync(owner);

    // Saves an archive to disk off the UI thread (level-19 zstd on a big archive is slow), stamps
    // the clean fingerprint, and refreshes its subtree. Returns what the save durably wrote (1 .hba
    // + any .hbap parts) plus its re-read disk proof, or null on failure/busy - the dirty flag
    // clears only on success, so a failed or interrupted save keeps reporting dirty.
    //
    // An ordinary save copies every unchanged entry as it is stored; only new and changed entries
    // are encoded, at the Compression level. The whole archive is recompressed when `recompress`
    // asks for it (the Recompress archive action) or when the Compression level differs from the
    // level this archive was opened / last saved with (owner.BaselineLevel).
    //
    // `interactive` false (a save driven over MCP) shows no dialog: nothing may block the reply.
    // The outcome is always left on the owner: LastSaveLevel / LastSaveRecompressed on success,
    // LastSaveFailure on failure.
    private async System.Threading.Tasks.Task<SaveOutcome?> SaveArchiveAsync(
        OpenArchive owner, bool recompress = false, bool interactive = true)
    {
        if (owner.Saving)
        {
            StatusText.Text = $"A save of {owner.BaseName} is already writing to disk.";
            return null;
        }
        if (owner.Extracting)
        {
            // An extract_all is reading it: refused rather than rewriting the files under it. Every
            // save goes through here (Ctrl+S, the menus, a close prompt, Recompress, MCP save_archive);
            // auto-save checks first and waits instead (OnAutoSaveTick).
            string busy = $"{owner.BaseName} is being extracted; save when it finishes.";
            owner.LastSaveFailure = new SaveFailure(busy, null);
            StatusText.Text = busy;
            return null;
        }
        owner.LastSaveFailure = null;
        int level = _settings.CompressionLevel;
        bool recompressAll = recompress || level != owner.BaselineLevel;
        var split = owner.Split; // the policy this save writes under: it becomes SavedSplit on success
        // Splitting off => one huge part max, so SaveSplit writes a single .hba (and cleans up any
        // stale sidecars from a previous split). Splitting on => cap each file at PartSizeMB.
        long partMax = split.Enabled ? (long)split.PartSizeMB * 1024 * 1024 : long.MaxValue;
        string sizeNote = split.Enabled ? $", <={split.PartSizeMB}MB parts" : "";
        string recompressNote = recompressAll ? ", recompressing every entry" : "";
        StatusText.Text = $"Saving {System.IO.Path.GetFileName(owner.Path)} (level {level}{recompressNote}{sizeNote})...";
        SaveProgress.Value = 0;
        SaveProgress.IsVisible = true;
        var progress = new System.Progress<double>(p => SaveProgress.Value = p * 100);
        owner.Saving = true;
        owner.SaveStamp++; // a reload in flight drops its copy: this save may rewrite the files under it
        _savesInFlight++;
        System.Collections.Generic.List<string> written;
        System.Collections.Generic.IReadOnlyList<SavedFile>? proof = null;
        string? proofNote = null;
        try
        {
            written = await System.Threading.Tasks.Task.Run(
                () => owner.Archive.SaveSplit(owner.Path, partMax, owner.Key, level, progress, recompress: recompressAll));
            // Re-read the swapped files for the caller's disk proof while STILL holding the save
            // guard: released early, a concurrent save could swap different bytes underneath and the
            // "proof" would describe someone else's write. Each file is hashed as a stream (DiskProof).
            try
            {
                proof = await System.Threading.Tasks.Task.Run(() => DiskProof.Read(written));
            }
            catch (System.Exception ex)
            {
                // The bytes are durably on disk; only the verification read failed. Report that
                // honestly rather than turning a good save into a reported failure.
                proofNote = $"saved, but the disk proof could not be read back: {ex.Message}";
            }
        }
        catch (CorruptEntriesException ex)
        {
            // The save refused before touching any file: entries it had to carry over do not decode
            // or do not match their content hash. The archive in memory stays usable and dirty;
            // removing or replacing every listed entry makes it saveable again.
            SaveProgress.IsVisible = false;
            var corrupt = ex.Entries.Select(c => new CorruptEntry(c.Path, c.Error)).ToList();
            string message = $"Save refused: {corrupt.Count} corrupt {(corrupt.Count == 1 ? "entry" : "entries")} - remove or replace them, then save.";
            owner.LastSaveFailure = new SaveFailure(message, corrupt);
            StatusText.Text = message;
            if (interactive && _open.Contains(owner))
            {
                ShowCorruptEntries(owner, corrupt);
            }
            return null;
        }
        catch (PartSizeTooSmallException ex) when (split.Enabled)
        {
            // Refused before any file was touched: the part size cannot hold the archive directory.
            // The layout is not changed behind the user's back; the message says how to fix it.
            SaveProgress.IsVisible = false;
            bool fromArchive = owner.Archive.IsSpanned
                && split.PartSizeMB == (int)System.Math.Max(1, owner.Archive.PartSizeBytes / (1024 * 1024));
            string message = SplitLimit.Message(owner.BaseName, split.PartSizeMB, fromArchive, ex.MinimumBytes);
            owner.LastSaveFailure = new SaveFailure(message, null);
            StatusText.Text = message;
            return null;
        }
        catch (System.Exception ex)
        {
            SaveProgress.IsVisible = false;
            string message = $"Save failed: {ex.Message}";
            owner.LastSaveFailure = new SaveFailure(message, null);
            StatusText.Text = message;
            return null;
        }
        finally
        {
            owner.Saving = false;
            _savesInFlight--;
            if (!_open.Contains(owner))
            {
                // Closed or replaced while this save was writing: ReleaseArchive left the handles
                // to the save, so they are let go here (also the ones the save re-pointed it at).
                owner.Archive.Dispose();
            }
        }
        SaveProgress.IsVisible = false;
        owner.BaselineLevel = level;
        owner.SavedSplit = split; // a policy changed while this save ran stays pending
        owner.LastSaveLevel = level;
        owner.LastSaveRecompressed = recompressAll;
        if (_corruptDialog is { } stale && ReferenceEquals(stale.Archive, owner))
        {
            stale.Close(); // the entries it listed are gone or replaced: this save carried none of them
        }
        if (written.Count > 1)
        {
            StatusText.Text = $"Saved {System.IO.Path.GetFileName(owner.Path)} across {written.Count} files (1 .hba + {written.Count - 1} .hbap parts)";
        }
        // The save itself no longer leaves anything resident (it copies unchanged entries without
        // decoding them, and drops what it read to encode). Entries that were ALREADY resident stay
        // so - every entry edited since the last save holds its payload in memory - and now that they
        // are on disk they are reloadable, so drop them and return a big archive to its lean,
        // just-opened footprint. Viewers and undo snapshots hold their own references to the bytes.
        owner.Archive.UnloadAll();
        owner.CleanHash = ComputeStateHash(owner.Archive);
        // No tree rebuild: a save changes no path, type or entry object (it re-points entries at the
        // new files), so only the root label's star changes. Rebuilding cost 0.6 s at 250k entries and
        // 1.8 s at 500k on the UI thread, plus a fresh node per entry (WB-0048).
        UpdateDirty(owner);
        UpdateStatus();
        return new SaveOutcome(written, proof, proofNote);
    }

    // Shows (or refreshes) the list of entries a refused save named as corrupt. Not modal: the
    // user works through the list in the tree - Go to entry, then Delete or Replace - while it
    // stays up, and an auto-save that is refused again only refreshes the list.
    private void ShowCorruptEntries(OpenArchive owner, System.Collections.Generic.IReadOnlyList<CorruptEntry> entries)
    {
        if (_corruptDialog is { } open && ReferenceEquals(open.Archive, owner))
        {
            open.SetEntries(entries);
            return;
        }
        _corruptDialog?.Close();
        var dialog = new CorruptEntriesDialog(owner, entries, path => StatusText.Text = RevealEntry(owner, path).Msg);
        _corruptDialog = dialog;
        dialog.Closed += (_, _) => { if (ReferenceEquals(_corruptDialog, dialog)) _corruptDialog = null; };
        dialog.Show(this);
    }

    // Saves an archive with every entry encoded again at the current Compression level, even when
    // it has no unsaved changes (Tools > Recompress archive, and the archive root's context menu).
    private async void RecompressOwner(OpenArchive? owner)
    {
        if (owner is null || !_open.Contains(owner))
        {
            StatusText.Text = "Select an archive to recompress.";
            return;
        }
        if (owner.Saving)
        {
            StatusText.Text = $"A save of {owner.BaseName} is already writing to disk.";
            return;
        }
        if (await SaveArchiveAsync(owner, recompress: true) is not null)
        {
            StatusText.Text = $"Recompressed {owner.BaseName} at level {owner.LastSaveLevel}";
        }
    }

    private void OnRecompress(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => RecompressOwner(_activeOwner);

    // The archive's logical fingerprint (ArchiveFingerprint), compared against CleanHash for dirty state.
    private static byte[] ComputeStateHash(Archive archive) => ArchiveFingerprint.Compute(archive);

    // Unsaved: the content differs from the last open / save, or the split policy was changed since
    // (the next save rewrites the layout, WB-0021). A Compression-level change is a global setting and
    // does not count: it applies at each archive's next save.
    private bool IsDirty(OpenArchive owner) => owner.IsDirtyGiven(ComputeStateHash(owner.Archive));

    private void UpdateDirty(OpenArchive owner) =>
        owner.Root.Name = RootLabel(owner, IsDirty(owner));

    // The archive-root row's text: the file name, "[encrypted]" for an encrypted archive, then the
    // unsaved-changes star.
    private static string RootLabel(OpenArchive owner, bool dirty) =>
        owner.BaseName
        + (owner.Archive.Encryption != EncryptionAlgo.None ? "  [encrypted]" : "")
        + (dirty ? "  *" : "");

    // A structural edit (add / remove / rename) mutates in memory and refreshes the tree
    // INSTANTLY, marking the archive dirty. The (slow, level-19) save happens only when the
    // user explicitly saves - never implicitly on every edit.
    private void AfterStructuralEdit(OpenArchive owner)
    {
        ForgetRemovedCurrentEntry(); // a deleted current entry leaves the viewer (WB-0024)
        RefreshRoot(owner);
        UpdateStatus();
        MarkDirty(owner);
    }

    private Avalonia.Threading.DispatcherTimer? _autoSaveTimer;
    private OpenArchive? _autoSavePending;

    // Marks the archive dirty and, when auto-save is on, schedules a debounced save (so a
    // continuous drag saves once after it settles, not on every tick).
    private void MarkDirty(OpenArchive owner)
    {
        owner.EditStamp++; // a reload in flight compares this (undo / redo show up in the state hash)
        UpdateDirty(owner);
        if (!_settings.AutoSave)
        {
            return;
        }
        _autoSavePending = owner;
        if (_autoSaveTimer is null)
        {
            _autoSaveTimer = new Avalonia.Threading.DispatcherTimer { Interval = System.TimeSpan.FromSeconds(1.5) };
            _autoSaveTimer.Tick += OnAutoSaveTick;
        }
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    private async void OnAutoSaveTick(object? sender, System.EventArgs e)
    {
        _autoSaveTimer?.Stop();
        if (_autoSavePending is { } owner && _open.Contains(owner) && IsDirty(owner))
        {
            if (owner.Extracting)
            {
                _autoSaveTimer?.Start(); // skipped, not dropped: try again once the extract is done
                return;
            }
            if (await SaveArchiveAsync(owner) is not null)
            {
                StatusText.Text = $"Auto-saved {owner.BaseName}";
            }
        }
    }

    private void OnToggleAutoSave(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _settings.AutoSave = !_settings.AutoSave;
        _settings.Save();
        UpdateAutoSaveHeader();
        StatusText.Text = _settings.AutoSave ? "Auto-save on" : "Auto-save off";
        if (_settings.AutoSave && _activeOwner is { } owner && IsDirty(owner))
        {
            MarkDirty(owner);
        }
    }

    private void UpdateAutoSaveHeader()
    {
        if (AutoSaveItem is not null)
        {
            AutoSaveItem.Header = _settings.AutoSave ? "Auto-save: On" : "Auto-save: Off";
        }
    }

    private void OnCompLevel(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && int.TryParse(tag, out int level))
        {
            _settings.CompressionLevel = level;
            _settings.Save();
            UpdateCompressionHeader();
            // The level is used for new and changed entries. An archive opened / last saved at
            // another level is recompressed in full by its next save (SaveArchiveAsync). A global
            // setting: no archive is marked unsaved by it (WB-0021), so the status bar says when it
            // takes effect.
            bool pending = _open.Any(o => o.BaselineLevel != level);
            string slow = level >= 15 ? " (max ratio, slow)" : "";
            StatusText.Text = pending
                ? $"Compression level {level}{slow}: applies at each archive's next save, which recompresses the whole archive at this level (archives are not marked unsaved)."
                : $"Compression level {level}{slow}: applies to new and changed entries on save.";
        }
    }

    private void UpdateCompressionHeader()
    {
        if (CompressionItem is not null)
        {
            CompressionItem.Header = $"Compression: {_settings.CompressionLevel}";
            ToolTip.SetTip(CompressionItem,
                "The level used for new and changed entries when an archive is saved; unchanged entries are copied as stored.\n" +
                "Changing the level makes the next save recompress the whole archive at the new level.");
        }
    }

    private void OnExtractFormat(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string fmt })
        {
            _settings.ExtractImageFormat = BitmapUtil.NormalizeImageFormat(fmt);
            _settings.Save();
            UpdateExtractFormatHeader();
            StatusText.Text = $"Extract images as {_settings.ExtractImageFormat.ToUpperInvariant()}";
        }
    }

    private void UpdateExtractFormatHeader()
    {
        if (ExtractFormatItem is not null)
        {
            ExtractFormatItem.Header = $"Extract images as: {BitmapUtil.NormalizeImageFormat(_settings.ExtractImageFormat).ToUpperInvariant()}";
        }
    }

    // Edits the split policy for the active archive (or the global default when nothing is open).
    // The policy is applied on the next save and persisted into the archive's own header.
    private async void OnSplitSettings(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var owner = _activeOwner ?? _open.FirstOrDefault();
        var current = owner?.Split ?? new SplitConfig(_settings.SplitByDefault, _settings.PartSizeMB);
        var result = await SizeDialog.Show(this, current);
        if (result is null)
        {
            return;
        }
        // Always update the global default (the dialog edits it; the MCP path does not); also
        // retarget the active archive if there is one.
        _settings.SplitByDefault = result.Enabled;
        _settings.PartSizeMB = result.PartSizeMB;
        _settings.Save();
        if (owner is not null)
        {
            StatusText.Text = ApplySplitPolicy(owner, result).Message;
            return;
        }
        StatusText.Text = result.Enabled
            ? $"Splitting on at {result.PartSizeMB} MB per file (applies on save)"
            : "Splitting off (single file, applies on save)";
    }

    // Sets one open archive's split policy: the per-archive half of Tools > Archive splitting, shared
    // with automation. UI thread. The global default is NOT touched (the dialog sets it itself). The
    // change is unsaved until a save writes it (OpenArchive.LayoutPending, WB-0021), so it marks the
    // archive dirty (and arms auto-save); setting the policy it already has changes nothing. Refused
    // (Ok false, nothing changed) for a part size under 1 MB, or one smaller than Hba.Core's minimum
    // for the archive as it stands (Archive.MinPartSizeBytes; the save checks again, since later
    // edits can grow the directory). Leaves its message in the status bar.
    internal ActionResult ApplySplitPolicy(OpenArchive owner, SplitConfig cfg)
    {
        if (!_open.Contains(owner))
        {
            return new ActionResult(false, $"{owner.BaseName} is no longer open.");
        }
        if (cfg.Enabled)
        {
            if (cfg.PartSizeMB < 1)
            {
                return Status(new ActionResult(false, $"part size must be at least 1 MB (got {cfg.PartSizeMB})."));
            }
            long minimum;
            try
            {
                minimum = owner.Archive.MinPartSizeBytes();
            }
            catch (System.Exception)
            {
                minimum = 0; // could not be computed now: the save checks it
            }
            if ((long)cfg.PartSizeMB * 1024 * 1024 < minimum)
            {
                return Status(new ActionResult(false,
                    $"{cfg.PartSizeMB} MB parts are too small for {owner.BaseName}: the smallest workable part size is " +
                    $"{SplitLimit.MinimumMB(minimum)} MB ({minimum:N0} bytes). Nothing was changed."));
            }
        }
        bool changed = owner.Split != cfg;
        owner.Split = cfg;
        if (changed)
        {
            MarkDirty(owner); // a changed policy is unsaved until a save writes it (LayoutPending)
        }
        string what = cfg.Enabled
            ? $"Splitting {owner.BaseName} at {cfg.PartSizeMB} MB per file"
            : $"Not splitting {owner.BaseName} (single file)";
        string when = owner.LayoutPending ? "applies on save" : "as saved";
        return Status(new ActionResult(true, $"{what} ({when})."));

        ActionResult Status(ActionResult r)
        {
            StatusText.Text = r.Message;
            return r;
        }
    }

    // Per-level compression throughput (raw MB/s), derived from a measured benchmark on the
    // item set. Estimated time = rawBytes / throughput, scaled to the archive being saved. That is
    // the cost of a FULL recompress (every entry encoded again); an ordinary save only encodes new
    // and changed entries and copies the rest.
    private static readonly (int Level, string Name, double MBps)[] CompLevels =
    {
        (1, "Fastest", 190.0),
        (3, "Fast", 167.0),
        (6, "Balanced", 82.0),
        (9, "High", 60.0),
        (19, "Maximum", 3.9),
    };

    private static string EstimateSaveText(double mbps, long rawBytes)
    {
        double secs = rawBytes / (mbps * 1_000_000.0);
        if (secs < 1) return "<1s";
        if (secs < 60) return $"~{secs:0.#}s";
        return $"~{secs / 60:0.#}m";
    }

    // When the Compression submenu opens, label each level with the estimated time to recompress
    // the archive currently being worked on (its uncompressed size) at that level: what the next
    // save costs after picking a level other than the one the archive is stored at, and what
    // Recompress archive costs at the current one ("*" marks the current setting).
    private void OnCompressionOpened(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var owner = _activeOwner ?? _open.FirstOrDefault();
        long raw = owner is null ? 0 : owner.Archive.EntriesUnsorted().Sum(x => (long)x.RawSize);
        if (CompressionItem is null)
        {
            return;
        }
        foreach (var mi in CompressionItem.Items.OfType<MenuItem>())
        {
            if (mi.Tag is string tag && int.TryParse(tag, out int level))
            {
                var spec = CompLevels.First(c => c.Level == level);
                string estimate = raw > 0 ? $"   recompress {EstimateSaveText(spec.MBps, raw)}" : "";
                string mark = level == _settings.CompressionLevel ? "  *" : "";
                mi.Header = $"{spec.Name} ({level}){estimate}{mark}";
            }
        }
    }

    private void OnSave(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SaveActive();

    private void SaveActive()
    {
        if (_activeOwner is { } owner)
        {
            SaveOwner(owner);
        }
    }

    private void ShowManifest(OpenArchive owner)
    {
        SupersedeView();
        _currentCanvas = null;
        _currentFrameEditor = null;
        _currentEntry = null;
        BreadcrumbActions.Content = null;

        TabIcon.Source = _jsonIcon;
        TabLabel.Text = "manifest";
        TabStrip.IsVisible = true;
        BreadcrumbText.Text = $"{owner.BaseName}  -  {owner.Archive.Count} entries (read-only manifest)";
        Breadcrumb.IsVisible = true;

        ViewerHost.Content = new AvaloniaEdit.TextEditor
        {
            Document = new AvaloniaEdit.Document.TextDocument(BuildManifestText(owner)),
            IsReadOnly = true,
            ShowLineNumbers = true,
            FontFamily = new FontFamily("Cascadia Code, Consolas, monospace"),
            FontSize = 12.5,
            Background = Brushes.Transparent,
            Padding = new Thickness(8, 6),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
    }

    private static string BuildManifestText(OpenArchive owner)
    {
        var sb = new StringBuilder();
        var entries = owner.Archive.Entries();
        long raw = 0, stored = 0;
        foreach (var e in entries) { raw += (long)e.RawSize; stored += (long)e.StoredSize; }
        sb.Append($"# {owner.BaseName}\n");
        sb.Append($"# {entries.Count} entries    {raw:N0} raw / {stored:N0} stored");
        if (owner.Archive.Encryption != EncryptionAlgo.None) sb.Append("    [encrypted]");
        sb.Append("\n#\n");
        foreach (var e in entries)
        {
            sb.Append($"{e.Path}\n    {e.Type.ToString().ToLowerInvariant()}  {e.RawSize:N0} / {e.StoredSize:N0}  [{Format.FlagLetters(e.OnDiskFlags)}]");
            if (e.Type == EntryType.Spritesheet && e.Sheet is { } s)
            {
                sb.Append($"  {s.SheetW}x{s.SheetH}  {s.Frames.Count} frames");
            }
            else if (e.Type == EntryType.Image && e.Image is { } im)
            {
                sb.Append($"  {im.Width}x{im.Height}");
            }
            else if (e.Type == EntryType.Audio && e.Audio is { } au)
            {
                sb.Append($"  {au.SampleRate}Hz {au.Channels}ch");
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }
}
