# HBA Workbench — MCP Agent Guide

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
claude mcp add --transport http hba-workbench http://127.0.0.1:8787/mcp \
  --header "Authorization: Bearer <TOKEN>"
```

or add to the project's `.mcp.json`:

```json
{
  "mcpServers": {
    "hba-workbench": {
      "type": "http",
      "url": "http://127.0.0.1:8787/mcp",
      "headers": { "Authorization": "Bearer <TOKEN>" }
    }
  }
}
```

Default port is `8787` (configurable); the token is per-install, stored next to the exe. Once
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
  `C:\Users\ShadowEvil\source\repos4\hba-workshop\src\Hba.Workbench\bin\publish\helbreath_archive_workbench.exe`
- Endpoint `http://127.0.0.1:8787/mcp`; port + token live in `bin/publish/settings.json`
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
| **Observe** | Read + navigate + screenshots (16 tools). No content changes, no disk writes. |
| **Full** | Everything, incl. edit/save/delete/extract (41 tools). |

Mutation tools are **hidden and refused** in Observe (`tools/list` shows only what the current mode
allows; calling a higher-mode tool returns a JSON-RPC error). Check the mode with `ping` or
`get_state`.

---

## 3. Tools

Results are JSON: read tools return a JSON object/array; action tools return `{ "ok": bool, "message":
string }` (failures set the MCP `isError` flag); `screenshot` returns image blocks.

### Observe — perceive & navigate
| Tool | Args | Purpose |
|------|------|---------|
| `ping` | — | Health + version + current mode. |
| `get_state` | — | **Primary "eyes":** open archives (path, dirty, count), active archive, current entry, selected frame, open windows, settings. |
| `list_entries` | `archive?` | All entries: path, type, sizes, flags, dimensions (no decode). |
| `get_entry` | `path`, `includeText?` | One entry's details; text for data/json; frame table for sheets. |
| `get_frames` | `path?` | Frame table `[{index,x,y,w,h,pivotX,pivotY}]` (defaults to current sheet). |
| `screenshot` | `target?` | PNG of `main` (default) / `animation` / `all` / a window-title substring. |
| `open_archive` | `path`, `keyPath?` | Open a `.hba` from disk (this is how you open files). |
| `close_archive` | `path` | Close by full path or base name (refuses if unsaved). |
| `select_entry` | `path` | Show an entry in the viewer (like clicking it). |
| `select_frame` | `index` | Select a frame of the current spritesheet. |
| `get_selection` | — | Frame indices currently multi-selected on the canvas. |
| `select_frames` | `indices` | Set the canvas multi-selection (programmatic Ctrl+click). |
| `set_theme` | `mode` | `System` / `Light` / `Dark`. |
| `set_backdrop` | `mode` | Viewer backdrop `Dark` / `Light` / `Grey`. |
| `view_animation` | `backdrop?`, `speedMs?`, `play?`, `guides?`, `onion?` | Open the animation preview for the current sheet (`onion` ghosts the previous frame under the current one). |
| `animation_control` | `action`, `frame?`, `speedMs?` | `play`/`pause`/`close`/`next`/`prev`/`first`/`last`/`goto`(+`frame`)/`guides_on`/`guides_off`/`onion_on`/`onion_off`. Stepping pauses playback and reports the current frame. |

### Full — mutate content (marks the archive dirty; save is explicit)
| Tool | Args | Purpose |
|------|------|---------|
| `add_frame` | `x`,`y`,`w`,`h`,`pivotX?`,`pivotY?` | Add a frame to the current sheet. |
| `update_frame` | `index`,`x?`,`y?`,`w?`,`h?`,`pivotX?`,`pivotY?` | Change fields of a frame (omitted = unchanged). |
| `remove_frame` | `index` | Remove a frame. |
| `center_pivot` | `index?` | Snap a frame's pivot to its centre. |
| `center_all_pivots` | `path?` | Snap **every** frame's pivot to its centre (defaults to the current sheet). |
| `auto_rectangle` | `path?` | Auto-detect frame rectangles from the pixels (8-connected non-transparent groups, overlapping boxes merged); **additive** (skips pixels already inside a frame); promotes a plain image to a spritesheet. |
| `combine_frames` | `indices?`, `path?` | Merge 2+ frames into one bounding-box union (pivot reset to 0,0); omit `indices` to use the current selection. |
| `move_frame` | `index`, `to`, `path?` | Reorder a frame to a new index (move up/down = ±1, or any absolute position). |
| `extract_frame` | `index`, `destFile`, `format?`, `path?` | Export one frame's pixels to a PNG/WebP file. |
| `replace_frame` | `index`, `sourceFilePath`, `path?` | Replace one frame's pixels from an image (must match the frame's exact WxH). |
| `export_frames_json` | `destFile`, `path?` | Write the frame table (dims + all frames) to a JSON file. |
| `import_frames_json` | `sourceFilePath`, `path?` | Replace the whole frame table from a JSON file (bulk edit). |
| `delete_all_frames` | `path?` | Remove every frame rectangle (pixels kept). |
| `arrange_frames` | `tight?`,`columns?`,`spacing?`,`margin?`,`maxWidth?`,`maxHeight?`,`path?` | Compact the sheet: crop to frames and repack (shelf-pack or dynamic grid). |
| `undo` / `redo` | — | Step the current entry's per-entry edit history. |
| `set_entry_text` | `path`, `text` | Replace a data/json entry's text. |
| `add_file` | `entryPath`, `sourceFilePath`, `archive?` | Add a file from disk (overwrites existing path). |
| `replace_entry` | `path`, `sourceFilePath` | Replace content in place (images decode to RGBA + update dims). |
| `rename_entry` | `oldPath`, `newPath` | Rename/move an entry or a folder prefix. |
| `delete_entry` | `path` | Delete an entry or a whole folder prefix. |
| `save_archive` | `archive?` | Write to disk (the real, slow zstd save). |
| `extract_entry` | `path`, `destFile`, `format?` | Export one entry (images re-encoded png/webp; else raw). |
| `extract_all` | `destDir`, `archive?` | Export the whole archive to a folder. |
| `set_setting` | `key`, `value` | `autoSave`(bool), `compressionLevel`(1-22), `extractImageFormat`(png/webp), `backdrop`. |

---

## 4. How to work (the loop)

1. **Perceive first.** Call `get_state` (and `get_frames` / `get_entry`) before acting — it gives exact
   numbers, so you rarely need a screenshot to know the state.
2. **Navigate, then act.** `open_archive` → `select_entry` → operate on the current entry. Frame tools
   act on the spritesheet currently on screen, so `select_entry` it first.
3. **Screenshot to confirm.** Use `screenshot` (including spawned windows like `animation`) to verify a
   visual result. Step frames one at a time with `animation_control goto`/`next` for precise inspection.
4. **Edit → save.** Mutations only change memory + mark the archive dirty; call `save_archive` to
   persist. `get_state` shows `dirty` per archive.

---

## 5. Notes & gotchas

- **Local only.** The server binds `127.0.0.1` and requires the bearer token on every request. Nothing
  is sent off-machine.
- **JSON path escaping.** Tool args are JSON — pass paths with **forward slashes** (`C:/dir/x.hba`) or
  escaped backslashes. Archive-targeting tools also accept the **base name** (e.g. `"x.hba"`), which
  sidesteps path escaping entirely.
- **No "save as".** `save_archive` writes back to the open file's path. To save under a new name, copy
  the file on disk first, then `open_archive` the copy and save.
- **Modes gate destructive tools.** Delete/save/extract need **Full**. In Observe they're hidden and
  refused.
- **Frame edits target the current sheet.** They go through the live editor, so select the spritesheet
  first; the correct archive is marked dirty automatically.
- **Pixel-perfect alignment.** The animation preview's **Guides** overlay (pixel grid + a crosshair
  through the pivot anchor) is the fast **visual** check — toggle it with `view_animation guides:true`
  or `animation_control guides_on`. For the **numeric ground truth**, measure the raw sprite pixels
  yourself (extract the sheet and analyse it): the preview auto-fits and integer-zooms, so screenshots
  are for spotting issues, not sub-pixel measurement.
