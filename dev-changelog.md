## Extract and screenshot tools create missing folders, and a closed Workbench is explained to agents

### Automation

**Fixed**
- `extract_entry`, `extract_frame`, `export_frames_json`, `extract_all` and `screenshot` create missing destination folders through the new `Integration/DestPath.cs` (`PrepareFile` / `PrepareDir`), and refuse an invalid, relative or folder-shaped (`...\`) destination with `{ok:false,error}`; refused calls create no folder (WB-0031).
- `ExtractFrameAsync` checks the frame index, pixel data and size before creating the folder, with `ExtractFrameCore`'s error texts (the checks are duplicated there; keep them in step).

**Changed**
- `extract_entry`'s schema descriptions mark `path` and `destFile` "Required", and its tool description says both are; the other destination tools say "Required" and that missing folders are created (WB-0031).
- The `ping` description and the guide say a refused connection (ECONNREFUSED) or "MCP server hba-workbench is not connected" means the Workbench is not running, and how to start it with `--mcp` (WB-0030).

**Added**
- `hba-workbench-mcp.md` gains a size-assessment line (split into index plus sidecars recommended, not done), a destination-path gotcha, a closed-Workbench gotcha, and the three conditionally required arguments the schema cannot express.

### Test

**Added**
- WB-0030/0031 pass over MCP on a Debug copy (port 4010): 7 of 7 checks verified (nested folder creation for all five tools, required-argument errors, relative and trailing-separator refusals with nothing created, an out-of-range `extract_frame` creating no folder, the `ping` description, and ECONNREFUSED after `quit`).

### Project

**Removed**
- The emptied pre-2026-10-20 scratch root `working/` (845 files, 182 folders, deleted by a generated literal-path script on the user's instruction) and its `.gitignore` line.

Summary: Automation makes the destination-writing MCP tools create their folders and documents the closed-Workbench case; Test verified it over MCP; Project removed the old scratch root. (2026-10-20)
