## Faster saves that copy unchanged entries, a recompress action, and damaged entries listed when a save is refused

### UI

**Fixed**
- An archive's file handles are released on close, reload, Close All and exit through `ReleaseArchive` (`MainWindow.axaml.cs`), now that Hba.Core's lazy `Archive` holds its files open and is `IDisposable` (WB-0014); a save in flight keeps them until it finishes.
- File > Close All now goes through `RemoveArchive` for each archive instead of clearing `_open`, so the active pointer, the on-screen entry and the undo stacks are detached.
- `ShowEntry` shows `Could not read <path>: <reason>` for an entry whose payload cannot be read instead of throwing.
- `ExtractFolder` and `ExtractEntry` report a read failure or a closed archive instead of throwing.
- `LoadArchive` disposes an archive that opened but failed before it was added.

**Added**
- `SaveArchiveAsync(OpenArchive owner, bool recompress = false, bool interactive = true)`, with `OpenArchive.BaselineLevel`, `LastSaveLevel`, `LastSaveRecompressed` and `LastSaveFailure`, and the records `CorruptEntry` and `SaveFailure` in `OpenArchive.cs` (the contract `MainWindow.Automation.cs` calls).
- "Recompress archive" in the Tools menu (`RecompressItem`) and on the archive root's context menu, which saves with `recompress: true` even when the archive is clean (WB-0018).
- `CorruptEntriesDialog` (non-modal, `CorruptEntriesList`, `GoToEntryButton`) and `RevealEntry` for a save refused with `Hba.Core.CorruptEntriesException` (WB-0017).

**Changed**
- A save passes `recompress` to `Archive.SaveSplit` and recompresses the whole archive when the Compression level differs from the level the archive was opened or last saved with; otherwise unchanged entries are copied (WB-0018).
- The Compression menu, its tooltip and the save status line say what the level applies to and when a save recompresses.
- The post-save `UnloadAll()` stays, with its comment corrected: it returns entries edited before the save to disk-backed.
- `SaveText` refreshes `ContentHash`.

### Automation

**Fixed**
- The busy-save reply of `save_archive` no longer depends on the status bar text.

**Added**
- `save_archive` takes `recompress` (boolean, default false), and its reply reports `level` and `recompressed`; matches the tool table in `hba-workbench-mcp.md`.
- A refused save returns `corruptEntries: [{path, error}]` as structured data beside `ok:false` (`ToolResult.ErrCorruptEntries`).
- `get_state` archives report `baselineLevel`.

**Changed**
- `IAutomationHost.SaveAsync(string? archivePath, bool recompress)` calls `SaveArchiveAsync(owner, recompress, interactive: false)`, so an MCP save never opens the corrupt-entries window.
- `save_archive` and `set_setting compressionLevel` descriptions explain the copy-unchanged default, and the `compressionLevel` reply notes when the next save will recompress.
- `hba-workbench-mcp.md` documents the new save replies, the refused-save recovery, `baselineLevel`, the unreadable-entry message, and that close and reload release file handles.

### Test

**Added**
- Verification pass over MCP on a Debug copy (port 4010): 23 checks verified, 1 failed (WB-0023), and 3 unverified because the Tools menu and the corrupt-entries dialog cannot be driven over MCP.
- Handles: an exclusive open fails while an archive is open and succeeds after `close_archive`, after reload then close, after `quit`, and after a save then close, with no `.tmp` left.
- Memory, private bytes: 138.8 MB idle, 140.1 MB after opening the 5-file 451 MB minimaps set, 217.6 MB after selecting one 17.5 MB sheet.
- Saves on the 22 MB `effects.hba`: plain 0.22 s against recompress 2.31 s; level 1 gives 26,650,391 bytes, level 9 gives 23,073,671 and level 19 gives 21,304,407.
- Edits: pivot, frame rectangle, text, add, rename, delete, `replace_frame` and `replace_entry` all survive save and reload; reply hashes match disk.
- Refused save on a damaged copy: `corruptEntries` names the entry, the file hash is unchanged, no window opens; delete then save recovers.
- Findings filed: WB-0022 (handler exceptions return bare prose), WB-0023 (the 1 MiB golden spanned set cannot be saved), WB-0024 (stale viewer text after delete and reload), WB-0025 (frame tools mislabel an unreadable sheet).

### Project

**Added**
- Tickets WB-0019 (the save's disk proof reads each file whole into memory), WB-0020 (a frame or metadata edit on an unreadable entry can exit the app) and WB-0021 (a pending split or compression change is not shown as unsaved), filed by `ui`.

**Changed**
- Built against hba-lib master d323be6 (`Hba.Core`: lazy open, `IDisposable` archive, copy-unchanged save, `CorruptEntriesException`); `dotnet build Workshop.sln -c Debug` gives 0 warnings, 0 errors.
- Both changelogs are back to one living entry per branch (`changelog_format.md`); the entries stacked on branches wb-03 to wb-08 are in `git log`.

Summary: UI and Automation adapt the Workbench to Hba.Core's lazy open and copy-unchanged save: handles are released, a recompress option is exposed in the menu and on `save_archive`, and a refused save lists its corrupt entries. (2026-09-30)
