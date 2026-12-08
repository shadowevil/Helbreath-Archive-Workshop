## Copy to the clipboard, and frame data that travels with extracts and imports

### UI

**Added**
- `ClipboardImage.cs`: Win32 clipboard writer/reader. An image is written as a registered "PNG" plus CF_DIBV5 plus CF_DIB (bottom-up, straight alpha). Text is written as CF_UNICODETEXT plus CF_LOCALE, CF_TEXT and CF_OEMTEXT, so `CloseClipboard` synthesises nothing. A read prefers PNG, then CF_DIBV5, then CF_DIB, and each falls back when the one before fails to decode. Handles are freed only when `SetClipboardData` fails, `CloseClipboard` runs in a `finally`, and an `OpenClipboard` contention retry gives up after about 250 ms (WB-0064, WB-0067).
- Own-write tracking: `GetClipboardSequenceNumber` is read as the last call before `CloseClipboard`. `ClipboardContent.FromWorkbench` is true only while it still matches, and `TextSha256`/`TextLength` are filled only then (WB-0064, review M1/N1/N2, WB-0067).
- Entry menu "Copy" (bitmap for images and sheets, text for text entries; `ClipboardText.MayBeText` decides from the path and size alone and never reads the payload), "Copy frame" in the single-frame menu (tree and canvas), and an explicit "Copy frame data" (JSON) under All frames. Ctrl+C copies the selected entry or frame and never takes the key from a TextBox, TextEditor or TextArea (WB-0064).
- `FrameData.cs` (window-free): `FramesSidecarPath` (`<dest minus ext>.frames.json`), `ParseFramesJson`, `CountFramesOutOfBounds`/`OutOfBoundsNote`. `WriteFramesSidecar` is thread-safe for extract_all, and `AttachFrames` is in-memory only (WB-0064).
- Extract asks "Also export frame data?" (`ConfirmDialog.YesNo`) for a framed entry extracted as an image. Extract All / Extract Folder ask once, write a sidecar beside each framed image, and skip and count any sidecar that would overwrite another extracted file (WB-0064).
- "Add File with frame data..." and "Replace with frame data...": the image picker, then the JSON picker. The JSON is parsed and the image decoded before anything changes, and a framed replace is one undo step (WB-0064).

**Changed**
- `ImportFramesJsonCore` uses `ParseFramesJson` plus `AttachFrames`, and all frame imports report frames that lie outside the image (they are not refused) (WB-0064).

### Automation

**Added**
- Full-mode tools `copy_entry`, `copy_frame` (`index` omitted means the selected frame), `copy_frames_json` and `get_clipboard`. `get_clipboard` returns text, `textLength` and `textSha256` only for the Workbench's own copy. Foreign text is just `textWithheld:true`, with the other fields absent, and a busy clipboard gives `{ok:false,error}` (WB-0065, WB-0066, WB-0068).
- `framesJson` on `extract_entry` and `extract_all` (`ArchiveExtractor` counts sidecars and skips colliding ones), and `framesJsonFile` on `add_file` and `replace_entry` (parsed before any change; out-of-bounds note) (WB-0065).

**Fixed**
- `replace_entry` pushes one undo step like the UI's Replace. A framed replace refreshes the tree and the animation window. A failure after the push restores the entry from that snapshot (WB-0066).
- The copy tools are not refused during `extract_all`, since they only read (review L5).

### Test

**Added**
- Verified over MCP on port 4010:
  - Image copies match `extract_frame`/`extract_entry` pixel hashes exactly, and own text is recognised after the WB-0067 fix (3/3).
  - Foreign text is withheld.
  - Framed `add_file`/`replace_entry` work, with one-step undo, refusals for bad JSON, and no undo step left by a refused call.
  - Sidecars are byte-identical to `export_frames_json`, and extract_all counts them.
  - The out-of-bounds note appears.
  - The four tools are hidden and refused in Observe.
- 355 unit tests (`FrameDataTests`, `ClipboardImageTests`, `ClipboardTextTests`, `ClipboardFramesTests`).
- Unverified, because they need mouse or keyboard input: the context menus, Ctrl+C, the Yes/No prompt and the pickers.

Summary: UI, Automation and Test: copy entries, frames and frame data to the clipboard. Extract optionally writes frame-data sidecars, and Add File / Replace can explicitly take a frame-data file. (2026-12-08)

## Archives with whiteout entries open, show and save cleanly

### UI

**Added**
- `Whiteouts.Is` / `Whiteouts.Refuse(entry, action)`: the shared guard and refusal text for hba-lib `EntryType.Whiteout` (bc2d251); `TreeNode.IsWhiteout` dims and strikes the tree row (WB-0063).

**Changed**
- The viewer shows a whiteout as a "Whiteout: hides <path> in lower layers" placeholder, never a read error (`CurrentEntryReadError` stays null); Extract and Replace refuse it and are hidden in its menu (WB-0063).
- Extract Folder / Extract All skip whiteouts and report how many. Rename (Hba.Core `Move` only repaths), delete and Add File over a whiteout's path stay allowed (WB-0063).
- Audited: the dirty fingerprint hashes path, type and `ContentHash` (no `Raw`), and the key probe, open, status and save code read sizes only; every save path is serialised through `SaveArchiveAsync`'s `Saving` guard, `finish_save` through `_savesInFlight` (WB-0063).

### Automation

**Added**
- `list_entries` / `get_entry` report `type: "Whiteout"`; `get_entry` adds a `note` and returns no text, frames or audio (WB-0063).
- `extract_all` skips whiteouts (`ArchiveExtractor` `SkippedWhiteouts`) and says "Skipped N whiteouts (no content)." (WB-0063).

**Changed**
- `get_frames`, the frame and pivot tools (`center_pivot`, `distribute_pivots` included), `set_entry_text`, `replace_entry` and `extract_entry` refuse a whiteout with `{ok:false, error}` naming it (WB-0063).

### Test

**Added**
- WB-0063 verified over MCP on an hbacs-built archive with three whiteouts: listing, viewing, every refusal, extract skip, rename/delete/add-over, and save and reopen. 296 unit tests (`WhiteoutTests`, `WhiteoutAutomationTests`).

Summary: UI, Automation and Test: hba-lib whiteout entries are shown, refused for content edits and skipped by extracts, with no path that reads their missing content. (2026-11-25)

## Sound files of every common type play in the Workbench

### UI

**Added**
- `AudioFormats.cs`: `AudioProbe.Detect` recognises audio by content (RIFF/WAVE fmt tag, OggS Vorbis/OpusHead, ID3/MPEG sync, fLaC, ISO BMFF `ftyp` with a `soun` track, ASF, ADTS) and never throws; `AudioInfo`, `AudioStatus`, `MetaFor` (WAV frame count = data bytes / block align; Vorbis = last granule of the first stream) (WB-0060).
- `AudioDecoders.cs`: WaveFileReader (+ ACM conversion for float, ADPCM, mu-law), Mp3FileReader, VorbisWaveReader, Concentus Opus (`OpusWaveStream`), and `StreamMediaFoundationReader` for FLAC, AAC/M4A/MP4 and WMA, each behind `LockedWaveStream` so a seek never races the playback thread; an undecodable format refuses with "cannot play <format>: <reason>" (WB-0060).
- The viewer opens the player for an Audio entry and for a Data entry that is audio by content, detected off the UI thread; the player opens its decoder off the UI thread and reports `opening` until ready (Play pressed meanwhile is queued) (WB-0060).
- `MainWindow.AudioControl` (play / pause / stop / seek / state on the current entry's player) (WB-0060).

**Changed**
- Add File (UI and MCP) stores WAV PCM and Ogg Vorbis as `EntryType.Audio` with `AudioMeta` read from the header; other audio stays Data and keeps its extension (WB-0060).
- Unknown Hba.Core codec ids are named `codec <n>` instead of being decoded as Vorbis (WB-0060).

**Fixed**
- Review-found before release: a crafted MP4 with a 64-bit box size hung detection, and an empty `mdhd` box threw; detection is now bounded and total, fuzz-tested on truncated, extended, mutated and random input through the non-swallowing core (WB-0060).

### Automation

**Added**
- `audio_control` (Observe): `action` play|pause|stop|seek(+`positionSec`)|state, returning `audio:{path, format, sampleRate, channels, durationSec, positionSec, state, error}`; states opening|playing|paused|stopped; failures are `{ok:false, error}`, except `state` on an undecodable entry, which answers `ok:true` with `audio.error`; `seek` on a stopped player leaves it `paused`; 21 Observe / 51 tools (WB-0060, WB-0062).
- `get_entry` reports `audio:{format, sampleRate, channels, durationSec, storedAs}` for Audio entries (from `AudioMeta`, no payload load) and for Data entries with an audio-plausible extension (probed, then unloaded unless already in memory or current) (WB-0060).

### Test

**Added**
- WB-0060 verified over MCP on generated samples: wav pcm/float/mu-law, ogg vorbis/opus, mp3, m4a, wma and flac each play, advance, seek, pause and stop; WAV PCM and Vorbis stay Audio across save and reload; refusals and the crafted MP4 behave; no dirty flag or undo from playback. 286 unit tests.

### Project

**Added**
- Concentus 2.2.2 and Concentus.Oggfile 1.0.7 (Opus decoding); `.claude/hooks/log/` gitignored (global hooks' hit logs). Upstream ask WB-0061 (hba-lib HBA-0070): codec ids for MP3, AAC, FLAC, Opus and non-PCM WAV.

Summary: UI, Automation, Test and Project: the audio player recognises and plays every common audio type, Add File stores WAV and Vorbis as audio, and `audio_control` drives it over MCP. (2026-11-01)

## The ticket backlog is cleared: safer edits and saves, large archives, and stricter tools

### UI

**Fixed**
- An edit or undo on an entry that cannot be read no longer throws out of a handler; undo snapshots of an entry not in memory keep metadata only, pixel-changing edits keep the payload they read (`EntrySnapshot`, `PushUndoFor(..., payload)`), and redo after a save keeps a pixel change (`TakeForStep`) (WB-0020).
- Deleting the current entry, or reloading or closing its archive, clears the viewer and the current entry (WB-0024).
- Arrange and Replace entry scale a sheet's or image's logical size per axis with its atlas (`LogicalSize`) (WB-0026).
- A too-small spanned part size is refused naming the smallest workable size, via Hba.Core's `PartSizeTooSmallException` / `MinPartSizeBytes` (`SplitLimit`) (WB-0023, WB-0050).
- A save no longer rebuilds the explorer tree, the dirty fingerprint streams with no per-entry garbage (byte-identical digest), and the tree finds folders by path (WB-0048).
- Arrange refuses to apply if the sheet's pixels or frames changed, or its archive closed, while the dialog was open; a canvas drag stops once an extract starts.
- Changing the part size with splitting off no longer marks an archive unsaved; finishing a save refuses while a save is writing, and a wrong picked keyfile no longer re-prompts forever.
- Add File checks the path the archive will store (after an image's extension is dropped) before anything is removed, so `foo..png` is refused up front and an existing entry is never lost; Rename and Add File show Hba.Core's `invalid entry path` refusal text (WB-0056).

**Added**
- `MainWindow.CurrentEntryReadError` (WB-0025), `ApplySplitPolicy(OpenArchive, SplitConfig)`, and `OpenArchive.Extracting` with `ExtractingChanged`: saves, edits, undo/redo, close, Close All and re-open of an archive being extracted are refused, and its text entry is read-only until the extract ends.
- Finishing an interrupted save: an open that fails beside `.tmp` files reports them (`LoadOutcome.PendingSaveFiles`) and offers to finish; File > Finish interrupted save...; `FinishSaveAsync` / `FinishOutcome` over `SaveFinisher` (WB-0015).
- Replace entry is undoable.

**Changed**
- The open path uses Hba.Core's `PeekHeader` and `VerifyKey` / `WrongKeyException` instead of the hand-written header read and wrong-key probe, messages unchanged (WB-0042).
- The save's disk proof hashes each file as a stream (`DiskProof`): constant memory, files over 2 GB proven (WB-0019, WB-0045).
- A split-policy change counts as unsaved until a save applies it; a compression-level change marks nothing and says when it applies (WB-0021).
- Rename, Add File and New Folder refuse invalid entry names with the MCP tools' message (`EntryPathRules.CheckNewName`) (WB-0053).

### Automation

**Fixed**
- A thrown handler returns `{"ok":false,"error"}` JSON, not bare prose (WB-0022); `screenshot` runs its checks before capturing (WB-0033).
- Frame tools and `select_entry` on an unreadable entry say `current entry '<path>' could not be read: <reason>` (WB-0025).
- `replace_entry` scales logical size and `arrange_frames` refuses an unreadable sheet (WB-0051).
- Tool arguments are parsed in one place (`ToolArgs`) and refuse wrong types or ranges naming the argument; `rename_entry` / `add_file` refuse blank or invalid new names (`EntryPathRules`) (WB-0053, WB-0054).
- `EntryPathRules.CheckNewName` matches Hba.Core's entry-path rules (HBA-0065): it also refuses a segment ending in `.`, Windows device names (CON, PRN, AUX, NUL, COM1-9, LPT1-9, with or without an extension) and unpaired surrogates; control characters are exactly U+0000-U+001F and U+007F; leading/trailing whitespace stays a deliberate extra refusal. A two-way parity test runs it against Hba.Core (WB-0056).
- `add_file` checks the stored name and names it when it differs; `add_file` and `rename_entry` return `ok:false` with Hba.Core's message if it still refuses; `rename_entry` reports `ok:false` only for a failed move (WB-0056).

**Added**
- `archive?` on every entry-path tool; a path held by several open archives, or an archive name matching several, is refused naming them (WB-0049).
- `list_entries` `prefix`, `offset`, `limit` with `{total, offset, count, entries}`, and all open archives tagged when `archive` is omitted (WB-0048, WB-0049).
- `get_entry` `offset` / `maxChars` with `truncated`, `totalChars`, `textOffset`, `nextOffset`, surrogate-safe (WB-0047).
- `finish_save`, `set_split` and `close_archive force:true`; `open_archive` failures carry `pendingSaveFiles` (WB-0015, WB-0051); 50 tools (20 Observe, 30 Full).

**Changed**
- `extract_all` runs off the UI thread with parallel writers, creates each folder once, refuses entry paths that leave the destination (rooted, UNC, drive, colon, `..`), and guards the archive while it runs (WB-0046).
- `get_entry` no longer appends the `...(+N more chars)` marker; `list_entries` returns `ok:false` for an unknown archive.
- The MCP agent guide `hba-workbench-mcp.md` is a lean index with sidecars in `hba-workbench-mcp/` (connect/modes/workflow, Observe tools, Full tools, gotchas by theme, frames and pivots); content moved verbatim, sect. numbering kept, and the automation/review briefs and ownership tables point at the sidecars.

### Test

**Added**
- Performance pass (WB-0044): no failure up to 500,000 entries in one archive or 100,000 across 100 open archives; the ~25,000-entry goal across all open archives is met; findings filed as WB-0045 to WB-0049.
- Verification over MCP of every ticket in this set; 244 unit tests in `src/Hba.Workbench.Tests`.
- WB-0056 open scan: 69 `.hba` files under Helbreath-SDL; the 38 openable without a key all open under the new path rules, 31 encrypted ones unverified (no key).

### Project

**Added**
- WB-0009 staged and reviewed (linear tokenizer for the global write guard); install awaits the user's approval. Upstream asks WB-0050 (hba-lib HBA-0062/0063, delivered) and WB-0052 (HBA-0064, open).

Summary: UI, Automation, Test and Project: the open ticket catalog worked through - safer undo and saves, interrupted-save recovery, large-archive performance and memory, multi-archive addressing, and validated MCP arguments - building against hba-lib's VerifyKey, PeekHeader and part-size APIs. (2026-10-31)
