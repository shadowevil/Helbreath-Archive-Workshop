# MCP guide: gotchas, encrypted archives and keys (section 5)

Part of the HBA Workbench MCP agent guide; index: [hba-workbench-mcp.md](../hba-workbench-mcp.md).

## 5. Notes & gotchas (encrypted archives and keys)

- **Encrypted archives and the key store.** Each Workbench instance has an in-memory **key store**
  (`list_keys`, `add_key`, `rename_key`, `remove_key`; the UI's Keys window is the same store). It starts
  empty, is never written to disk, and is gone when the instance quits. Key bytes never appear in any
  result: a key is identified by `id` (`k1`, `k2`, ..., never reused) and `fingerprint`.
  - `open_archive` **without** `keyPath` tries every stored key (most recently used first); the first
    that fits opens the archive. `open_archive` **with** `keyPath` tries only that key, and it joins the
    store only if it opens the archive. A key that fits nothing is never stored. Adding bytes already
    stored returns the existing entry.
  - `open_archive` never prompts (the keyfile dialog is UI-only). Two refusals, both
    `{"ok":false,"error":"..."}` with `isError`, and in both nothing is added to the workspace or the
    store (check `get_state` `archives[].encrypted` / `keyId` for what did open):
    - no key fits and the store is empty (or no `keyPath` given): `<name> is encrypted: a 32-byte keyfile is required to open it.`
    - the tried key(s) do not fit: `Wrong key for <name>: its <n> smallest encrypted entries all failed to decrypt.`
  - The wrong-key verdict is an interim check (the library has no key-check tag yet): the open reads the
    few smallest encrypted entries and refuses only if **all** of them fail. An archive with one damaged
    entry among readable ones still opens normally.
  - `remove_key` never breaks an open archive: it keeps its own copy of the key for saving and
    `reload_archive`. `reload_archive` uses that copy and does not add to the store.
