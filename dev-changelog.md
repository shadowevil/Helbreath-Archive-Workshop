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
