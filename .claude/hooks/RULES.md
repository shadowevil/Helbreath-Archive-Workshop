# Project hook rules

PreToolUse hooks for this project. Stdlib-only Python and **log-only by default**: a hit is
appended to `.claude/hooks/logs/hits.jsonl` (gitignored), and the call goes ahead. A rule blocks
only when its id is in `ENFORCE` in `hooklib/config.py`, which is empty.

## Install

1. Copy `.claude/hooks/` into place **first**.
2. Merge the `hooks` block of `.claude/settings.json` **after** that.

If you do it the other way round, the matcher fires before the script exists.

Every command ends in `|| exit 0`, so a missing script or an unset `CLAUDE_PROJECT_DIR` can never
exit with code 2. Exit code 2 would block every matched call. The hook shell is bash.

Then run `python .claude/hooks/pre_message.py --self-test`.

## Layout

| Path | What |
|---|---|
| `pre_message.py` | Thin entry point for the `SendMessage` matcher in `.claude/settings.json` |
| `hooklib/` | Shared library, split by concern: `paths`, `calls`, `registry`, `output`, `config`, `runner`, `selftest` |
| `rules/<action>/<rule>.py` | One module per rule: its `ID`, `MESSAGE`, `SOURCE`, `check(call)` and `CASES` |
| `replay.py` | Runs past transcripts through the rules and counts hits |

`hooklib/calls.py` sorts each call into actions. Today there is one: `message` (sending a message
to another agent or session). A rule runs when one of its `ACTIONS` is present. `ACTIONS` defaults to
the rule's directory.

To add a rule:

- For an existing action, create a new module in its directory.
- For a new action, also add a branch in `classify()`, a `rules/<action>/` directory, a thin entry
  point and a matcher.

Only add a matcher for a tool that some rule checks, so no matched call starts a process for nothing.

**Self-test** (`python .claude/hooks/pre_message.py --self-test`). It runs every rule's cases. A case
may carry a fixture `{"root": ..., "files": [...]}`, which the self-test applies to the Call it
builds; production input cannot set it. A fixture with `no_fs: true` also wraps the `os` and
`os.path` filesystem functions and fails the case if any call is made off the fixture root's drive.
That proves a UNC, device or foreign path from a message is never touched. It also runs:

- the log-redaction cases in `hooklib/output.py`;
- a timing check: adversarial inputs of 200k characters up to 1 MiB, through every tool shape and
  `sanitize()`, each in under 0.5 s;
- an average-speed budget of 5 ms per call.

**Replay**: `python .claude/hooks/replay.py [--rule ID] [--all]`.

**Failure handling:**

- The hooks fail open: bad input or an internal error exits 0 and is appended to
  `.claude/hooks/logs/errors.log`.
- Stdin is read as bytes and decoded as UTF-8 with replacement characters.
- Both logs rotate at 1 MB to a single `.1` file.
- Logged tool input is cut to 4 KB per string, then redacted before it is serialised: bearer,
  basic and digest credentials; key=value secrets; URL userinfo; `curl -u`; and any run of 24 or
  more `[A-Za-z0-9_\-+/=]` that contains a digit, `+` or `=`. Runs of letters, `-`, `_` and `/`
  only are kept, so paths stay readable.
- A top-level `to` field (the SendMessage address) is logged verbatim, so the log shows which
  session was replied to.
- **Known limit:** an unlabelled secret shorter than 24 characters, or one made only of letters,
  `-`, `_` and `/`, is not masked. Labelled secrets (`token=`, `Authorization:`, `-u user:pass`,
  ...) are masked at any length.
- `CLAUDE_PROJECT_HOOKS_DISABLE=1` switches every hook off.

---

## ticket-request-reply-format

- **Rule:** a ticket request from another session is filed as a NEW ticket. The only reply is the
  ticket number and the absolute path to its JSON: `WB-NNNN <project>\.claude\tickets\WB-NNNN.json`.
  It is sent with SendMessage to the request's `from` address.
- **Source:** user rule, 2026-09-30. Recorded in `.claude/docs/tickets.md` sect. 6 "Ticket requests
  from other agents", with a summary in CLAUDE.md "## Tickets".
- **Class:** (c) partly checkable. Only the reply's shape has a strong signal.
- **Checked:**
  - **Which messages:** a SendMessage whose `to` is a scheme-prefixed cross-session address (a
    copied `from`, e.g. `uds:\\.\pipe\...`) and whose text cites a `WB-NNNN.json`. Subagent ids,
    names and `main` never look like that.
  - **What it must be:**
    - exactly `WB-NNNN <path>`: an upper-case id of 4 or more digits, a single space, and at most
      one trailing `\n` or `\r\n`.
    - **The path passes a purely lexical gate** (ntpath `normpath` + `normcase`, no filesystem
      access) before anything else happens:
      - no UNC or device form (`\\host`, `//host`, `\\?\`, `\\.\`);
      - an absolute drive path, on the project root's drive;
      - no `..` component (fails closed);
      - the file name equals `<id>.json`, case-insensitively;
      - the path lies inside `<root>\.claude\tickets\` and is exactly `<root>\.claude\tickets\<id>.json`.
    - Only then is the file checked to exist, which proves the ticket was filed before the reply.
    - `realpath` runs on the project ROOT only, since it comes from `CLAUDE_PROJECT_DIR` and never
      from the message. So a root given as an 8.3 short name or through a junction still matches a
      long-form reply.
    - **Known limit:** a reply whose own path is spelled in 8.3 short form, while the root is not,
      fires. The message path is never resolved, by design.
- **Not hookable:**
  - Whether an incoming message is a ticket request: it arrives as a user turn, and deciding is
    judgment.
  - Whether a NEW ticket was filed rather than an old one updated: no link between the `tickets.py`
    call and the request.
  - The body's provenance line ("Requested by ... via cross-session message."): it is the only
    marker that tells a requested ticket from any other, so checking for it would be circular.
  - "Filing is not doing", and telling the user: judgment.
  - A reply that cites no ticket path at all, or one sent to a bare session name: not recognisable
    as a reply.
- **Known noise:** an unsolicited cross-session message that cites a ticket JSON path in a sentence
  would fire. The rule is about replies, but such a message can't be told apart from a reply.
- **Better fit?** Neither a git hook nor a build check fits. `tickets.py validate` already checks
  the ticket files themselves.
- **Id:** `ticket-request-reply-format`
  - **Module:** `rules/message/ticket_request_reply.py`
  - **ACTIONS:** `message`
  - **Mode:** log-only
  - **Entry point:** `pre_message.py`
- **Scope:** project hook. The ticket prefix and directory are this project's, though kept as data
  (`TICKET_PREFIX`, `TICKET_DIR`) and the root comes from `CLAUDE_PROJECT_DIR`. No global push-back.
- **Measurements, as of 2026-09-30** (re-run the self-test and `replay.py` for current numbers):
  - **Self-test:** every case passes. Each case carries a hermetic fixture.
    - Must-fire cases cover extra text, a tab, a double space, a lower-case id, extra trailing
      line breaks, a relative path, `..` traversal, a mismatched id, a foreign directory and an
      unfiled ticket.
    - Each UNC, device, other-drive and POSIX form is must-fire under the no-filesystem assertion.
    - A negative control confirmed the assertion catches a stat made before the gate.
  - **Real-file check:** in-process against the live ticket store.
    - The correct reply for an existing ticket is silent, including when the root is given in
      8.3 short form.
    - A reply citing an unfiled ticket fires, and so does `..`.
  - **Replay:** no cross-session SendMessage calls in the project's transcripts yet, so 0 hits and
    nothing to measure.
  - **Ready to enforce?** No. There is no real data. Enforcing would also only ever block a
    malformed reply, which is cheap to resend, so log-only is the right mode for a long while.
