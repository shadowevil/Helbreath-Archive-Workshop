## The main window's code is split into smaller files

### UI

**Changed**
- `MainWindow.axaml.cs` (3,954 lines) is split by concern into ten partial-class files - the 343-line core plus `MainWindow.History`, `Connect`, `Frames`, `Pivots`, `EntryOps`, `Viewer`, `Save`, `Open` and `Tree` (largest 652 lines) - moved verbatim by a script whose dry run asserted every line lands once with CRLF kept; no member the automation side calls moved or changed (WB-0040, part 1).

### Test

**Added**
- Regression pass over MCP on the split Debug build: open (plain, encrypted no/wrong/right key), select, edits, save verified three ways, reload, extract, frames JSON round trip, animation, theme, close and quit all passed; filed WB-0043 (the MCP guide's Full tool count says 46, `tools/list` returns 48).

Summary: UI only: `MainWindow` split into partial-class files with no behaviour change, line-conservation checked by review and regression-checked over MCP. (2026-10-31)
