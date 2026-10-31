## The main window's logic is moved into small tested classes

### UI

**Changed**
- Window-free logic moves out of the `MainWindow` partials into internal classes, with one-line forwarders where callers remain and no behaviour change: `ArchiveFingerprint` (the dirty-state hash), `KeyProbe` (encrypted-header check, auth-failure check, wrong-key probe and its pure `Classify`), `ArchiveTree` (tree build and refresh, lazy sheet frames, nullable `TreeIcons`), `SheetMath` (rectangle detection, frame crop and replace, pivot clamp) and `ArchiveOpener` (the off-thread open; `OpenAttempt` / `OpenFailure` become internal top-level types) (WB-0040, part 2).
- Section banners in `MainWindow.Viewer.cs`, `Tree.cs` and `Open.cs` now match their files' contents.

**Added**
- 59 unit tests in `src/Hba.Workbench.Tests` across `ArchiveFingerprintTests`, `KeyProbeTests`, `ArchiveTreeTests`, `SheetMathTests` and `ArchiveOpenerTests`, including a non-auth read failure that must not count as a wrong key, a wrong key failing the encrypted dictionary, and corrupt or truncated files reported rather than thrown (80 tests in all, passing).

### Automation

**Fixed**
- `hba-workbench-mcp.md` gives the Full tool count as 48 (was 46), matching the 48 registered tools; the Observe count of 20 re-measured (WB-0043).

### Test

**Added**
- Regression pass over MCP on the Debug build: tool counts (48 Full, 20 Observe), encrypted open messages and key-store selection, tree add/rename/delete/folder rename, auto-rectangle, frame extract/replace round trip, pivot clamping at 16 bits, dirty tracking through edit/undo/save/reload, close and quit all verified.

Summary: UI, Automation and Test: `MainWindow`'s window-free logic extracted into five unit-tested classes with no behaviour change, and the MCP guide's tool count corrected. (2026-10-31)
