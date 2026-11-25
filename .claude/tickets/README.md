# Ticket system: what changed for agents

Written by the ticket system's updater (and by `tickets.py readme`); do not edit it, it is rewritten. Newest first.
Per release: what agents need to know (a new CLI flag, a new status, a renamed field). Lines starting `ACTION` are
for this copy: act on one only if your role allows it, otherwise tell the user. Agents only ever deal with the
ticket JSON, through the CLI; nothing here asks for a hand edit of a ticket.

<!-- updates -->

## 1.5.4 (updated from 1.5.2, 2026-11-25)

For agents: nothing new.

ACTION staged skill at build/tickets/staged/1.5.4/SKILL.md (your Settings rows carried over, version row set): have it reviewed by a separate read-only agent, then copy it to .claude/skills/tickets/SKILL.md
ACTION merged rules doc at build/tickets/staged/1.5.4/tickets.md has 1 thing(s) to look at (conflict blocks or dropped text): resolve them, review the diff, then copy it over
ACTION nothing was committed: review and commit the changed files (src/tools/tickets/app.js, src/tools/tickets/index.html, src/tools/tickets/serve.py, src/tools/tickets/style.css, src/tools/tickets/updater.py, src/tools/tickets/updater_helper.py, src/tools/tickets/VERSION, .claude/tickets/README.md)

## 1.5.3 (skipped over by this update)

For agents:
- No agent applies an update: the user clicks "Update x.y.z" in the viewer's status bar. When the CLI says an update is waiting or done, tell the user and read .claude/tickets/README.md.
- The viewer now answers on http://localhost:<PORT>/ and http://[::1]:<PORT>/ as well as http://127.0.0.1:<PORT>/.
- After an update the viewer restarts detached; a session that ran it with --foreground starts it again (serve.py --stop, then --foreground).



## 1.5.2 (installed by hand, 2026-11-01)

For agents: nothing new.
