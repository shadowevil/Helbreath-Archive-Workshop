## Remove the retired board from the docs, adopt the tickets skill, and add the project hook framework (branch wb-02-hooks)

### Project

**Added**
- `tickets` project skill at `.claude/skills/tickets/SKILL.md`, adopted from Helbreath and adapted: Settings for this repo, incoming ticket requests (`tickets.md` sect. 6), outgoing requests PM-only (hba-lib directly, other peers after asking the user); reviewed read-only in three passes before install (WB-0004).
- `.claude/tickets/config.json` (prefix `WB-`, first number 1, store name) read by the CLI.

**Changed**
- `src/tools/tickets/tickets.py` re-ported from Helbreath's current CLI: id prefix, first number and store name come from `config.json`; adds `set --append-body-file`.
- Ticket writes are the one shared write: every role files tickets (any owner) through the CLI; `ui`/`automation` also update tickets in their area; `test` files new tickets only and never changes one. Recorded in `CLAUDE.md`, `team_workflow.md`, `tickets.md` sect. 5 and all three agent briefs (briefs previously said "ticket drafts").

**Removed**
- Every reference to the retired external task board: the CLAUDE.md section and port note, the automation brief's port rule, the viewer's port comment in `serve.py` and `tickets.md`, the `.gitignore` comment, and WB-0001's opening line; WB-0003 repurposed to the hook framework.

Summary: Project removes all references to the retired board, adopts the reviewed `tickets` skill with a config-driven CLI, and makes agents' ticket writes explicit across the docs. (2026-09-30)
