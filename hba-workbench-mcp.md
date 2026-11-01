# HBA Workbench — MCP Agent Guide (index)

*Assessed 2026-10-31 (was 24 KB): split into this lean index plus sidecars in `hba-workbench-mcp/`. Agents come for one fact (a tool's args, one gotcha), not the whole picture; the sections stand alone, and the old section numbers (§1-§6) are kept inside the sidecars so "see §N" pointers still resolve.*

How an AI agent drives the **Helbreath Archive Workbench** (the Avalonia app that edits `.hba`
archives) through its built-in MCP server. The server lets you inspect and edit archives — browse
entries, edit spritesheet frames/pivots, drive the animation preview, and take screenshots — with no
mouse or keyboard.

Always true, without opening anything: the server is loopback-only (`127.0.0.1`, default port `4000`), every request needs the bearer token, and the app must be running with integration on. Every tool result is JSON; a failure is `{"ok":false,"error":...}` with `isError`.

## Contents (open the one file you need)

- `hba-workbench-mcp/connect-modes-workflow.md` - §1 connect/register/launch, §2 Observe vs Full modes, §4 the perceive-edit-save loop; read when connecting, launching, or unsure of the mode or the working order.
- `hba-workbench-mcp/tools-observe.md` - §3 result shapes and the Observe tool table (read, navigate, open/close/reload/quit, keys list/add, screenshot, animation, audio); read for the args of a read-only tool.
- `hba-workbench-mcp/tools-full.md` - §3 the Full tool table (frames, entries, save, extract, keys, split, settings); read for the args of a tool that edits, writes or deletes.
- `hba-workbench-mcp/gotchas-saving.md` - §5 never kill, atomic save scope, save replies, refused (corrupt-entry) saves, unreadable entries, compression level, no save-as; read before saving, quitting or recovering from a failed save.
- `hba-workbench-mcp/gotchas-keys.md` - §5 encrypted archives and the instance key store; read before opening an encrypted archive or touching keys.
- `hba-workbench-mcp/gotchas-args-and-paths.md` - §5 argument validation, entry-name rules, naming the archive when several are open, destination paths, closed-Workbench errors, JSON path escaping, mode gating; read when a call is refused or a path misbehaves.
- `hba-workbench-mcp/pivots-and-frames.md` - §5 frame-edit target, pivot convention, pixel alignment, and §6 authoring a motion path with `distribute_pivots`; read before editing frames or pivots.
