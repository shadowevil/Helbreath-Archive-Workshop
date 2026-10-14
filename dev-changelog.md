## Encrypted archives ask for their key, refuse a wrong one, and keep loaded keys in a per-window key store

### UI

**Fixed**
- A wrong 32-byte key no longer opens an encrypted archive whose every entry then fails to read: `LoadArchive` probes the 3 smallest encrypted entries (`OnDiskFlags & Format.EntryFlagEncrypted`) and refuses with `Wrong key for {name}: its {n} smallest encrypted entries all failed to decrypt.` only when all fail, so one damaged entry still opens (WB-0028).

**Added**
- `KeyStore` / `StoredKey` (`KeyStore.cs`): an in-memory, per-instance key store with ids `k1`, `k2`, ... (never reused), names, a 16-hex SHA-256 fingerprint, source path and most-recent-use order; nothing about keys is written to disk (WB-0029).
- `LoadArchive(string path, byte[]? onlyKey = null, string? keySource = null, bool remember = true)` tries the stored keys most recent first, or only `onlyKey`, which joins the store only once it opens the archive; `OpenArchive.KeyId` records the store id that opened it.
- `KeyPromptDialog` asks for a keyfile when no stored key fits (`OpenWithKeyPromptAsync`), on File > Open, a command-line launch and a forwarded hand-off, and re-asks on a wrong key; Cancel opens nothing.
- `KeysWindow` (menu "Keys...", replacing "Load Key..."): lists name, fingerprint, source and used-by, with Add keyfile, Rename and Remove; removing a key in use leaves the archive its own copy for saving.
- An encrypted archive with no key is detected from its header (`HeaderSaysEncrypted`) and refused with `{name} is encrypted: a 32-byte keyfile is required to open it.`
- Encrypted archives are marked `[encrypted]` on the tree root, in `TitleArchive` and in `StatusRight`.

**Removed**
- The single staged key `MainWindow._key` and `OnKeyClick`.

### Automation

**Added**
- `list_keys` and `add_key` (Observe), `rename_key` and `remove_key` (Full), with `KeyInfo(Id, Name, Fingerprint, Source, UsedBy)` and `KeyResult`, over `IAutomationHost.ListKeysAsync`, `AddKeyAsync`, `RenameKeyAsync` and `RemoveKeyAsync`; key bytes never cross MCP.
- `get_state` `archives[]` reports `encrypted` and `keyId` (`ArchiveInfo.Encrypted`, `ArchiveInfo.KeyId`).

**Changed**
- `open_archive` without `keyPath` tries the stored keys; with `keyPath` only that key is tried and it joins the store only if it opens the archive; it never prompts, and a missing or wrong key is `ok:false` with ui's `LoadArchive` texts.
- `reload_archive` reopens with the archive's own key (`LoadArchive(owner.Path, owner.Key, null, remember: false)`) and adds nothing to the store.
- `hba-workbench-mcp.md` documents the key store, the four tools, `encrypted`, `keyId` and the two refusal texts.

### Test

**Added**
- WB-0027/WB-0028 pass over MCP on a Debug copy (port 4010): no key, wrong key, right key, no wrong key left behind, a one-entry-damaged copy opening with the viewer reporting `Could not read ...` while the app stays up, and reload; 6 of 6 verified.
- WB-0029 pass: 14 of 15 checks verified, covering store add, duplicate, rename, remove, open from the store without a prompt, wrong-key-only store refused, reload not re-adding a removed key, Observe-mode gating, an empty store after restart, no key bytes in 48 responses or in the app folder, and the title/status markers; the Keys window is unverified because MCP cannot open it.

### Project

**Fixed**
- Republished `src/Hba.Workbench/bin/publish` from master: the user's copy dated 2026-08-01 lacked the 2026-09-30 `ShowEntry` read-failure catch and crashed on an unreadable encrypted entry (WB-0027).

**Added**
- Upstream asks filed by hba-lib: HBA-0054 (a key-check tag and a distinct wrong-key exception) and HBA-0055 (a header peek for encryption); the probe and header read here are interim until they land.

Summary: UI adds the key store, key prompt, wrong-key check and encrypted markers; Automation adds the key tools and `encrypted`/`keyId` to `get_state`; Test verified both over MCP. (2026-10-14)
