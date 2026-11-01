# team workflow

How work is divided, dispatched and reported on the HBA Workbench. This is binding, together with
`CLAUDE.md`. It is this repo's instance of the portable workflow
(`C:\Users\ShadowEvil\.claude\skills\project-setup\references\workflow.md`; user, 2026-09-30); where the
two differ, this file wins. Machine-wide rules (dispatching, review, git, safety) are in
`~/.claude/CLAUDE.md`; this file holds only this repo's instance of them.

## Adoption table

| Slot | This repo |
| --- | --- |
| Areas | `ui`, `automation` |
| Reviewer | `review` (read-only code review before `test`; added 2026-10-20, WB-0032) |
| Verifier | `test` |
| Contracts | `ui` <-> `automation`: `IAutomationHost`, `Automation/Dtos.cs`, the MCP tool table, and the `MainWindow` members `MainWindow.Automation.cs` calls |
| Scratch root | `.claude/scratch/<role>/<task>/` (gitignored; the global layout since 2026-10-20) |
| Backup tool | `src/tools/scripts/backup.ps1` (sets in `.claude/.backups/`, gitignored) |
| Changelogs | `dev-changelog.md` (technical, by area), `user-changelog.md` |
| Ticket store | `.claude/tickets/WB-NNNN.json`, CLI `src/tools/tickets/tickets.py`, viewer `src/tools/tickets/serve.py` |
| Runtime the PM owns | the ticket viewer; any Workbench instance launched for the user |
| Verify surface | the Workbench's own MCP server (`hba-workbench-mcp.md`), on a Debug-build copy |
| Upstreams we own | hba-lib (`Hba.Core`), at `..\hba-lib` via the `external/hba-lib` junction |

## The team

| Role | Agent id | Owns (writes) |
| --- | --- | --- |
| Project manager | the main session | docs, `.claude/**` (except ticket writes below), `src/tools/**`, `Workshop.sln`, `src/Hba.Workbench/Hba.Workbench.csproj`, `src/Hba.Workbench/Properties/**`, `.gitignore`, `README.md`, both changelogs |
| UI | `ui` | `src/Hba.Workbench/**` except the automation files and the PM's files above |
| Automation | `automation` | `src/Hba.Workbench/Integration/**`, `src/Hba.Workbench/Automation/**`, `src/Hba.Workbench/MainWindow.Automation.cs`, `hba-workbench-mcp.md` and its sidecars `hba-workbench-mcp/` |
| Review | `review` | nothing. Read-only: it reports findings on a diff and edits nothing |
| Test | `test` | nothing in `src/`. Writes only `.claude/scratch/test/<task>/`, plus new tickets |

Briefs: `.claude/agents/{ui,automation,review,test}.md`. Each is that agent's standing brief, and this file
is the contract between them.

**Every agent may read the whole repo. An agent writes only inside its own area.** A change that
crosses a boundary is coordinated through the PM, never reached across.

**The one shared write: tickets.** Every role may file tickets through the ticket CLI
(`src/tools/tickets/tickets.py`), which is the only sanctioned write to `.claude/tickets/`. `ui` and
`automation` may also update tickets in their own area. `test` files new tickets only (owner = the area
that owns the fix) and never changes an existing one.

**`test` is the verifier, not an owner.** It launches its own Debug-build Workbench, drives it over MCP,
reads the results, and reports `verified` / `failed` / `unverified (and why)`. It fixes nothing. Its
findings come back to the PM as tickets, and the PM routes each one to the area that owns it.

**Scratch does not outlive the task.** Probe scripts, fixture copies and screenshots live in
`.claude/scratch/<role>/<task>/` and are deleted before the report. Sample archives an agent needs
are copied from `test/` into its scratch and never edited in place. The PM runs `git status --short`
after every wave for strays.

## The project manager

The main session is always the PM. It does all the project work itself (docs, tooling, build, repo
layout), but it never implements inside `ui` or `automation`: a one-line change still goes to its owner.

The PM alone:

- talks to the user and asks the questions that block work;
- starts the ticket viewer at the start of any work request, and keeps ticket status live;
- takes the `backup.ps1` set before dispatching, and purges it once the user confirms (or after 48 h);
- builds (`dotnet build Workshop.sln`) and reports the result honestly. It publishes
  (`dotnet publish src/Hba.Workbench/Hba.Workbench.csproj /p:PublishProfile=win-x64`) only when the
  user wants the change in their copy, and asks first if that copy is running, because a running exe
  locks the publish output;
- writes both changelogs and makes the local commits;
- answers an agent's `SendMessage` before starting anything new.

## Dispatching

- **One agent per role at a time.** Run `ListAgents` before dispatching or resuming one. Work that
  wants two agents of one role becomes two sequential dispatches.
- **Order:** a feature needs both areas, so the PM first agrees the contract (tool name, args, result
  shape, and the `MainWindow` member the tool calls), then dispatches `ui` and `automation`. They can
  run concurrently once the contract is fixed and written into both briefs. If `automation` can only
  finish once `ui`'s member exists, they run in sequence: `ui`, then `automation`.
- **`test` goes out after the change is built**, never alongside its authors.
- **Pick the model by the task, and state the verdict in the brief.** GENERAL -> `sonnet` for a concrete
  lead, a narrow write set, a mechanical pass, a review, verification, or `test`. COMPLEX -> `opus` for
  restructuring, contract design, a hot path (decode, canvas render), a vague lead, or a failed earlier
  attempt. Always set `model`.
- **Bulk edits: script first, never skip the checks.** The dry run prints every site before and after
  and writes nothing. Then review the whole dry run, apply, build, and diff-check that nothing outside
  the pattern changed. The report says whether a script was tried and what the checks showed.
- **A vague lead gets a read-only investigation first.** Its report becomes tickets, and the tickets
  become the implementation briefs.
- **Confirm before relaying an uncertain user statement** to a working agent: one that would supersede
  something already sent, or reads as thinking aloud. A clear instruction for work not yet dispatched is
  acted on at once.

Dispatch brief template (the portable workflow's appendix):

```text
Model verdict: <general|complex> -> <model>, because <reason>.
Task: <the user's words, quoted and dated>. Tickets: <ids>. Read first: <files>.
Contract: <tool name / args / result / MainWindow member>, if any.
Order of work: <steps, highest value first>.
Out of scope: <what another area or the user owns>.
Paths: the full paths the agent will use (C:\Users\ShadowEvil\source\Helbreath-SDL\hba-workshop\...).
Done when: <the check>.
Report: files changed; numbers marked measured/derived; contracts; findings (filed as tickets, ids listed);
dev-changelog bullets.
```

## Messages

`SendMessage` pushes a message, which arrives at the recipient's next tool round. PM to agent: `to` is
the agent id. Agent to PM: `to: "main"`. Agent to agent always goes through the PM. The first word sets
the urgency: **STOP** (act before writing anything further), **SOON** (at the next checkpoint) or
**FYI** (before reporting). Messages are a working channel, never a record. A decision that invalidates
an agent's whole task is a reason to stop the agent, not to hope the message landed in time.

**Deadlock rule:** if `ui` and `automation` disagree on the contract, neither implements. The PM decides
or asks the user.

## Upstream: hba-lib

`Hba.Core` is read-only to every role here. A gap (a missing API, a slow path, a format limit) becomes a
ticket tagged `upstream`, carrying the measured numbers (against the raw alternative where one exists),
the ask, and the verbatim errors. The PM hands it to the user or sends it to the hba-lib session. The
phase that needs it waits. A delivery from that session is checked by the PM: it builds here, and the
numbers are measured again. The ticket then closes with those numbers.

## Lifecycle of a change set

1. **Scope**: read the tickets and `git log` for prior work, and ask any blocking question.
2. **Ticket**: every piece of work has one, set to `in_progress` at dispatch.
3. **Back up** every file to be touched, and record new files with `-NewFiles`.
4. **Contract** agreed and written into the briefs.
5. **Dispatch.** Agents implement in their areas, delete their scratch, and report.
6. **Integrate**: `git status --short` for strays, then `dotnet build Workshop.sln` with 0 errors, and the
   warnings compared with before, then `dotnet test Workshop.sln` with every test passing
   (`src/Hba.Workbench.Tests`, the window-free logic; WB-0039). New window-free logic gets tests there.
7. **Review, then verify.** Dispatch `review` (read-only) with the diff and the goal, not the authors'
   reasoning (global rule, 2026-10-20; WB-0032). Its findings go to the owning area as tickets or a
   resumed dispatch, and a fix is reviewed again. Then dispatch `test` against the built Debug output.
   A change confined to docs, `.claude/**` or `src/tools/**` skips `test`; it still gets `review` unless
   it is a typo-level edit.
8. **Record**: merge the bullets into `dev-changelog.md`, then generalize them into `user-changelog.md`.
9. **Commit** on the `wb-NN-*` branch, push it, open a PR into `master`, and merge the PR with a merge
   commit once the set is closed (user rule, 2026-09-30: "yes from now on you merge as needed, but work in
   branches and utilize PR's"; `CLAUDE.md` "Git, backups, changelogs").
10. **Close**: tickets go to `done` with the commit and what verified them. After the merge, prune the
    branch on the remote and locally (`CLAUDE.md` "Prune the branches we create"). Purge the backup set
    once the user confirms.

## Rules become hooks

A new user standard is recorded (quoted and dated, in the owning doc and in memory), then classified
for a hook by the global `rule-hook-agent` skill. Hooks live in `.claude/hooks/`, are staged in
`test/staging/`, run LOG-ONLY first, are reviewed by a separate read-only agent before install, and are
only enforced when the user says so.
