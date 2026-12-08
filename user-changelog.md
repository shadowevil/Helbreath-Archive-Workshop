## Copy to the clipboard, and frame data that travels with extracts and imports

**Fixed**
- Replacing an entry through automation can now be undone, like Replace in the menu.

**Added**
- Copy an image, a spritesheet or a text entry to the clipboard from its menu or with Ctrl+C, and paste it straight into an image editor or chat.
- Copy a single frame from the frame menu or with Ctrl+C on the selected frame.
- A separate "Copy frame data" item copies a sheet's frame table as text.
- Extracting a sheet with frames offers to save its frame data next to the image. Extract All and Extract Folder ask once for the whole run.
- "Add File with frame data..." and "Replace with frame data..." let you choose a frame-data file to go with the image. A bad file changes nothing.

**Changed**
- Importing frame data warns when frames fall outside the image.

Summary: Images, frames and frame data can be copied to the clipboard, and frame data can be exported and imported alongside images when you choose to. (2026-12-08)

## Archives with whiteout entries open, show and save cleanly

**Added**
- Archives containing whiteouts (entries that hide a path in lower layers) open and save cleanly.
- A whiteout appears dimmed and struck through in the explorer, and selecting it explains what it hides.

**Changed**
- Whiteouts cannot be replaced, extracted or edited, and say why; they can still be renamed or deleted, and adding a file at a whiteout's path replaces it. Extract All skips whiteouts and says how many.

Summary: The Workbench understands hba-lib's whiteout entries: it shows them, refuses edits that need content, and skips them when extracting. (2026-11-25)

## Sound files of every common type play in the Workbench

**Added**
- The audio player plays WAV, MP3, Ogg Vorbis, Ogg Opus, FLAC, M4A/AAC and WMA, recognised from the file itself, including sounds stored as plain data. A format it cannot play says why.
- Add File stores WAV and Ogg Vorbis sounds as audio entries, with their sample rate and channels.

**Fixed**
- A damaged or crafted sound file can no longer freeze or close the Workbench.

Summary: Sound files of every common type now play in the Workbench, and agents can play, pause, seek and inspect them over MCP. (2026-11-01)

## The ticket backlog is cleared: safer edits and saves, large archives, and stricter tools

**Fixed**
- Editing or undoing on an entry that cannot be read no longer risks closing the app, and undo and redo keep image changes across a save.
- Deleting the entry on screen, or reloading or closing its archive, clears the viewer.
- Arranging or replacing a sprite sheet keeps its logical size in proportion.
- A split archive whose part size is too small now says the smallest size that works.
- Saving very large archives is faster and uses far less memory.

**Added**
- When an interrupted save left temporary files behind, the Workbench offers to finish it, and File > Finish interrupted save... does it by hand.
- Replace entry can be undone.

**Changed**
- Changing how an archive is split counts as an unsaved change; changing the compression level says it applies at the next save.
- Extracting a whole archive no longer freezes the window, and the archive is protected from changes while it runs.
- Rename, Add File and New Folder refuse invalid names instead of trimming or ignoring them, including names Windows reserves (such as CON or aux.txt) and names ending in a dot; Add File checks the name as it will be stored, so replacing an entry never loses it.

Summary: Every open ticket was worked through: edits, undo and saves are safer, interrupted saves can be finished, and large archives and many open archives perform well. (2026-10-31)
