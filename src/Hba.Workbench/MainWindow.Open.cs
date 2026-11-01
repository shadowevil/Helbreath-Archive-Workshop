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
    // --- opening archives ------------------------------------------------------------

    // Opens archives passed on the command line (file association / "exe path.hba ..."). Returns at
    // once: the opens run in the background (_argsOpen), and OnWindowOpened waits for them before it
    // asks for any keyfile they need.
    public void OpenFromArgs(string[] args)
    {
        var files = args
            .Where(a => !string.IsNullOrWhiteSpace(a) && System.IO.File.Exists(a))
            .Select(a => System.IO.Path.GetFullPath(a))
            .ToList();
        if (files.Count == 0)
        {
            return;
        }
        _activateOnOpen = true; // set now: the window may open before the archives do
        _argsOpen = OpenFromArgsAsync(files);
    }

    private async System.Threading.Tasks.Task OpenFromArgsAsync(List<string> files)
    {
        foreach (var full in files)
        {
            if (!(await LoadArchiveAsync(full)).Ok && _openFailure != OpenFailure.Other)
            {
                _pendingKeyPrompts.Add(full); // asked once the window is up: a dialog needs a shown owner
            }
        }
    }

    private System.Threading.Tasks.Task _argsOpen = System.Threading.Tasks.Task.CompletedTask;
    private readonly List<string> _pendingKeyPrompts = new();

    // When launched to open a file, bring the window to the foreground so it isn't buried.
    private async void OnWindowOpened(object? sender, System.EventArgs e)
    {
        if (!_activateOnOpen)
        {
            return;
        }
        _activateOnOpen = false;
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Topmost = false, Avalonia.Threading.DispatcherPriority.Background);

        await _argsOpen; // the command-line opens decide which archives still need a keyfile
        var pending = _pendingKeyPrompts.ToList();
        _pendingKeyPrompts.Clear();
        foreach (var p in pending)
        {
            await OpenWithKeyPromptAsync(p);
        }
    }

    private async void OnOpenClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open .hba archive",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("HBA archive") { Patterns = new[] { "*.hba" } },
                FilePickerFileTypes.All,
            },
        });
        if (files.Count > 0)
        {
            await OpenWithKeyPromptAsync(files[0].Path.LocalPath);
        }
    }

    // The interactive open: LoadArchiveAsync (which tries every stored key), and only while that fails
    // for want of a (right) key, ask for a keyfile and try it, until the archive opens or the user
    // cancels. Only user-initiated opens come here; LoadArchiveAsync itself (and so every MCP open)
    // never prompts. A picked key joins the key store only once it opens the archive, so a failed one
    // leaves nothing behind.
    private async System.Threading.Tasks.Task<bool> OpenWithKeyPromptAsync(string path)
    {
        string name = System.IO.Path.GetFileName(path);
        var first = await LoadArchiveAsync(path);
        bool ok = first.Ok;
        if (!ok && _openFailure == OpenFailure.Other && first.PendingSaveFiles is { } leftovers)
        {
            // A save of it was interrupted: offer to finish it, then open the finished set (WB-0015).
            var (finished, finishKey) = await OfferFinishSaveAsync(path, leftovers);
            return finished && await OpenAfterFinishAsync(path, finishKey);
        }
        while (!ok)
        {
            if (_openFailure == OpenFailure.Other)
            {
                return false;
            }
            string message = _openFailure == OpenFailure.NeedsKey
                ? $"{name} is encrypted. Choose its 32-byte keyfile."
                : $"That key does not open {name}. Choose its 32-byte keyfile.";
            var picked = await KeyPromptDialog.Ask(this, "Encrypted archive", message);
            if (picked is null)
            {
                StatusText.Text = $"Open cancelled: {name} was not opened.";
                return false;
            }
            ok = (await LoadArchiveAsync(path, picked.Bytes, picked.Path)).Ok;
        }
        return true;
    }

    private KeysWindow? _keysWindow;

    // Tools > Keys...: the keys loaded in this instance (one window, brought forward if already open).
    private void OnKeysClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_keysWindow is not null)
        {
            _keysWindow.Activate();
            return;
        }
        _keysWindow = new KeysWindow(_keys, () => _open);
        _keysWindow.Closed += (_, _) => _keysWindow = null;
        _keysWindow.Show(this);
    }

    // Why the last LoadArchiveAsync failed, for the interactive open paths that answer a key problem
    // with a keyfile prompt. LoadArchiveAsync itself never shows UI; it sets this (as it finishes) and
    // leaves the text in StatusText. (OpenFailure and OpenAttempt are ArchiveOpener's.)
    private OpenFailure _openFailure;

    // The interrupted-save ".tmp" files the open that is finishing found next to its set (set by
    // LoadArchiveCoreAsync under the open gate, read back by LoadArchiveAsync into its LoadOutcome).
    private IReadOnlyList<string>? _pendingSaveFiles;

    // The open copy of `path` (same file, as the swap in LoadArchiveCoreAsync matches it) while
    // extract_all is reading it; null otherwise.
    private OpenArchive? ExtractingCopyOf(string path) =>
        _open.FirstOrDefault(o => o.Extracting && string.Equals(o.Path, path, System.StringComparison.OrdinalIgnoreCase));

    // Archive.FindSaveTempFiles for `path`, or null when there are none or they cannot be listed.
    private static IReadOnlyList<string>? PendingSaveFilesOf(string path)
    {
        try
        {
            var found = Archive.FindSaveTempFiles(path);
            return found.Count > 0 ? found.Select(System.IO.Path.GetFullPath).ToList() : null;
        }
        catch (System.Exception)
        {
            return null;
        }
    }

    // Opens run one at a time (a SemaphoreSlim, so a queued open waits without blocking the UI):
    // File > Open, the command line, a forwarded hand-off, the key prompt, a reload and MCP opens all
    // come through LoadArchiveAsync, so two opens never interleave their _open / _roots / key-store
    // updates, and _openFailure always describes the open that just finished.
    private readonly System.Threading.SemaphoreSlim _openGate = new(1, 1);
    private bool _windowClosed; // the window has closed: an open still in flight lets its archive go

    // Opens an archive and ADDS it to the tree as a new root (refreshing it if already open).
    // Returns true on success; on failure the reason is left in StatusText (and _openFailure says
    // whether it was a missing or wrong key). Never shows UI.
    //   onlyKey == null (or empty): an unencrypted archive just opens; an encrypted one is tried
    //     against every key in the store, most recently used first, and the first that passes the key
    //     check opens it. An empty store is "needs a key"; no key fitting is "wrong key".
    //   onlyKey given: only that key is tried. When it opens an encrypted archive and `remember` is
    //     set it joins the store (keySource = the keyfile path, if any); a failed key is never added.
    //     `remember: false` (a reload) adds nothing, though KeyId is still set if the key is stored.
    // The key that opened it is recorded on the OpenArchive (Key for saves, KeyId for the store entry).
    //
    //   replacing given: this is a reload of that open archive (`remember` stays false). The fresh
    //     copy is dropped (disposed, Ok false) when, by the time it has opened, `replacing` has left
    //     the workspace (closed or swapped), a save of it is writing, or it was edited after this call
    //     started. Discarding edits made BEFORE the call is the caller's decision, not checked here.
    //
    // Called on the UI thread. Archive.Open, the key attempts, the wrong-key probe and the clean
    // fingerprint run on the thread pool; the tree, _open / _roots and the key store are updated back
    // on the UI thread. The task completes once the archive is in _open and its root in _roots (or the
    // failure is recorded). It never faults. The outcome's Message is the text this open left in
    // StatusText, captured before the next queued open can overwrite it with "Opening ...".
    private async System.Threading.Tasks.Task<LoadOutcome> LoadArchiveAsync(
        string path, byte[]? onlyKey = null, string? keySource = null, bool remember = true,
        OpenArchive? replacing = null)
    {
        string name = System.IO.Path.GetFileName(path);
        // A reload's baseline, taken as the call starts: an edit after this point drops the reload.
        var baseline = replacing is null ? null
            : new ReloadBaseline(replacing.EditStamp, replacing.SaveStamp, ComputeStateHash(replacing.Archive));
        StatusText.Text = $"Opening {name}...";
        await _openGate.WaitAsync();
        try
        {
            StatusText.Text = $"Opening {name}..."; // again: it may have queued behind another open
            _pendingSaveFiles = null;
            var (ok, failure, message) = await LoadArchiveCoreAsync(path, name, onlyKey, keySource, remember, replacing, baseline);
            _openFailure = failure; // set only as the open finishes, never while another is running
            return new LoadOutcome(ok, message, ok ? null : _pendingSaveFiles);
        }
        finally
        {
            _openGate.Release();
        }
    }

    // What a reload compares against when its fresh copy is ready: the archive's edit and save
    // counters and its logical fingerprint when the reload started.
    private sealed record ReloadBaseline(int EditStamp, int SaveStamp, byte[] StateHash);

    private async System.Threading.Tasks.Task<(bool Ok, OpenFailure Failure, string Message)> LoadArchiveCoreAsync(
        string path, string name, byte[]? onlyKey, string? keySource, bool remember,
        OpenArchive? replacing, ReloadBaseline? baseline)
    {
        // Every way out leaves its text in StatusText (for the user) and returns the same text.
        (bool, OpenFailure, string) Done(bool ok, OpenFailure failure, string message)
        {
            StatusText.Text = message;
            return (ok, failure, message);
        }

        // Re-opening (or reloading) an archive that extract_all is reading would swap it out from
        // under the extract: refused before anything is opened.
        if (ExtractingCopyOf(path) is { } extracting)
        {
            return Done(false, OpenFailure.Other, $"{extracting.BaseName} is being extracted; retry when it finishes.");
        }
        if (onlyKey is { Length: 0 })
        {
            onlyKey = null; // an unencrypted archive's own key is empty: no key supplied
        }
        if (onlyKey is not null && onlyKey.Length != Format.AeadKeySize)
        {
            return Done(false, OpenFailure.Other, $"keyfile must be {Format.AeadKeySize} bytes (got {onlyKey.Length}).");
        }

        // The keys an encrypted archive is tried with, read here because the key store is UI-thread
        // state: the given key alone, or every stored key, most recently used first.
        var keys = new List<(byte[] Bytes, StoredKey? Stored)>();
        if (onlyKey is not null)
        {
            keys.Add((onlyKey, _keys.FindByBytes(onlyKey)));
        }
        else
        {
            foreach (var k in _keys.ByRecentUse())
            {
                keys.Add((k.Bytes, k));
            }
        }

        OpenAttempt attempt;
        try
        {
            attempt = await System.Threading.Tasks.Task.Run(() => ArchiveOpener.Open(path, name, onlyKey is not null, keys));
        }
        catch (System.Exception ex)
        {
            attempt = new OpenAttempt(null, System.Array.Empty<byte>(), null, null, OpenFailure.Other, $"Could not open: {ex.Message}");
        }
        if (attempt.Archive is not { } archive)
        {
            string error = attempt.Error ?? $"Could not open {name}.";
            if (attempt.Failure == OpenFailure.Other && PendingSaveFilesOf(path) is { } pending)
            {
                // The set may be one a save was interrupted in: point at the repair (WB-0015).
                _pendingSaveFiles = pending;
                // One sentence after the open's own message, which may or may not end in a period.
                string head = error.TrimEnd();
                if (!head.EndsWith('.') && !head.EndsWith('!') && !head.EndsWith('?'))
                {
                    head += ".";
                }
                error = $"{head} Interrupted save files were found ({pending.Count}): finish the save first " +
                        "(File > Finish interrupted save..., or the finish_save tool).";
            }
            return Done(false, attempt.Failure, error);
        }
        if (ExtractingCopyOf(path) is { } late)
        {
            archive.Dispose(); // an extract of the open copy started while this was opening
            return Done(false, OpenFailure.Other, $"{late.BaseName} is being extracted; retry when it finishes.");
        }
        if (_windowClosed)
        {
            archive.Dispose(); // the window went away while this was opening: nothing will show it
            return (false, OpenFailure.Other, $"Open of {name} dropped: the window closed.");
        }
        if (replacing is not null && baseline is not null)
        {
            // A reload swaps its fresh copy in only for the archive it set out to replace, untouched.
            string? dropped =
                !_open.Contains(replacing) ? "archive was closed or replaced"
                : replacing.Saving ? "a save of it is writing to disk"
                : replacing.SaveStamp != baseline.SaveStamp ? "a save of it ran while reloading"
                : replacing.EditStamp != baseline.EditStamp
                  || !ComputeStateHash(replacing.Archive).AsSpan().SequenceEqual(baseline.StateHash)
                    ? "it was edited while reloading"
                : null;
            if (dropped is not null)
            {
                archive.Dispose(); // never added: do not leave its files held
                return Done(false, OpenFailure.Other, $"Reload of {name} dropped: {dropped}.");
            }
        }

        try
        {
            byte[] usedKey = attempt.Key;
            // Looked up again: the store may have changed (Tools > Keys) while the archive was opening.
            StoredKey? usedStored = attempt.Stored is null ? null : _keys.FindByBytes(usedKey);
            bool encrypted = archive.Encryption != EncryptionAlgo.None;
            var owner = new OpenArchive(path, archive, usedKey)
            {
                BaseName = System.IO.Path.GetFileName(path),
                CleanHash = attempt.CleanHash!,
                BaselineLevel = _settings.CompressionLevel,
                // A spanned archive reports its own cap; otherwise fall back to the global default.
                Split = archive.IsSpanned
                    ? new SplitConfig(true, (int)System.Math.Max(1, archive.PartSizeBytes / (1024 * 1024)))
                    : new SplitConfig(_settings.SplitByDefault, _settings.PartSizeMB),
            };
            owner.SavedSplit = owner.Split; // nothing pending at open (WB-0021)
            var root = new TreeNode
            {
                Name = RootLabel(owner, dirty: false),
                FullPath = path,
                Icon = _hbaIcon,
                IsArchiveRoot = true,
                IsExpanded = true,
                Owner = owner,
            };
            owner.Root = root;
            BuildInto(root.Children, owner);

            int existing = _open.FindIndex(
                o => string.Equals(o.Path, path, System.StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
            {
                // Re-opening a file already in the workspace SWAPS in a new OpenArchive. Anything
                // still pointing at the old one (the active-archive pointer, the on-screen entry,
                // its undo stacks) would now be aimed at a detached copy: edits would appear to
                // succeed, show up in reads that follow the same pointer, and then be silently
                // dropped by a save, which serialises whatever is in _open. Retarget them here.
                var old = _open[existing];
                DetachOwner(old, owner);
                _open[existing] = owner;
                _roots[existing] = root;
                ReleaseArchive(old); // the replaced copy's file handles; nothing points at it any more
            }
            else
            {
                _open.Add(owner);
                _roots.Add(root);
            }
            if (encrypted)
            {
                // The key opened it, so it is worth keeping: join the store (unless this is a reload),
                // and record which store entry it was.
                if (usedStored is null && onlyKey is not null && remember)
                {
                    usedStored = _keys.Add(usedKey, null, keySource).Key;
                }
                if (usedStored is not null)
                {
                    _keys.MarkUsed(usedStored);
                    owner.KeyId = usedStored.Id;
                }
            }
            UpdateStatus();
            return (true, OpenFailure.Other, StatusText.Text ?? ""); // the workspace summary UpdateStatus wrote
        }
        catch (System.Exception ex)
        {
            archive.Dispose(); // opened but never added to the workspace: do not leave its files held
            return Done(false, OpenFailure.Other, $"Could not open: {ex.Message}");
        }
    }

    // Closes the file handles of an archive that has left the workspace (closed, replaced by a
    // reload, or the app is exiting). An opened Hba.Core Archive holds its files open until Dispose.
    // While a save of it is still writing, the handles are left alone: the save reads the old files
    // through them and re-points the archive at the new ones, so SaveArchiveAsync releases them
    // itself once the save has finished. Dispose is idempotent.
    private static void ReleaseArchive(OpenArchive owner)
    {
        if (!owner.Saving)
        {
            owner.Archive.Dispose();
        }
    }

    // Drops every reference to an OpenArchive that is leaving the workspace (closed, or replaced by
    // a fresh load of the same file). `replacement` is the archive taking its place, or null when it
    // is simply going away. Nothing may keep pointing at `old` afterwards: a stale pointer turns
    // later edits into writes against an archive nobody saves.
    private void DetachOwner(OpenArchive old, OpenArchive? replacement)
    {
        foreach (var e in old.Archive.EntriesUnsorted())
        {
            _history.Remove(e); // undo stacks key off the discarded Entry objects
        }
        if (ReferenceEquals(_activeOwner, old))
        {
            _activeOwner = replacement;
        }
        if (_corruptDialog is { } dialog && ReferenceEquals(dialog.Archive, old))
        {
            dialog.Close(); // its "Go to entry" would aim at the departing archive
        }
        // If the viewer is showing an entry from the departing archive, tear the view down: its
        // canvas / frame editor / animation window all hold that Entry by reference. That includes
        // an entry no other open archive holds (one already deleted from `old`, WB-0024).
        bool viewingOld = _currentEntry is { } cur
            && !_open.Any(o => !ReferenceEquals(o, old) && HoldsEntry(o, cur));
        if (viewingOld)
        {
            ClearCurrentView(replacement is null && _open.Count <= 1
                ? "Open a .hba archive to browse its contents."
                : "Select an entry to inspect it.");
        }
    }

    // --- New archive -----------------------------------------------------------------

    private async void OnNew(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "New .hba archive",
            SuggestedFileName = "new.hba",
            DefaultExtension = "hba",
            FileTypeChoices = new[] { new FilePickerFileType("HBA archive") { Patterns = new[] { "*.hba" } } },
        });
        if (file is null)
        {
            return;
        }
        string path = file.Path.LocalPath;
        try
        {
            new Archive().Save(path, System.Array.Empty<byte>());
        }
        catch (System.Exception ex)
        {
            StatusText.Text = $"New failed: {ex.Message}";
            return;
        }
        await LoadArchiveAsync(path);
    }
}
