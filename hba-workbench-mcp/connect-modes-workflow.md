# MCP guide: connect, permission modes, workflow (sections 1, 2, 4)

Part of the HBA Workbench MCP agent guide; index: [hba-workbench-mcp.md](../hba-workbench-mcp.md).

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

## 2. Permission modes

| Mode | What's available |
|------|------------------|
| **Off** | Server stopped. |
| **Observe** | Read + navigate + screenshots (21 tools). No content changes, no disk writes. |
| **Full** | Everything, incl. edit/save/delete/extract, and the clipboard tools (55 tools). |

Mutation tools are **hidden and refused** in Observe (`tools/list` shows only what the current mode
allows; calling a higher-mode tool returns a JSON-RPC error). Check the mode with `ping` or
`get_state`.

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
