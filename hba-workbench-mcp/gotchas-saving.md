# MCP guide: gotchas, saving and process (section 5)

Part of the HBA Workbench MCP agent guide; index: [hba-workbench-mcp.md](../hba-workbench-mcp.md).

## 5. Notes & gotchas (saving and process)

- **Never kill the process — use `quit`.** Saves are atomic (write `<name>.hba.tmp`, flush to the
  device, swap over the original), so a kill can no longer tear the archive, but it CAN still lose
  unsaved in-memory edits and orphan the window. `quit` refuses while anything is unsaved or a save
  is in flight; window close is likewise blocked while a save is writing.
- **What "atomic" covers, exactly.** The guarantee is **per file** and against **process death**
  (kill/crash) — each final path holds the complete old or the complete new file. It is not a
  power-loss guarantee: contents are flushed, but the rename's directory entry is not. A **spanned**
  archive (`.hba` + `.hbap1…`) commits one file at a time, so a kill mid-sequence can leave a mixed
  set; that is *detected, never silently served* — every entry's content hash is verified on decode,
  so a stale part fails loudly, and a mixed set with differing part lengths is rejected at open.
- **Save replies on the wire.** Success: `{"ok":true,"message":"...","entries":N,"level":9,"recompressed":false,"files":[{path,bytes,sha256}...]}`
  (`level` and `recompressed` are always present on success, `false`/`9` included). Every failure is
  `{"ok":false,"error":"..."}` with `isError`: no archive open (`no archive open to save.`), busy
  (`save failed: A save of <name> is already writing to disk.` — nothing was started, the running save
  is untouched), a general write failure (`Save failed: <reason>`), or a refusal (below).
- **A refused save (corrupt entries) is not an interrupted save.** `save_archive` carries entries it
  does not re-encode, and Hba.Core checks each one first. If any do not decode or match their content
  hash, the save is refused **before touching anything**: reply
  `{"ok":false,"error":"Save refused: 2 corrupt entries - remove or replace them, then save.","corruptEntries":[{"path":"...","error":"..."}]}`
  (sorted by path). The file on disk is unchanged, no `.tmp` remains, the archive stays open and
  dirty. Recovery: `delete_entry` or `replace_entry` **every** listed path, then `save_archive` once.
  This is not the interrupted-save case, and nothing needs finishing. A save driven over MCP never opens
  the UI's corrupt-entries window; the list is in the reply.
- **Unreadable entries no longer crash the UI.** Selecting an entry whose payload cannot be read shows
  `Could not read <path>: <reason>` in the viewer and the status bar (the entry stays selected, so
  `delete_entry` / `replace_entry` still work). `select_entry` then replies `ok:false` with
  `current entry '<path>' could not be read: <reason>` (the entry is still selected). The frame tools
  (`select_frame`, `select_frames`, `add_frame`, `update_frame`, ...) give the same wording while that
  entry is current, instead of "select a spritesheet entry first." (which now means no sheet is loaded).
  To find all the bad entries over MCP, attempt the save: the refusal lists them all.
- **Compression level and saves.** A save is fast by default (unchanged entries are copied). To force a
  full rewrite at the current level, pass `recompress:true`; to see whether the next plain save will
  recompress anyway, compare `get_state` `archives[].baselineLevel` with `settings.compressionLevel`.
  `baselineLevel` is set to the current setting when an archive is opened or reloaded, and to the used
  level after each successful save. A level change by itself does not touch the file until a save.

- **No "save as".** `save_archive` writes back to the open file's path. To save under a new name, copy
  the file on disk first, then `open_archive` the copy and save.
