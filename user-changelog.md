## Archives open and entries load without freezing the window

**Fixed**
- Reloading an archive no longer throws away changes made, or a save that ran, while the reload was still in progress; the reload is skipped and says why.
- Picking a frame of a sprite sheet that is still loading now selects that frame once the sheet appears.

**Changed**
- Opening an archive, including checking an encryption key, no longer freezes the window; the status bar shows what is opening.
- Large entries load in the background with a "Loading..." note, and clicking on to another entry cancels the one still loading.

Summary: The window stays responsive while archives open and entries load, and a reload can no longer undo work done while it ran. (2026-10-31)
