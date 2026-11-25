# MCP guide: gotchas, arguments, paths, archives, modes (section 5)

Part of the HBA Workbench MCP agent guide; index: [hba-workbench-mcp.md](../hba-workbench-mcp.md).

## 5. Notes & gotchas (arguments, paths, archives, modes)

- **Local only.** The server binds `127.0.0.1` and requires the bearer token on every request. Nothing
  is sent off-machine.
- **Arguments are validated, not coerced.** A wrong-typed or out-of-range argument is `{ok:false,error}` naming it, e.g. `'w' must be an integer between 1 and 65535 (got -5).`, `'index' must be an integer (got the string "abc").`, `'limit' must be an integer of at least 0`. Ranges: frame `x`/`y` 0..65535, `w`/`h` 1..65535 (`update_frame` allows 0), pivots -32768..32767, `offset`/`limit` >= 0, `maxChars` >= 1, `speedMs` 5..60000; an `indices` array must hold only integers. A JSON `null` counts as not given.
- **New entry names are refused, not normalised.** `rename_entry` `newPath` and `add_file` `entryPath` must not be blank, contain `\` or `:` or control characters, start or end with `/`, have an empty folder (`a//b`), a `.` or `..` segment, or a name with leading or trailing whitespace, or ending in `.`, or a Windows device name (`CON`, `PRN`, `AUX`, `NUL`, `COM1-9`, `LPT1-9`, any case, also before an extension such as `aux.txt`), or an unpaired surrogate (spec sect. 6; `console`, `com10` and `a.b` are fine). `add_file` checks the name that will be **stored**: an image loses its extension, so `foo..png` is stored as `foo.` and is refused ("stored as ..."), as is `.png`. A path Hba.Core still refuses comes back as `ok:false` with its message and changes nothing; the error names the argument and the problem. A blank `path` / `oldPath` is refused up front by the tools that look an entry up.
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
- **Modes gate destructive tools.** Delete/save/extract need **Full**. In Observe they're hidden and
  refused.
- **Whiteouts have no content.** An entry of type `Whiteout` (a marker that hides its path in lower layers) is listed and described (`get_entry` adds a `note`), and `delete_entry` and `rename_entry` work on it. Every tool that needs a payload (`set_entry_text`, `replace_entry`, `extract_entry`, `get_frames`, and every frame/pivot tool including `center_pivot` and `distribute_pivots`) refuses it with `{ok:false, error:"'<path>' is a whiteout (it hides that path in lower layers) and has no content to <action>"}`; the action word varies by tool: `edit` (frame and pivot tools), `read frames from` (`get_frames`), `replace` (`replace_entry`), `extract` (`extract_entry`), `set as text` (`set_entry_text`). `extract_all` skips them. `select_entry` shows a placeholder in the viewer.
