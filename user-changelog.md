## Faster saves that copy unchanged entries, a recompress action, and damaged entries listed when a save is refused

**Fixed**
- Closing or reloading an archive now lets go of its files straight away, so other programs can use them.
- Close All no longer leaves the app pointing at an archive that was just closed.
- Selecting an entry that cannot be read shows a message instead of crashing the app.

**Added**
- Tools > Recompress archive rewrites the whole archive at the current compression level.
- If an archive has damaged entries, saving now lists them and lets you jump to each one to delete or replace it; the file on disk is left untouched.

**Changed**
- Saving is much faster on large archives, because only new and changed entries are compressed.
- Changing the compression level makes the next save recompress the whole archive.
- Opening a large archive uses far less memory.

Summary: Saves are faster and safer, large archives open with less memory, and a damaged archive now says which entries are the problem. (2026-09-30)
