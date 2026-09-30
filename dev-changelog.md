## Adopt the ticketed multi-agent workflow and move the MCP server to port 4000 (branch wb-01-workflow)

### Automation

**Changed**
- Default `IntegrationPort` moved 8787 -> 4000 (`Settings.cs`), clear of the kanban service; `hba-workbench-mcp.md` updated to match (register command, `.mcp.json` sample, default-port note).

**Fixed**
- `hba-workbench-mcp.md`: the install's exe path pointed at the retired `repos4\hba-workshop` checkout; it now names `Helbreath-SDL\hba-workshop\...\bin\publish\helbreath_archive_workbench.exe`.

### Project

**Fixed**
- `external/hba-lib` junction re-targeted from the deleted `repos4\hba-lib` to `Helbreath-SDL\hba-lib`; `Workshop.sln` builds again (0 warnings, 0 errors) (WB-0002).
- README's dependency section described a git submodule and `.gitmodules` that do not exist; it now documents the local junction.

**Added**
- Portable multi-agent workflow adopted (WB-0001): `CLAUDE.md` rewritten (team, git/backup/changelog rules, safety rails, reading index); `.claude/docs/{team_workflow,tickets,changelog_format,portable_workflow}.md`; standing briefs `.claude/agents/{ui,automation,test}.md` with the `ui` <-> `automation` contract; `test` verifies on its own Debug-build copy on port 4010.
- Ticket store `.claude/tickets/` (`WB-` ids, schema, tags) with CLI `src/tools/tickets/tickets.py` and read-only LAN viewer `serve.py` on port 18490, ported from Helbreath; marked 18.0.14 and DOMPurify 3.4.16 vendored in `src/tools/tickets/lib/` with licences, pins and sha256 provenance.
- `src/tools/scripts/backup.ps1` pre-change backup sets in `.claude/.backups/`.
- Ticket requests from other agents are accepted: filed as a new ticket, reply is the id plus the absolute JSON path (`tickets.md` sect. 6).
- Two changelogs, `dev-changelog.md` and `user-changelog.md`.

**Changed**
- The Agentic Kanban board is retired for this project (user rule, 2026-09-30); the ticket store replaces it.
- `.gitignore`: `tokens/`, `working/`, `.claude/.backups/`, `build/tickets/`, `__pycache__/`.

Summary: Automation moves the MCP default port to 4000 and fixes the guide's exe path; Project repairs the hba-lib junction and adopts the ticketed multi-agent workflow (docs, agent briefs, ticket store and viewer, backups, changelogs). (2026-09-30)
