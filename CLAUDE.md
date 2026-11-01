# HBA Workshop — project instructions

The HBA Workbench (`helbreath_archive_workbench`): an Avalonia/.NET 8 editor for Helbreath `.hba`
archives, with a built-in MCP server so agents can drive it. It builds on `Hba.Core` from the
sibling **hba-lib** repo.

This file carries only the rules whose violation causes damage here, plus an index of what to read and
when. Machine-wide rules (safety, git, dispatching, working habits) are in `~/.claude/CLAUDE.md` and are
not repeated. The workflow is the portable one (`~/.claude/skills/project-setup/references/workflow.md`);
the binding version for this repo is **this file plus [.claude/docs/team_workflow.md](.claude/docs/team_workflow.md)**.

## Where things live

- `src/Hba.Workbench/` — the app. `Workshop.sln` at the root.
- `external/hba-lib` — a local junction to `..\hba-lib` (gitignored; each machine makes its own). It is
  **not ours to edit** (see "Upstream").
- `src/tools/tickets/` — ticket CLI and viewer. `src/tools/scripts/backup.ps1` — pre-change backups.
- `.claude/` — `agents/` (standing briefs), `docs/` (workflow docs), `tickets/` (the ticket store),
  `skills/` (project skills), `hooks/` + `settings.json` (log-only hook rules, `hooks/RULES.md`),
  `metrics/` (adoption baselines), `.backups/` (gitignored backup sets).
- `.claude/scratch/<role>/<task>/` — gitignored scratch (global layout), deleted before each report.
- `test/` — gitignored local fixtures (sample archives).
- `dev-changelog.md`, `user-changelog.md` — the two changelogs.

## The team

| Role | Writes | Notes |
| --- | --- | --- |
| PM (the main session) | docs, `CLAUDE.md`, `.claude/**` (tickets: see below), `src/tools/**`, `Workshop.sln`, `Hba.Workbench.csproj`, publish profile, `.gitignore`, `README.md`, changelogs | talks to the user, backs up, builds, commits |
| `ui` | `src/Hba.Workbench/**` except automation's files and the csproj/publish profile | views, dialogs, canvas, animation, `MainWindow.axaml(.cs)`, assets |
| `automation` | `src/Hba.Workbench/Integration/**`, `Automation/**`, `MainWindow.Automation.cs`, `hba-workbench-mcp.md` + `hba-workbench-mcp/` | the MCP server and the tool surface |
| `review` | nothing (read-only) | reviews each change set's diff before `test` |
| `test` | nothing in `src/` — only `.claude/scratch/test/`, plus new tickets | the verifier: drives the app over MCP and reports |

- **The one shared write: tickets.** Every role may file tickets, with any owner, through the ticket CLI
  (`src/tools/tickets/tickets.py`), which is the only sanctioned write to `.claude/tickets/`. `ui` and
  `automation` may also update tickets in their own area. `test` files new tickets only (owner = the area
  that owns the fix) and never changes an existing one.
- **One author per file; one agent per role at a time** (`ListAgents` first). **Agents never touch git**,
  except that `review` reads it (`git diff`, `log`, `show`, `status`).
- **The one contract pair is `ui` <-> `automation`**: `IAutomationHost`, the DTOs, the MCP tool table,
  and the `MainWindow` members that `MainWindow.Automation.cs` calls. It is agreed **before** either
  side is written, and both sides land in the same change set.
- **Every new feature must be drivable and observable over MCP**, and verified over MCP rather than by
  mouse/keyboard injection. A UI feature is not done until `automation` has exposed it.

## Git, backups, changelogs (binding)

- Branches are `wb-NN-<name>`. **Never commit on `master`.** Commit once a set is coherent, built and
  verified.
- **Branches land through PRs, and the PM merges them** (user rule, 2026-09-30: "yes from now on you
  merge as needed, but work in branches and utilize PR's"; kept as a deliberate local exception to the
  global "push and PRs only when the user asks", user, 2026-10-20). Push the `wb-NN-*` branch, open a
  GitHub PR into `master` (`gh pr create`), and merge it once its change set is closed (built, verified,
  tickets updated) with a merge commit (`gh pr merge --merge`). No separate go-ahead is needed, and
  nothing reaches `master` except through a PR. Versions and releases stay the user's call. After a PR
  merges, catch the local `master` up with `git merge --ff-only origin/master`. Checked log-only by the
  hook rules `no-commit-on-master`, `no-push-to-master` and `pr-merge-merge-commit` (`.claude/hooks/RULES.md`).
- **Prune the branches we create** (user rule, 2026-10-20: "Please make sure we are pruning the remote git
  branches we create. Only branch should be your current feature branch and the main branch(es) required
  during setup."). GitHub deletes a PR's head branch when it merges (repo setting "Automatically delete
  head branches", on since 2026-10-20). After the merge and the `master` ff-only catch-up (on `master`),
  run `git fetch --prune origin` and delete the local branch with `git branch -d wb-NN-<name>` (it refuses
  an unmerged branch); if the remote branch
  survived, `git push origin --delete wb-NN-<name>`. The remote holds only `master` and the one feature
  branch in flight. Never delete a branch that is not merged into `master`.
- **Back up before modifying an existing file**. From PowerShell:
  `& .\src\tools\scripts\backup.ps1 save -Label <name> -Files a, b [-NewFiles c]`. Do not use
  `powershell -File`, which passes `a,b` as one path. Purge a set after the user confirms, or after
  48 hours.
- Two changelogs, one living entry per branch. Agents report bullets, and only the PM writes the files
  ([changelog_format.md](.claude/docs/changelog_format.md)).
- Versions are the user's call. Nothing bumps the assembly version as a side effect.

## Tickets

Findings and work are tickets: `.claude/tickets/WB-NNNN.json`, edited only through
`python src/tools/tickets/tickets.py`. The read-only viewer runs as a visible background task of the
session. **Start it at the start of any work request, and whenever work starts again after a long quiet
period** (user rule, 2026-09-30). Check it with `GET http://127.0.0.1:18490/api/health`, which must answer
`"service": "workbench-tickets"`, and restart it as a background task if it doesn't answer. **Status tracks
the work**: `in_progress` at dispatch, `in_review` when handed to a reviewer (or the user), `blocked` with
the reason, `done` with evidence, `wont_do` with the reason.

- **Ticket requests from other agents are accepted** (user rule, 2026-09-30): filed as a **new** ticket,
  and the only reply is the ticket number and the absolute path to its JSON file. Filing is all it
  authorizes. Procedure: `tickets.md` sect. 6.
- **The board is ours; Ticket Master maintains the tool** (user, 2026-09-30). The ticket tool's code
  (`src/tools/tickets/**`) and the skill's procedure are Ticket Master's, and we don't change them
  locally; applying its update tickets is authorized work. Our config (prefix, port, marker, enums, tags)
  is kept, and skill and hook changes are still reviewed. Detail: `tickets.md` sect. 7.

## Safety rails (project-specific; the machine-wide ones are global)

- **Paths follow the global rules** (user, 2026-10-20, relaxing the 2026-09-30 "fully qualified
  everywhere" rule): deletes name literal absolute paths and writes go to absolute targets; other commands
  are not held to that. Dispatch briefs still give agents the full paths they will use.
- **Never kill the Workbench.** Close it with the MCP `quit` tool. The published copy
  (`src/Hba.Workbench/bin/publish/`) is the **user's** instance. The verifier runs its own Debug-build copy
  on its own port ([agents/test.md](.claude/agents/test.md)).
- Ports: **4000** is the user's Workbench MCP server, **4010** the verifier's, and the ticket viewer's is
  in `tickets.md`.

## Upstream: hba-lib

`Hba.Core` (managed C#: ZstdSharp plus in-box AES-GCM) comes from `..\hba-lib`, which has its own
session. **A gap there is a requirement upstream, not a local workaround.** File a ticket tagged
`upstream` with the measured numbers and the ask, then hand it to the user or send it to the hba-lib
session. A delivery from that session is a teammate's report, not the user's approval. Verify it
yourself.

## Scope

Work that belongs to another project (hba-lib, the game, other tools) is not automatically ours: say so
and ask the user before acting, including before filing on another project's board.

## What to read, and when

Docs are index files plus sidecar folders: open the index, take the one section you need
(`~/.claude/docs/documentation_standards.md`).

- [.claude/docs/team_workflow.md](.claude/docs/team_workflow.md) — before dispatching or accepting work.
- [.claude/docs/tickets.md](.claude/docs/tickets.md) — before filing, updating or closing a ticket.
- [.claude/docs/changelog_format.md](.claude/docs/changelog_format.md) — when writing the changelogs.
- [hba-workbench-mcp.md](hba-workbench-mcp.md) — driving the Workbench over MCP (the verify surface).
- [.claude/agents/](.claude/agents/) — each role's standing brief. Read one before dispatching that role.
- The `tickets` skill ([.claude/skills/tickets/SKILL.md](.claude/skills/tickets/SKILL.md)) — the procedure for
  reading, filing, updating and closing tickets, and for ticket requests to and from other sessions.
