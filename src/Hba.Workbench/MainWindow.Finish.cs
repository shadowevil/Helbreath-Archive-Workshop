using System.Collections.Generic;
using System.Linq;
using Avalonia.Platform.Storage;

namespace Hba.Workbench;

public partial class MainWindow
{
    // --- finishing an interrupted save (WB-0015) -------------------------------------

    // Finishes a spanned (or single-file) save that was interrupted between its file swaps, from the
    // ".tmp" files it kept (Archive.FinishSave, via SaveFinisher). Called on the UI thread; the library
    // call runs on the thread pool, inside the open gate so no open of the same files interleaves.
    // `path` may name the primary or any file of the set (a part, or a ".tmp"). Refused (Ok false) when
    // the archive is open in the workspace: its handles and in-memory copy describe the files being
    // replaced; and while any save is writing (Reason "SaveInProgress"). With `key` null and an
    // encrypted set, the stored keys are tried, most recently used
    // first (KeyRequired when none fits or none is stored); a key that finishes it is marked used.
    // Never throws.
    internal async System.Threading.Tasks.Task<FinishOutcome> FinishSaveAsync(string path, byte[]? key)
    {
        string primary;
        try
        {
            primary = SaveFinisher.PrimaryOf(path);
        }
        catch (System.Exception ex)
        {
            return SaveFinisher.Refused("NotFound", $"Finish save: '{path}' is not a usable path ({ex.Message}).");
        }
        string name = System.IO.Path.GetFileName(primary);
        await _openGate.WaitAsync();
        try
        {
            if (_savesInFlight > 0)
            {
                // A save swaps files of its own set, which may share a folder (or a name, after a
                // Save As) with this one: nothing is renamed while one is writing.
                return SaveFinisher.Refused("SaveInProgress",
                    $"Finish save refused: a save is writing to disk. Finish the save of {name} when it is done.");
            }
            if (_open.Any(o => string.Equals(SaveFinisher.PrimaryOf(o.Path), primary, System.StringComparison.OrdinalIgnoreCase)))
            {
                return SaveFinisher.Refused("ArchiveOpen",
                    $"Finish save refused: {name} is open in the workspace. Close it first, then finish the save.");
            }
            var stored = _keys.ByRecentUse().Select(k => k.Bytes).ToList();
            byte[]? usedKey = null;
            FinishOutcome outcome;
            try
            {
                outcome = await System.Threading.Tasks.Task.Run(() => SaveFinisher.Finish(primary, key, stored, out usedKey));
            }
            catch (System.Exception ex)
            {
                outcome = new FinishOutcome(false, $"Finish save of {name} failed: {ex.Message}", false, "Error",
                    System.Array.Empty<string>(), System.Array.Empty<string>(), ex.Message);
            }
            if (outcome.Finished && usedKey is { Length: > 0 } && _keys.FindByBytes(usedKey) is { } storedKey)
            {
                _keys.MarkUsed(storedKey);
            }
            StatusText.Text = outcome.Message;
            return outcome;
        }
        finally
        {
            _openGate.Release();
        }
    }

    // Offers to finish an interrupted save whose ".tmp" files an open found, then finishes it on
    // accept, asking for a keyfile when the set is encrypted and no stored key fits. Returns whether
    // the set was finished, and the keyfile picked for it (so the retried open can use it).
    private async System.Threading.Tasks.Task<(bool Finished, PickedKey? Key)> OfferFinishSaveAsync(
        string path, IReadOnlyList<string> files)
    {
        string name = System.IO.Path.GetFileName(path);
        string list = string.Join("\n", files.Take(8).Select(f => "  " + System.IO.Path.GetFileName(f)))
            + (files.Count > 8 ? $"\n  ... and {files.Count - 8} more" : "");
        bool accept = await ConfirmDialog.Ask(this, "Interrupted save",
            $"{name} did not open, and a save of it left these files:\n{list}\n\n" +
            "Finish the save? The set on disk is replaced only if it does not verify and these files do; " +
            "otherwise nothing is changed.", "Finish save");
        if (!accept)
        {
            StatusText.Text = $"Finish save cancelled: {name} was not opened.";
            return (false, null);
        }
        var outcome = await FinishSaveAsync(path, null);
        PickedKey? picked = null;
        while (outcome.Reason == "KeyRequired")
        {
            picked = await KeyPromptDialog.Ask(this, "Encrypted archive",
                $"{name} is encrypted. Choose its 32-byte keyfile to finish the save.");
            if (picked is null)
            {
                StatusText.Text = $"Finish save cancelled: {name} was not opened.";
                return (false, null);
            }
            outcome = await FinishSaveAsync(path, picked.Bytes);
            // Only KeyRequired asks again. Any other answer under the picked key is final and shown
            // as it is: CandidatesInvalid can mean that keyfile is not the set's, or that the .tmp
            // files really are not a whole set, and re-prompting could not tell the two apart.
        }
        if (picked is not null && outcome.Reason == "CandidatesInvalid")
        {
            StatusText.Text = $"{outcome.Message} If that keyfile is not this archive's, run File > Finish interrupted save... again with the right one.";
        }
        return (outcome.Finished, picked);
    }

    // File > Finish interrupted save...: pick any file of the set (the .hba, a part, or a .tmp),
    // finish it, and open the archive when that succeeds.
    private async void OnFinishSaveClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Finish interrupted save (pick the .hba, a part or a .tmp)",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("HBA archive or save leftovers") { Patterns = new[] { "*.hba", "*.tmp", "*.hbap*" } },
                FilePickerFileTypes.All,
            },
        });
        if (picked.Count == 0)
        {
            return;
        }
        string primary = SaveFinisher.PrimaryOf(picked[0].Path.LocalPath);
        if (PendingSaveFilesOf(primary) is not { } files)
        {
            StatusText.Text = $"No interrupted save files stand next to {System.IO.Path.GetFileName(primary)}: nothing to finish.";
            return;
        }
        var (finished, key) = await OfferFinishSaveAsync(primary, files);
        if (finished)
        {
            await OpenAfterFinishAsync(primary, key);
        }
    }

    // Opens a set that was just finished, keeping the finish result in the status bar ahead of the
    // open's own summary.
    private async System.Threading.Tasks.Task<bool> OpenAfterFinishAsync(string primary, PickedKey? key)
    {
        string finishText = StatusText.Text ?? "";
        var outcome = key is null
            ? await LoadArchiveAsync(primary)
            : await LoadArchiveAsync(primary, key.Bytes, key.Path);
        if (!outcome.Ok && key is null && _openFailure != OpenFailure.Other)
        {
            return await OpenWithKeyPromptAsync(primary); // a key problem: the usual prompt
        }
        StatusText.Text = $"{finishText} {outcome.Message}";
        return outcome.Ok;
    }
}
