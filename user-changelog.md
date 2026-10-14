## Encrypted archives ask for their key, refuse a wrong one, and keep loaded keys in a per-window key store

**Fixed**
- Opening an encrypted archive with the wrong key is now refused, instead of opening an archive whose entries all fail to read.
- Selecting an entry that cannot be read no longer crashes the app.

**Added**
- Opening an encrypted archive asks for its keyfile when none of the loaded keys fits, and asks again if the chosen key is wrong.
- A Keys window lists the keys loaded in this window by name and fingerprint, shows which archives use each one, and lets you add, rename and remove keys.
- Encrypted archives are marked as encrypted in the file tree, the title bar and the status bar.

**Changed**
- Loaded keys are kept for the life of the window and tried automatically, so an archive whose key is already loaded opens without asking; keys are never saved to disk.

Summary: Encrypted archives are now clearly marked, ask for their key, refuse the wrong one, and remember keys until the window closes. (2026-10-14)
