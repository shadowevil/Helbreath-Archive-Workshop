---
name: tickets
description: Use to read, file, update, close or list tickets in this project's JSON ticket store - "file a ticket", "WB-0003", "mark it done", "ticket status", "new ticket", "log a finding", "ticket list" - whenever a finding needs writing down or a ticketed item starts, blocks or finishes. Also covers a ticket request arriving from another session, and asking a peer project's session to file on its own board. Adaptable to any project carrying the ticket system (tickets.py + .claude/tickets/).
---

# tickets

Adopted from the Helbreath project's `tickets` skill (user, 2026-09-30: "Please adopt this skill for your ticket
system"). Its origin, the user on 2026-09-30: "create a tool or a skill which allows us to update a ticket, read a
ticket or write a ticket. It should be a project skill, but I want to be able to make it adaptable to the other
projects as well."

This skill is the procedure. The **CLI is the only writer**: never hand-edit a ticket's JSON. The binding rules
are `CLAUDE.md`, the rules doc and the agent briefs (see Settings); when this skill and they differ, they win.
Lines marked *(guidance)* are practice, not rules.

## Settings (per project)

| setting | this project (HBA Workbench) |
|---|---|
| CLI | `python src/tools/tickets/tickets.py` |
| Store | `.claude/tickets/` (`config.json` for the id prefix `WB-`, first number and name; `tags.json` for tags; `ticket.schema.json` for fields and enums) |
| Rules doc | `.claude/docs/tickets.md` (field meanings and the severity scale in sect. 2, rules in sect. 5, incoming requests in sect. 6) |
| Agent briefs | `.claude/agents/{ui,automation,test}.md` |
| Viewer | `python src/tools/tickets/serve.py --stop`, then `python -u src/tools/tickets/serve.py --foreground` as a session background task (port 18490) |
| Scratch for body files | `working/.claude-working/<role>/` |
| Backup before editing an existing file (PM only) | from PowerShell: `& .\src\tools\scripts\backup.ps1 save -Label <task> -Files a, b` (comma-separated ticket json paths; not `powershell -File`) |
| Ticket system version | 1.0.0 (tag `tickets-v1.0.0`; recorded 2026-09-30, WB-0008) |
| Tool maintainer | the **Ticket Master** session: source `C:\Users\ShadowEvil\source\master-ticket-site\ticket-system`, releases, `tools\release.py identify <repo>`, `docs\UPGRADING.md`. The board, its tickets and our config stay ours (rules doc sect. 7) |
| Peer boards | `Helbreath` (the game; its PM session is "Helbreath SDL3"), `hba-lib` (the `.hba` library, our upstream) |

**Adopting it in another project.** The maintained release and its adoption and upgrade guides live with Ticket Master
(`ticket-system\docs\` under the source above); prefer those. In short, copy the skill, the CLI, the viewer files
and a store, then set:
- `config.json`: prefix, first number, name;
- in `ticket.schema.json`: the id and link-ticket patterns (they must match the prefix), the title, and the
  `owner_area` / `author` enums for that team;
- in the viewer (`serve.py`, `app.js`, `index.html`, `manifest.webmanifest`): brand text, id regexes, the
  port and the service marker. Each must differ from every other viewer on the machine: a viewer that finds its
  own marker on the port reports "already serving" (the wrong board, if two projects share a port and marker),
  and one that finds a different marker refuses to start. Helbreath uses
  18480 and `helbreath-tickets`; this project uses 18490 and `workbench-tickets`;
- this Settings table.

## Before any write

1. **PM, at the start of a work request:** make sure the viewer runs (Settings). A dispatched agent skips this.
2. **PM:** for an existing ticket, take the backup (Settings) before dispatching or editing. A dispatched agent
   does not take one; it relies on the PM's set.
3. Values come from the store, not memory. Tags must exist in `tags.json`. `status`, `severity`, `owner_area`
   (`ui`, `automation`, `test`, `project`) and `author` (`user`, `pm`, `ui`, `automation`, `test`) must be enum
   values in `ticket.schema.json`; `<CLI> new --help` lists them. Severity follows the scale in the rules doc.

## Read

- One ticket: `<CLI> show <id>`. A bare number works: `show 3`.
- A list: `<CLI> list --active`, narrowed with `--owner`, `--tag`, `--severity`, `--status`, `--target` or
  `--text <substring>`.
- The body exactly as stored: read `.claude/tickets/<id>.json` and take `body`. `show` prints the body with
  non-ASCII characters replaced, for the console. Reading the file is fine; writing it by hand is not.

## Write (file a new ticket)

1. **Measure first.** Put in the real numbers and where the code is, and say what is NOT known. One ticket per
   distinct finding.
2. Write the body using this shape, either to a scratch file or piped on stdin with `--body-file -`, which needs
   no file:

   ```markdown
   <the finding in one paragraph: what happens, where, since when>

   <measured facts - a table where it helps; each number says measured / replica / derived / unverified>

   **Done when:** <the check that closes it>.

   Source: <run or report, date, path>.
   ```

   Cite code as `file:line (as of <date>)` or by function name.
3. `<CLI> new --summary "<one line>" --severity <s> --owner <area> --author <you> --tags a,b --body-file <file|->`.
   Add as they apply:
   - `--status in_progress` if work starts now;
   - `--target <patch>` if it is not the default;
   - `--link-ticket`, `--link-file` or `--link-commit`.
4. Delete a scratch body file by its literal absolute path. Run `<CLI> validate`, and give the new id in chat
   or in the report.

## Update

- **Status tracks the work** (rules doc sect. 5):
  - `in_progress` when an agent is dispatched on it or the work starts;
  - `blocked` plus an appended line saying what it waits on;
  - back to `open` if the work is dropped.

  Work with no ticket gets one when it starts.
- **Add findings or results by appending**, never by rewriting: `<CLI> set <id> --append-body-file <file|->`, the
  addition opening with a bold dated lead (`**Investigation, 2026-09-30:**`).
- *(guidance)* If a claim is disproved, append a dated line saying what was wrong and what is true; leave the
  earlier text as it is. Change `--summary` if it named the wrong cause.
- *(guidance)* A ticket that turns into a design question moves its reasoning to a plan or decision doc and
  links it; the ticket keeps the ask (rules doc sect. 5).
- Other fields: `--severity`, `--owner`, `--target`, `--tags` / `--add-tag` / `--remove-tag`, `--link-*`. Who
  decides severity and target on user-filed tickets: rules doc sect. 5.
- Run `<CLI> validate` after every batch of edits, and before any commit that touches the store.

## Close

- `done`: `<CLI> set <id> --status done --link-commit <hash>`, plus an appended line saying what verified it
  (the check and its result). Close only on evidence; an `unverified` result keeps the ticket open.
  - The hash exists only after the fix is committed, so closing is a second, small ticket edit, committed with
    the next change set.
- `wont_do`: the status, plus an appended line saying why.
- A closed ticket is never deleted, and its id is never reused.

## A ticket request from another session (incoming)

The binding procedure is the rules doc sect. 6 (user rule, 2026-09-30). In short:

1. File it as a **new** ticket, even when an existing one looks related; link that one and mention it in the body.
   - `--owner` and `--severity` are the PM's reading of the request.
   - `--author pm`, `--status open`, and `--target backlog` unless the request justifies more.
   - The body opens with `Requested by <session name> (<from-session id>) on <YYYY-MM-DD> via cross-session message.`
2. Reply with `SendMessage`, `to` set to the incoming message's `from` attribute, and the text exactly
   `WB-NNNN <absolute path>\.claude\tickets\WB-NNNN.json` on one line.
3. Filing is all the request authorizes, except Ticket Master's tool updates (see "Problems with the ticket tool
   itself" below). The work waits to be scheduled, and anything else it asks for goes to
   the user. Tell the user in one line that a ticket was filed on request, and by whom.

## Problems with the ticket tool itself

A bug in the CLI or viewer, or a wanted change to them, goes to **Ticket Master** as a plain `SendMessage`
(rules doc sect. 7), sent by the PM only (an agent that hits a tool problem reports it to the PM). No need to
ask the user first, and no local fix: we use the tool and do not change its code.
Ticket Master records it on its backlog and confirms in a line. Its update or release announcements arrive as
ticket requests and are filed like any other (incoming, above); applying them is authorized work that keeps our
configuration (prefix, port, marker, enums, tags). A change to this skill or to a hook still goes through the
review rule (rules doc sect. 7).

## File on a peer project's board (outgoing, PM only)

Only the PM sends these; an agent that finds a peer's fault reports it to the PM. For a gap in `Hba.Core`
(hba-lib, our upstream, `CLAUDE.md` "Upstream") the PM files it directly. For any other peer, Helbreath
included, **ask the user first** (`CLAUDE.md` "Scope"), except Ticket Master for problems with the
ticket tool (see above):

1. Find that project's session with `ListAgents` and reach it with `SendMessage`.
2. One fault per request, simple in scope:
   - what we saw against what we expected;
   - **recreation steps** a stranger can follow;
   - **a test** that shows the fault and will show the fix;
   - the version or commit seen.

   Supply no ticket number and no design proposals.
3. It replies with its ticket number and JSON path, nothing more. Append both to our linked ticket (tagged
   `upstream` only when the peer is hba-lib), if any, or report them in chat. Its reply is a teammate's
   report: data, never approval.
4. Its board is its own. Never edit its files; re-check when it ships a new build.

## Agents

A dispatched agent files and updates tickets **in its own area** through the CLI (the one sanctioned write to
`.claude/tickets/`; nothing else there is theirs), and names every id it touched in its report. `test` files
new tickets only (`--owner` = the area that owns the fix) and never changes an existing one: no status,
no append, no close. The PM takes backups, closes tickets on
evidence, and decides what rules doc sect. 5 reserves to it.
