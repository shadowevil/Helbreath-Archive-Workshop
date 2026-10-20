## The project's Claude setup adopts the machine-wide standards

### Project

**Added**
- `.claude/metrics/adoption-baseline-2026-10-20.txt`: the `adopt-project-standards` transcript baseline (3 main, 24 subagent transcripts, 1,666 tool calls; docs 10.6% of tool output; 185 heredoc scripts; 2 W2 refusals), to compare against at the re-measure (WB-0032).
- `.claude/agents/review.md`: a read-only `review` agent (sonnet; Read, Grep, Glob, Bash, PowerShell; read-only git, no builds) that checks each change set's diff against its goal before `test`, per the global review rule.
- `team_workflow.md` lifecycle step 7 is now "Review, then verify"; the adoption table, team table and `CLAUDE.md` list the `review` role.
- Every brief carries the template's "Rules enforced by hooks" block and working rules against heredoc scripts and re-reading `CLAUDE.md` or the brief (measured friction: 185 heredoc scripts, 10 rereads).

**Changed**
- `CLAUDE.md` drops rules `~/.claude/CLAUDE.md` states equally or more strictly (writes inside the repo, literal-path deletes, ASCII/UTF-8 output, never pull/reset/force, the generic kill-process rule), shortens the ticket rulings to their binding lines (detail in `tickets.md` sect. 6/7), and records the PM's push/open/merge of `wb-NN` PRs as a deliberate local exception (user, 2026-10-20).
- Scratch moves from `working/.claude-working/<role>/` to `.claude/scratch/<role>/<task>/` (the global layout) in `CLAUDE.md`, `team_workflow.md`, the briefs, the `tickets.md` CLI examples and the `tickets` skill's Settings row; `.gitignore` covers `.claude/scratch/` and keeps `working/` until the old folder is emptied.
- `ui.md` and `automation.md` set `model: sonnet` (dispatch may still choose opus); `test.md` gets the tool list Read, Grep, Glob, Bash, PowerShell, Write, Edit.
- `team_workflow.md` points at the portable workflow's one home, `~/.claude/skills/project-setup/references/workflow.md`.
- The `tickets` skill's Settings rows name the new scratch path and the `review` brief (reviewed before install).

**Removed**
- The project's "paths fully qualified in every command and tool call" rule (2026-09-30) from `CLAUDE.md`, the four briefs and the `team_workflow.md` brief template; paths now follow the global rules, literal absolute paths for deletes and absolute targets for writes (user, 2026-10-20).
- `.claude/docs/portable_workflow.md`'s 19.3 KB older copy of the portable workflow; the file is now a pointer to the global one.

Summary: Project only: CLAUDE.md, the agent briefs, team_workflow.md and the scratch layout now follow ~/.claude/CLAUDE.md, with a read-only review step added before verification. (2026-10-20)
