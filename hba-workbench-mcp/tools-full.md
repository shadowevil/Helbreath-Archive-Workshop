# MCP guide: tools, Full (section 3)

Part of the HBA Workbench MCP agent guide; index: [hba-workbench-mcp.md](../hba-workbench-mcp.md).

Results are always JSON; the two result shapes are in [tools-observe.md](tools-observe.md).

### Full — mutate content (marks the archive dirty; save is explicit)
| Tool | Args | Purpose |
|------|------|---------|
| `rename_key` | `id`, `name` | Rename a key-store entry (a label only). `ok:false` for an unknown id or a blank name. |
| `remove_key` | `id` | Remove a key from the store. An open archive it opened keeps its own copy for saving (the message names such archives); `ok:false` for an unknown id. |
| `add_frame` | `x`,`y`,`w`,`h`,`pivotX?`,`pivotY?` | Add a frame to the current sheet. |
| `update_frame` | `index`,`x?`,`y?`,`w?`,`h?`,`pivotX?`,`pivotY?` | Change fields of a frame (omitted = unchanged). |
| `remove_frame` | `index` | Remove a frame. |
| `center_pivot` | `index?` | Snap a frame's pivot to its centre. |
| `center_all_pivots` | `path?`, `archive?` | Snap **every** frame's pivot to its centre (defaults to the current sheet). |
| `distribute_pivots` | `path?`, `anchor`, `fromY`, `toY`, `horizontal?`, `constantX?`, `fromX?`, `toX?`, `easing?`, `archive?` | **Author a whole animation's motion path in one call** — see §6. One undo step; returns the resulting frame table. |
| `auto_rectangle` | `path?`, `archive?` | Auto-detect frame rectangles from the pixels (8-connected non-transparent groups, overlapping boxes merged); **additive** (skips pixels already inside a frame); promotes a plain image to a spritesheet. |
| `combine_frames` | `indices?`, `path?`, `archive?` | Merge 2+ frames into one bounding-box union (pivot reset to 0,0); omit `indices` to use the current selection. |
| `move_frame` | `index`, `to`, `path?`, `archive?` | Reorder a frame to a new index (move up/down = ±1, or any absolute position). |
| `extract_frame` | `index`, `destFile`, `format?`, `path?`, `archive?` | Export one frame's pixels to a PNG/WebP file. `index` and `destFile` required; missing parent folders are created. |
| `replace_frame` | `index`, `sourceFilePath`, `path?`, `archive?` | Replace one frame's pixels from an image (must match the frame's exact WxH). |
| `export_frames_json` | `destFile`, `path?`, `archive?` | Write the frame table (dims + all frames, each with its `index`) to a JSON file — same frame shape as `get_frames`. Missing parent folders of `destFile` are created. |
| `import_frames_json` | `sourceFilePath?`, `frames?`, `path?`, `archive?` | Replace the whole frame table from a JSON file **or an inline `frames` array** (no temp file). An `index` field is ignored, so `get_frames` / `export_frames_json` output feeds straight back in. |
| `delete_all_frames` | `path?`, `archive?` | Remove every frame rectangle (pixels kept). |
| `arrange_frames` | `tight?`,`columns?`,`spacing?`,`margin?`,`maxWidth?`,`maxHeight?`,`path?`,`archive?` | Compact the sheet: crop to frames and repack (shelf-pack or dynamic grid). An entry that cannot be read is refused with `<path> could not be read: <reason>`. |
| `undo` / `redo` | — | Step the current entry's per-entry edit history. |
| `set_entry_text` | `path`, `text`, `archive?` | Replace a data/json entry's text. |
| `add_file` | `entryPath`, `sourceFilePath`, `archive?` | Add a file from disk (overwrites existing path). |
| `replace_entry` | `path`, `sourceFilePath`, `archive?` | Replace content in place (images decode to RGBA; the atlas size and the stored logical size are scaled together, as in the UI). |
| `rename_entry` | `oldPath`, `newPath`, `archive?` | Rename/move an entry or a folder prefix. |
| `delete_entry` | `path`, `archive?` | Delete an entry or a whole folder prefix. |
| `save_archive` | `archive?`, `recompress?` | Durable atomic write (tmp + flush + swap; a kill leaves the complete old or new file, never a torn one — see the scoping note in §5). Returns disk proof: the number of `entries` written plus each file's path, byte size, and sha256 **re-read from disk**, and `level` (the zstd level used) and `recompressed` (whether every entry was rewritten). Assert on `entries` to confirm an add/delete actually landed. Dirty clears only on success. By default unchanged entries are **copied as stored** and only new/changed ones are compressed, so a save of a big archive is fast; it recompresses **everything** when `settings.compressionLevel` differs from the archive's `baselineLevel`, or when `recompress:true` forces it. A refused save (corrupt entries) fails with `corruptEntries` — see §5. |
| `extract_entry` | `path`, `destFile`, `format?`, `archive?` | Export one entry (images re-encoded png/webp; else raw). **`path` and `destFile` are both required** (declared in the schema); missing parent folders of `destFile` are created. |
| `extract_all` | `destDir`, `archive?` | Export the whole archive to a folder (`destDir` and any missing parents are created). The decode and file writes run **off the UI thread** (the app stays responsive; `get_state` answers during it), but the reply is still sent only when the extract finishes: a very large archive can exceed your client's tool timeout while the extract keeps running, so size your timeout to the entry count (file creation costs roughly 0.4-0.5 ms per file on a Windows disk with a virus scanner, measured). Refused while a save of that archive is writing. While it runs, that archive refuses (`ok:false`, `<name> is being extracted; retry when it finishes`) every save, `close_archive`, `reload_archive` and every entry or frame change (`set_entry_text`, `replace_entry`, `rename_entry`, `delete_entry`, `add_file`, `set_split`, the frame tools, `undo`/`redo`), and `quit` refuses even with `force`. Reads (`get_entry`, `list_entries`, `extract_entry`) still work. Entry paths that would land outside `destDir` (`..`, rooted, drive-qualified, UNC) abort the extract with `ok:false`. Whiteout entries have no content: no file is written for them and the message ends `Skipped N whiteouts (no content).` |
| `finish_save` | `path`, `keyPath?` | Finish an interrupted save from the `.tmp` files it left (see `open_archive`'s `pendingSaveFiles`). `path` is the primary or any file of the set. Refused while that archive is open. An encrypted set tries the stored keys, or `keyPath` (a 32-byte keyfile). Reply `{ok,message,finished,reason,swapped,removed,detail}`: `ok:true, finished:false` is a library refusal (`reason` e.g. `CurrentSetVerifies`, `NoTmp`); `ok:false` + `isError` means it could not run or errored (`reason` is then in the error reply). |
| `set_split` | `archive`, `partSizeMB` | Set an open archive's split policy: `partSizeMB` > 0 caps each saved file at that size (extra `.hbap` parts), `0` = a single file. Pending until `save_archive` (the archive goes dirty); the global default is untouched. Refused for a negative or sub-1 MB size, or one below the smallest workable part size for the archive (the error names it) — the action a "parts too small" save refusal asks for. |
| `set_setting` | `key`, `value` | `autoSave`(bool), `compressionLevel`(1-22), `extractImageFormat`(png/webp), `backdrop`. `compressionLevel` is the level for **new and changed** entries on save; changing it makes the next save of each open archive recompress the whole archive (compare `archives[].baselineLevel`). |
