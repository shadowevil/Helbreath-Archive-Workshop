# HBA Workbench — MCP Agent Guide

*Assessed 2026-10-20 (24 KB): split into a lean index plus sidecars (connect, tools, gotchas, pivots) - recommended, not yet done. Agents come for one fact (a tool's args, one gotcha), not the whole picture: in the Helbreath transcripts 40 of 58 direct accesses were a targeted Read (offset) or Grep, 18 were whole reads, and the sections stand alone (a few "see §N" pointers, kept by preserving numbering).*

How an AI agent drives the **Helbreath Archive Workbench** (the Avalonia app that edits `.hba`
archives) through its built-in MCP server. The server lets you inspect and edit archives — browse
entries, edit spritesheet frames/pivots, drive the animation preview, and take screenshots — with no
mouse or keyboard.

---

## 1. Connect

The app hosts a **local-only MCP server** (loopback `127.0.0.1`, bearer-token gated — nothing leaves
the machine). The app must be **running** with integration **enabled**.

**Enable it** — in the app: `Tools ▸ Claude Code Integration ▸ Observe` (read-only) or `Full`
(read/write). The same menu has **Copy connect command**, **Copy .mcp.json config**, **Copy server
URL**, and **Copy bearer token**.

**Register with the agent** (once) — either:

```bash
claude mcp add --transport http hba-workbench http://127.0.0.1:4000/mcp \
  --header "Authorization: Bearer <TOKEN>"
```

or add to the project's `.mcp.json`:

```json
{
  "mcpServers": {
    "hba-workbench": {
      "type": "http",
      "url": "http://127.0.0.1:4000/mcp",
      "headers": { "Authorization": "Bearer <TOKEN>" }
    }
  }
}
```

Default port is `4000` (configurable); the token is per-install, stored next to the exe. Once
registered, the agent auto-connects whenever the app is up.

**Launch from the agent** — start the app with the server already on (and optionally open a file):

```bash
helbreath_archive_workbench.exe --mcp "path\to\file.hba"
```

The app is **single-instance**: if one is already running, a second launch **forwards the file to it**
and **prints the running instance's MCP URL + token** to stdout, so you can connect to the existing
window instead of spawning a duplicate.

**This install (Helbreath).** Already registered in Helbreath's repo-root `.mcp.json` as `hba-workbench`
(alongside the client bridge `helbreath-client`) with the real token, so nothing more to configure. On
this machine:
- Exe (its OWN repo, not Helbreath):
  `C:\Users\ShadowEvil\source\Helbreath-SDL\hba-workshop\src\Hba.Workbench\bin\publish\helbreath_archive_workbench.exe`
- Endpoint `http://127.0.0.1:4000/mcp`; port + token live in `bin/publish/settings.json`
  (`IntegrationPort` / `IntegrationToken`) and are re-printed on every `--mcp` launch.
- **The server only listens while the app is running, launched PROPERLY.** `settings.json` persists
  `IntegrationMode: Off`, so a `--mcp` launch (which forces integration on for that run) is required each
  time - unless you flip the mode to `Full` in the app's menu, which saves it. Close the app -> server
  gone -> the `hba-workbench` tools stop responding.
- Bring it up + capture the token non-interactively: launch once to open the window, then a 2nd `--mcp`
  launch with stdout redirected prints the `URL` + `Token` (single-instance forwarding).

**Loading into the agent.** Like all project `.mcp.json` servers, the `hba-workbench` (and
`helbreath-client`) tools load into the Claude Code toolset only at SESSION START - restart Claude Code
after registering, with the app(s) running. They do NOT appear in the desktop app's "Connectors"
settings pane (that pane is for remote/OAuth connectors); project MCP servers surface as tools instead.

---

## 2. Permission modes

| Mode | What's available |
|------|------------------|
| **Off** | Server stopped. |
| **Observe** | Read + navigate + screenshots (20 tools). No content changes, no disk writes. |
| **Full** | Everything, incl. edit/save/delete/extract (50 tools). |

Mutation tools are **hidden and refused** in Observe (`tools/list` shows only what the current mode
allows; calling a higher-mode tool returns a JSON-RPC error). Check the mode with `ping` or
`get_state`.

---

## 3. Tools

Results are **always JSON**, in exactly two shapes: success is `{ "ok": true, "message": ... }` (read
tools return their data instead — an object or array), and **every** failure is
`{ "ok": false, "error": string }` with the MCP `isError` flag set. Errors are never bare prose and
the reason is always in `error`, so one parser handles every tool and both paths. `screenshot`
returns image blocks unless you pass `destFile`.

### Observe — perceive & navigate
| Tool | Args | Purpose |
|------|------|---------|
| `ping` | — | Health + version + current mode. **A closed Workbench cannot answer:** nothing listens, so the client itself fails (`ECONNREFUSED`, or `MCP server "hba-workbench" is not connected`) before any Workbench code runs. Treat that as "not running" (an expected answer, not a fault) and start it with `--mcp` (§1). |
| `get_state` | — | **Primary "eyes":** open archives (path, dirty, count, `saving`, `baselineLevel`, `encrypted`, `keyId`), active archive, current entry, selected frame, open windows, settings. `archives[].baselineLevel` is the compression level that archive is assumed stored at (the setting when it was opened/reloaded, then each successful save's level): when it differs from `settings.compressionLevel`, the next save recompresses the whole archive. `archives[].encrypted` is `true` when the archive is encrypted (it is open, so the key passed the open check). `archives[].keyId` is the key-store id (`list_keys`) of the key that opened it; absent for a plain archive or once that key has been removed. |
| `list_entries` | `archive?`, `includeFrames?`, `prefix?`, `offset?`, `limit?` | Entries: path, type, sizes, flags, dimensions (no decode). **Without `archive` it lists EVERY open archive** and each entry carries an `archive` field (that archive's full path, the value to pass back as `archive`); with `archive` it lists that one, untagged. **Shape changes to know:** an unknown or ambiguous `archive` is now `{ok:false,error}` (it used to return `[]`), and the no-`archive` call now spans all open archives. `prefix` keeps one folder (`sprites` or `sprites/`, not `sprites2/`). With none of `prefix`/`offset`/`limit` the reply is the bare entry array; with any of them it is `{total, offset, count, entries}`, `total` being the match count after the prefix filter, so page until `offset+count >= total` (a 500k-entry archive is 85 MB in one reply, page it). Only the returned page is described. `includeFrames:true` also returns every sheet's **full frame table** — audits a whole archive's pivots in one call instead of a `get_frames` per sheet. |
| `get_entry` | `path`, `archive?`, `includeText?`, `offset?`, `maxChars?` | One entry's details; text for data/json; frame table for sheets. With `includeText`, `text` is at most `maxChars` (default 200000) UTF-16 characters from `offset` (default 0), plus `truncated` (text remains after the slice), `totalChars`, `textOffset` and, when truncated, `nextOffset`: read a long text by repeating with `offset = nextOffset` and concatenating (a slice never ends inside a surrogate pair). `maxChars` must be at least 1. A slice never starts or ends inside a surrogate pair (it widens or narrows to keep the pair whole), and `textOffset` reports where it really started. The old in-band `...(+N more chars)` marker is **gone**; `truncated` replaces it, so `text` is always an exact slice. |
| `get_frames` | `path?`, `archive?` | Frame table `[{index,x,y,w,h,pivotX,pivotY}]` (defaults to current sheet). A bad path returns `{ok:false,error}` + `isError`, never a bare null. |
| `screenshot` | `target?`, `destFile?` | PNG of `main` (default) / `animation` / `all` / a window-title substring. `destFile` **writes to disk** and returns `{ok,files:[{path,width,height}]}` instead of inline base64 — it is a disk write, so it needs **Full** mode, the path must be absolute and end in `.png`, and missing parent folders are created. |
| `open_archive` | `path`, `keyPath?` | Open a `.hba` from disk (this is how you open files). A refusal because an interrupted save left `.tmp` files adds `pendingSaveFiles: [paths]` to the `{ok:false,error}` reply; `finish_save` finishes it. Without `keyPath` an encrypted archive is tried against the instance's stored keys (`list_keys`); with `keyPath` (a 32-byte keyfile) only that key is tried, and it joins the store only if it opens the archive. It never prompts, and a refused open adds nothing to the workspace or the store. See the encrypted-archives gotcha below. |
| `list_keys` | — | The instance key store: `{keys:[{id,name,fingerprint,source,usedBy:[archive paths]}]}`. In memory only, starts empty in every instance. Key bytes are never returned. |
| `add_key` | `path`, `name?` | Add a 32-byte keyfile to the store without opening anything. Returns `{ok:true,added,message,key:{...}}`; `added:false` and the existing entry if those key bytes were already stored. Fails (`ok:false`) if the file is unreadable or not 32 bytes. |
| `close_archive` | `path`, `force?` | Close by full path or base name (refuses if unsaved, naming the remedy: `save_archive` first, or `force:true` to discard, which needs Full mode). Releases the archive's file handles, so the file can be renamed or deleted from outside afterwards. |
| `reload_archive` | `archive?`, `force?` | Re-open from disk, replacing the in-memory copy — the direct save-verification read (validates the trailer at open, and each entry's content hash as it decodes). Refuses if dirty unless `force` (Full only). The replaced copy's file handles are released, and `baselineLevel` is reset to the current `compressionLevel` setting. Gotcha: a reload is refused if the archive is closed, saving, or edited while the reload runs, and the error says which. |
| `quit` | `force?` | Graceful app exit — the ONLY sanctioned way to close the app (never taskkill). Refuses while a save is writing; refuses on unsaved changes unless `force` (Full only). Window closes ~0.4 s after the reply. |
| `select_entry` | `path`, `archive?` | Show an entry in the viewer (like clicking it). |
| `select_frame` | `index` | Select a frame of the current spritesheet. |
| `get_selection` | — | Frame indices currently multi-selected on the canvas. |
| `select_frames` | `indices` | Set the canvas multi-selection (programmatic Ctrl+click). |
| `set_theme` | `mode` | `System` / `Light` / `Dark`. |
| `set_backdrop` | `mode` | Viewer backdrop `Dark` / `Light` / `Grey`. |
| `view_animation` | `backdrop?`, `speedMs?`, `play?`, `guides?`, `onion?`, `trail?`, `referenceHeight?` | Open the animation preview for the current sheet. `onion` ghosts the previous frame (frame-to-frame change); **`trail`** composites *every* frame at its pivot at once (the whole motion path in one image); **`referenceHeight`** draws a character-scale reference — ground line at the anchor plus a head line that many sprite-px above it — so "does the last frame clear the head" is answerable at a glance. |
| `animation_control` | `action`, `frame?`, `speedMs?` | `play`/`pause`/`close`/`next`/`prev`/`first`/`last`/`goto`(+`frame`)/`guides_on`/`guides_off`/`onion_on`/`onion_off`/`trail_on`/`trail_off`. Stepping pauses playback and reports the current frame. |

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
| `extract_all` | `destDir`, `archive?` | Export the whole archive to a folder (`destDir` and any missing parents are created). The decode and file writes run **off the UI thread** (the app stays responsive; `get_state` answers during it), but the reply is still sent only when the extract finishes: a very large archive can exceed your client's tool timeout while the extract keeps running, so size your timeout to the entry count (file creation costs roughly 0.4-0.5 ms per file on a Windows disk with a virus scanner, measured). Refused while a save of that archive is writing. While it runs, that archive refuses (`ok:false`, `<name> is being extracted; retry when it finishes`) every save, `close_archive`, `reload_archive` and every entry or frame change (`set_entry_text`, `replace_entry`, `rename_entry`, `delete_entry`, `add_file`, `set_split`, the frame tools, `undo`/`redo`), and `quit` refuses even with `force`. Reads (`get_entry`, `list_entries`, `extract_entry`) still work. Entry paths that would land outside `destDir` (`..`, rooted, drive-qualified, UNC) abort the extract with `ok:false`. |
| `finish_save` | `path`, `keyPath?` | Finish an interrupted save from the `.tmp` files it left (see `open_archive`'s `pendingSaveFiles`). `path` is the primary or any file of the set. Refused while that archive is open. An encrypted set tries the stored keys, or `keyPath` (a 32-byte keyfile). Reply `{ok,message,finished,reason,swapped,removed,detail}`: `ok:true, finished:false` is a library refusal (`reason` e.g. `CurrentSetVerifies`, `NoTmp`); `ok:false` + `isError` means it could not run or errored (`reason` is then in the error reply). |
| `set_split` | `archive`, `partSizeMB` | Set an open archive's split policy: `partSizeMB` > 0 caps each saved file at that size (extra `.hbap` parts), `0` = a single file. Pending until `save_archive` (the archive goes dirty); the global default is untouched. Refused for a negative or sub-1 MB size, or one below the smallest workable part size for the archive (the error names it) — the action a "parts too small" save refusal asks for. |
| `set_setting` | `key`, `value` | `autoSave`(bool), `compressionLevel`(1-22), `extractImageFormat`(png/webp), `backdrop`. `compressionLevel` is the level for **new and changed** entries on save; changing it makes the next save of each open archive recompress the whole archive (compare `archives[].baselineLevel`). |

---

## 4. How to work (the loop)

1. **Perceive first.** Call `get_state` (and `get_frames` / `get_entry`) before acting — it gives exact
   numbers, so you rarely need a screenshot to know the state.
2. **Navigate, then act.** `open_archive` → `select_entry` → operate on the current entry. Frame tools
   act on the spritesheet currently on screen, so `select_entry` it first.
3. **Screenshot to confirm.** Use `screenshot` (including spawned windows like `animation`) to verify a
   visual result. Step frames one at a time with `animation_control goto`/`next` for precise inspection.
4. **Edit → save → verify.** Mutations only change memory + mark the archive dirty; call
   `save_archive` to persist. `get_state` shows `dirty` and `saving` per archive. The save result's
   per-file sha256 (re-read from disk after the atomic swap) is the cheap proof; `reload_archive`
   is the deep check (re-opens from disk, validating all hashes).

---

## 5. Notes & gotchas

- **Local only.** The server binds `127.0.0.1` and requires the bearer token on every request. Nothing
  is sent off-machine.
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
- **Encrypted archives and the key store.** Each Workbench instance has an in-memory **key store**
  (`list_keys`, `add_key`, `rename_key`, `remove_key`; the UI's Keys window is the same store). It starts
  empty, is never written to disk, and is gone when the instance quits. Key bytes never appear in any
  result: a key is identified by `id` (`k1`, `k2`, ..., never reused) and `fingerprint`.
  - `open_archive` **without** `keyPath` tries every stored key (most recently used first); the first
    that fits opens the archive. `open_archive` **with** `keyPath` tries only that key, and it joins the
    store only if it opens the archive. A key that fits nothing is never stored. Adding bytes already
    stored returns the existing entry.
  - `open_archive` never prompts (the keyfile dialog is UI-only). Two refusals, both
    `{"ok":false,"error":"..."}` with `isError`, and in both nothing is added to the workspace or the
    store (check `get_state` `archives[].encrypted` / `keyId` for what did open):
    - no key fits and the store is empty (or no `keyPath` given): `<name> is encrypted: a 32-byte keyfile is required to open it.`
    - the tried key(s) do not fit: `Wrong key for <name>: its <n> smallest encrypted entries all failed to decrypt.`
  - The wrong-key verdict is an interim check (the library has no key-check tag yet): the open reads the
    few smallest encrypted entries and refuses only if **all** of them fail. An archive with one damaged
    entry among readable ones still opens normally.
  - `remove_key` never breaks an open archive: it keeps its own copy of the key for saving and
    `reload_archive`. `reload_archive` uses that copy and does not add to the store.
- **Arguments are validated, not coerced.** A wrong-typed or out-of-range argument is `{ok:false,error}` naming it, e.g. `'w' must be an integer between 1 and 65535 (got -5).`, `'index' must be an integer (got the string "abc").`, `'limit' must be an integer of at least 0`. Ranges: frame `x`/`y` 0..65535, `w`/`h` 1..65535 (`update_frame` allows 0), pivots -32768..32767, `offset`/`limit` >= 0, `maxChars` >= 1, `speedMs` 5..60000; an `indices` array must hold only integers. A JSON `null` counts as not given.
- **New entry names are refused, not normalised.** `rename_entry` `newPath` and `add_file` `entryPath` must not be blank, contain `\` or `:` or control characters, start or end with `/`, have an empty folder (`a//b`), a `.` or `..` segment, or a name with leading or trailing whitespace; the error names the argument and the problem. A blank `path` / `oldPath` is refused up front by the tools that look an entry up.
- **Several archives open: name the archive.** Tools that take an entry `path` also take `archive` (full path or base name). Without it, a path that exists in exactly one open archive is used; a path in more than one is **refused** with `ok:false` naming the archives (never a guess); a path in none is the usual not-found. `archive` that matches no open archive is an error, and so is one that matches **several** (two open archives with the same base name): the error lists their full paths, so pass the full path. This holds for every tool that takes `archive`. `list_entries` without `archive` lists every open archive (tagged), not just the active one.
- **Destination paths: absolute, folders created.** Every tool that writes to a caller-named location
  (`screenshot destFile`, `extract_entry`, `extract_frame`, `export_frames_json` `destFile`,
  `extract_all` `destDir`) requires an **absolute, valid** path (otherwise `{ok:false,error}`: `'destFile'
  must be an absolute path (got '...')`) and **creates the missing parent folders** before writing, so no
  mkdir first. Tools that take required args declare them in the schema's `required` list; the
  conditional cases the schema cannot express are `import_frames_json` (pass `frames` **or**
  `sourceFilePath`), `animation_control` (`goto` needs `frame`) and `distribute_pivots` (`constant`
  needs `constantX`).
- **Workbench closed = client-side failure.** `ECONNREFUSED` or `MCP server "hba-workbench" is not
  connected` on any call, `ping` included, means the Workbench is not running (or integration is Off):
  nothing is listening, so no Workbench code ran and it cannot answer `running:false`. Launch it with
  `--mcp` (§1). Measured over the Helbreath transcripts: of the failed `ping` calls, all were one of
  these two messages.
- **JSON path escaping.** Tool args are JSON — pass paths with **forward slashes** (`C:/dir/x.hba`) or
  escaped backslashes. Archive-targeting tools also accept the **base name** (e.g. `"x.hba"`), which
  sidesteps path escaping entirely.
- **No "save as".** `save_archive` writes back to the open file's path. To save under a new name, copy
  the file on disk first, then `open_archive` the copy and save.
- **Modes gate destructive tools.** Delete/save/extract need **Full**. In Observe they're hidden and
  refused.
- **Frame edits target the current sheet.** They go through the live editor, so select the spritesheet
  first; the correct archive is marked dirty automatically.
- **Pivot convention (load-bearing).** A pivot is the **signed offset from the draw anchor to the
  frame's TOP-LEFT**, screen-Y down: the consumer blits at `dest = anchor + pivot`, so *above* the
  anchor is **negative**. For a multi-frame effect the pivots **are** the motion path — they are not
  cosmetic. Stated in the descriptions of `get_frames`, `update_frame`, `center_pivot`,
  `center_all_pivots` and `distribute_pivots`.
- **Pixel-perfect alignment.** The animation preview's **Guides** overlay (pixel grid + a crosshair
  through the pivot anchor) is the fast **visual** check — toggle it with `view_animation guides:true`
  or `animation_control guides_on`. For the **numeric ground truth**, measure the raw sprite pixels
  yourself (extract the sheet and analyse it): the preview auto-fits and integer-zooms, so screenshots
  are for spotting issues, not sub-pixel measurement.

---

## 6. Authoring an effect's pivots (`distribute_pivots`)

The core authoring operation for a multi-frame effect is *"make this animation travel smoothly from
here to there"*. `distribute_pivots` does it in one call.

**It interpolates a reference POINT on each frame, not the raw pivot.** That distinction is the whole
point: the pivot is the frame's *top-left* offset, and these sheets are tight crops of varying size,
so lerping the pivot directly makes a taller frame sit higher at the same intended position — exactly
the jitter you are removing. `anchor` picks which point rides the line: `centre`, `bottom` or `top`.

Per frame *i* of *n*:

    t       = i / (n - 1)                        # n == 1 -> t = 0
    refY    = fromY + (toY - fromY) * t
    pivotY  = round(refY - h * k)                # k = 0.5 centre | 1.0 bottom | 0.0 top

    horizontal "centre"   -> pivotX = -(w / 2) per frame
               "constant" -> pivotX = constantX for every frame (constantX required)
               "keep"     -> pivotX untouched
    fromX/toX, if given, drive pivotX the same way (referenced to the frame's centre column)
    and "horizontal" is ignored.

**Rounding:** `Math.Round` half-to-**even**, identical to `center_pivot`/`center_all_pivots`, so the
tools always agree. On an odd width the half-pixel tie goes to the **even** value, which means it
alternates rather than always rounding the same way: `w=21 -> -10`, `w=23 -> -12`, `w=25 -> -12`,
`w=45 -> -22`. Don't pre-compute a pivot table from a "round up" assumption — read the frame table
the call returns.

**A vortex rising from the caster's feet to above their head** (nominal body height 80px):

```json
{ "path": "sprites/effects/energy_ball_3", "anchor": "centre", "fromY": 2, "toY": -65, "horizontal": "centre" }
```

Frame 0's centre lands exactly on `+2` (the ground line) and frame 14's on `-65`, clearing an 80px
head; the centre rises in even ~4.8px steps. Verify it with
`view_animation { trail: true, referenceHeight: 80 }` — the trail composites the whole path into one
image and the reference draws the body the effect has to clear.

**A plume growing upward from a fixed base** rather than travelling:

```json
{ "anchor": "bottom", "fromY": 0, "toY": 0, "horizontal": "centre" }
```

Every frame's *bottom* edge is pinned to the anchor regardless of its height, so the art grows upward
off the ground instead of drifting.

**Auditing what still needs authoring:** `list_entries { includeFrames: true }` returns every sheet's
frame table in one call (~0.2s for a 150-sheet archive), so "which effects are still at 0,0" is a
single request plus a filter.
