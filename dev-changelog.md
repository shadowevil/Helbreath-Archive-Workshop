## Remove the retired board, adopt the tickets skill, and add the project hook framework with its first two rules (branch wb-02-hooks)

### Project

**Added**
- `tickets` project skill at `.claude/skills/tickets/SKILL.md`, adopted from Helbreath and adapted: Settings for this repo, incoming ticket requests (`tickets.md` sect. 6), outgoing requests PM-only (hba-lib directly, other peers after asking the user); reviewed read-only in three passes before install (WB-0004).
- `.claude/tickets/config.json` (prefix `WB-`, first number 1, store name) read by the CLI.
- Project hook framework `.claude/hooks/` + `.claude/settings.json`: thin entry point per event, `hooklib/` by concern, one module per rule grouped by action, `--self-test`, `replay.py`, gitignored `logs/`; fails open (`|| exit 0`), ASCII-only, log-only (empty enforce set) (WB-0003).
- Hook rule `ticket-request-reply-format` (`rules/message/`, PreToolUse SendMessage): a cross-session reply must be exactly `WB-NNNN <abs path>\.claude\tickets\WB-NNNN.json`, the file existing; message paths are gated lexically before any filesystem access. Four read-only review rounds.
- Hook rule `ticket-viewer-running-after-gap` (`rules/prompt/`, UserPromptSubmit): after a 30-minute gap, or on a session's first prompt, it probes `127.0.0.1:18490/api/health` (loopback only, 0.8 s deadline) and, if the viewer is down, unhealthy or foreign, adds a restart reminder as `additionalContext`. It never starts the viewer and never blocks. Adds the "advisory" rule kind, `config.MUTED`, `hooklib/probe.py` and `hooklib/transcript.py` (tail reader, 8 MiB cap), and load-time kind/action validation. Self-test 61 cases; two read-only reviews (WB-0005).
- Rules recorded in `CLAUDE.md` and `tickets.md`:
  - check and restart the ticket viewer when work resumes after a quiet period (sect. 4);
  - the board is ours, while Ticket Master maintains the ticket tool's code and its updates are authorized work (sect. 7);
  - every path in commands, tool calls, briefs and messages is a literal absolute path (Safety rails, and all three agent briefs).

**Changed**
- `src/tools/tickets/tickets.py` re-ported from Helbreath's current CLI: id prefix, first number and store name come from `config.json`; adds `set --append-body-file`.
- Ticket writes are the one shared write: every role files tickets (any owner) through the CLI; `ui`/`automation` also update tickets in their area; `test` files new tickets only and never changes one. Recorded in `CLAUDE.md`, `team_workflow.md`, `tickets.md` sect. 5 and all three agent briefs (briefs previously said "ticket drafts").

**Removed**
- Every reference to the retired external task board: the CLAUDE.md section and port note, the automation brief's port rule, the viewer's port comment in `serve.py` and `tickets.md`, the `.gitignore` comment, and WB-0001's opening line; WB-0003 repurposed to the hook framework.

Summary: Project removes the retired board's references, adopts the reviewed `tickets` skill with a config-driven CLI, records the viewer-after-idle, Ticket Master and qualified-paths rules, and installs a log-only hook framework with a ticket-reply check and a viewer-restart reminder. (2026-09-30)
