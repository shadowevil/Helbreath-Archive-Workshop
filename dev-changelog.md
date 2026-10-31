## Archives open and entries load without freezing the window

### UI

**Fixed**
- A reload is dropped ("Reload of <name> dropped: ...") instead of being swapped in when its archive was closed or replaced, is being saved, was saved while the reload ran, or was edited while it ran (`OpenArchive.EditStamp` / `SaveStamp` plus the state hash, compared on the UI thread; WB-0037).
- Selecting a frame node of a sheet that is still loading selects that frame once the sheet appears, and a failure in that selection (`RunWhenShown`) no longer replaces the view with "Could not read".

**Added**
- `MainWindow.CurrentViewTask` completes, never faulting, when the latest `ShowEntry` view is on screen, including any frame selection that follows it, or when the view failed or was superseded.
- `internal sealed record LoadOutcome(bool Ok, string Message)` in `OpenArchive.cs`, carrying the exact final status text of one open.

**Changed**
- Opening an archive (header check, key attempts, wrong-key probe, fingerprint) runs off the UI thread; opens are serialized by a `SemaphoreSlim`, the status bar shows "Opening <name>..." meanwhile, and `LoadArchive` became `Task<LoadOutcome> LoadArchiveAsync(path, onlyKey, keySource, remember, OpenArchive? replacing = null)`.
- Selecting an entry whose payload is on disk decodes it (and builds the image bitmap or text) off the UI thread behind a "Loading..." placeholder; a newer selection drops the stale one and disposes its bitmap, and entries already in memory still build at once.
- The command-line open runs in the background and the startup keyfile prompt waits for it; a forwarded hand-off awaits the async open on its pipe thread.

### Automation

**Fixed**
- `open_archive` and `reload_archive` report the open's own result text (`LoadOutcome.Message`) instead of reading the status bar back, so a queued open can no longer overwrite the error.

**Changed**
- `open_archive`, `reload_archive`, `close_archive`, `select_entry`, `add_file`, `rename_entry`, `delete_entry`, `set_entry_text`, `replace_entry`, `undo`, `redo` and the entry-addressed frame tools return only once the open or the entry view is complete (`await LoadArchiveAsync` / `CurrentViewTask` via `OnUiAsync`); no tool names, arguments or result shapes changed.
- `reload_archive` passes the archive it replaces and is refused ("reload failed: Reload of <name> dropped: <reason>.") if that archive is closed, saving, saved or edited while the reload runs; `hba-workbench-mcp.md` notes it on the tool's row.

### Project

**Added**
- Tickets WB-0037 to WB-0040 from the external evaluation relayed on 2026-10-31 (off-thread open, lazy tree, test project, `MainWindow` split), and WB-0041 for the upstream `Entry.Raw` race, handed to hba-lib as HBA-0056.
- `.claude/metrics/adoption-remeasure-2026-10-27.txt`, the scheduled standards re-measure (sample too small to judge; re-run recommended 2026-12-08), and the closed ticket WB-0036.

Summary: UI and Automation: archive opening and entry decoding moved off the UI thread behind an async `LoadArchiveAsync` / `CurrentViewTask` contract, with reloads refused when the archive changed underneath them. (2026-10-31)
