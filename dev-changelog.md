## Record ticket system 1.2.1 (branch wb-06-ticket-system-1.2.1)

### Project

**Changed**
- `tickets` skill: the version row is set to 1.2.1 (WB-0012). The release changes only the optional hooks' self-test (B35), which we don't install, so nothing else was copied. One read-only review: PASS. `.claude/docs/tickets.md` gets the same version line.
- Verified: `release.py identify` gives 1.2.1 with 14/14 product files matching and the skill settings-only.

Summary: Project records ticket system 1.2.1; nothing visible changes. (2026-09-30)

## Upgrade the ticket system to 1.2.0 (branch wb-05-ticket-system-1.2.0)

### Project

**Changed**
- Ticket tool (`src/tools/tickets/`) replaced whole with Ticket Master's 1.2.0 (WB-0011). It ships our two notes: B29, the skill's trigger phrases, and B30, section names mapped by the Settings row. It also adds an optional `icon_color` (ours stays the default `#007acc`; icons byte-identical), `identify` reading `tool_dir`, and stricter value checks.
- `.claude/docs/tickets.md`: `icon_color` and `tool_dir` rows, the icon wording, and a note that our section numbers are mapped by the skill's Rules doc row.
- `tickets` skill: 1.2.0 text taken whole with our Settings rows, the version row 1.2.0, and the Rules doc row mapping peer exchange = sect. 6 and ticket-system = sect. 7. One read-only review: PASS.
- `.gitattributes`: LF for the ticket tool, skill, hooks and tickets, and binary for the icons (B33).
- Verified: title and `/api/health` marker unchanged; `validate` OK (11 tickets); `release.py identify` gives 1.2.0 with 14/14 product files matching and the skill settings-only.

Summary: Project runs ticket system 1.2.0; the board looks and answers as before, and the skill triggers on more plain requests. (2026-09-30)

## Upgrade the ticket system to 1.1.0 (branch wb-04-ticket-system-1.1.0)

### Project

**Changed**
- Ticket tool (`src/tools/tickets/`) replaced whole with Ticket Master's 1.1.0 (WB-0010). It is config-driven, so our 1.0.0 hand edits are gone. `lib/` was refreshed (same marked 18.0.14 and DOMPurify 3.4.16), and our `lib/README.md` is kept. Icons re-baked (`WB`; the W glyph is drawn slightly differently).
- `.claude/tickets/config.json` pins what 1.0.0 hard-wired: `store_name` "Workbench" (title kept as "Workbench Tickets"), `short_name`, `viewer_port` 18490, `viewer_service` `workbench-tickets`, `theme_key` and `server_version`.
- `ticket.schema.json`: new status `in_review`.
- `.claude/docs/tickets.md` merged with the 1.1.0 template, keeping our section numbers:
  - `config.json` keys, `in_review`, `--append-body-file`, and the SVG/MathML stripping;
  - the peer table with absolute tickets folders, and the outgoing procedure (sect. 6);
  - the ticket-system rules (sect. 7);
  - role limits (sect. 5).
- `tickets` skill: 1.1.0 text taken whole, with only our Settings rows filled in; one read-only review, PASS WITH NOTES. Our local rules moved to the rules doc, `.claude/agents/test.md` (new tickets only) and the Peer boards row.
- `CLAUDE.md`: `in_review` added to "Status tracks the work".
- Verified: title, `/api/health` marker and `Server` header unchanged; `validate` OK (10 tickets); `release.py identify` gives 1.1.0 with 14/14 product files matching and the skill settings-only.

Summary: Project runs ticket system 1.1.0, driven by `config.json`, with the new `in_review` status; the board looks and answers as before. (2026-09-30)

## Record ticket system 1.0.0 and name Ticket Master as the tool's maintainer (branch wb-03-ticket-system-1.0.0)

### Project

**Changed**
- `tickets` skill (`.claude/skills/tickets/SKILL.md`): Settings rows "Ticket system version | 1.0.0" (tag `tickets-v1.0.0`) and "Tool maintainer | Ticket Master" with its source, `release.py identify` and `UPGRADING.md`. A new section "Problems with the ticket tool itself" (PM sends to Ticket Master, no local fix, updates are authorized work that keeps our config, skill and hook changes still reviewed). Ticket Master exemption added to the outgoing section and to incoming step 3. Two read-only review passes (WB-0006, WB-0008).
- `.claude/docs/tickets.md` sect. 7 points at the new skill section.
- `CLAUDE.md` Safety rails and the three agent briefs: the qualified-paths rule is scoped to Bash and PowerShell commands and tool calls (user, 2026-09-30). Checked-in code and docs are exempt.
- `.claude/docs/tickets.md` sect. 4: ticket viewer ports live in 18000-19000, one per project (user rule, 2026-09-30; ours 18490, Helbreath 18480).
- Checked the installed copy against 1.0.0: `release.py identify` (read only): 6 match, 10 unverified, 1 local change (the skill), matching Ticket Master's 1.0.0 notes for this copy. All 10 unverified files diffed against `release.py export 1.0.0`: adoption edits only, plus Helbreath's retired-range comment removed from `tickets.py` (a user rule). Findings recorded in WB-0008 for Ticket Master.
- Global `write_guard` hook (outside this repo; WB-0007): per-rule `--enforce` added, and W2 (delete targets that are not literal absolute paths) now blocks. Everything else stays log-only. Two read-only review passes; self-test 429/0. Installed on the user's approval, with a backup at `~/.claude/backups/write_guard-pre-w2-enforce-20260930/`.

**Added**
- WB-0009: the write_guard tokenizer is quadratic on long single-line commands, so past the 10 s hook timeout the call runs unchecked (backlog).

Summary: Project records ticket system 1.0.0 in the reviewed `tickets` skill, documents Ticket Master as the tool's maintainer, scopes the qualified-paths rule, and records the viewer port range. It also closes WB-0007: the global write_guard now blocks non-literal delete targets. (2026-09-30)
