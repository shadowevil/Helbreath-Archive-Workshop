# Project hook rules

PreToolUse (SendMessage, Bash, PowerShell) and UserPromptSubmit hooks for this project. Stdlib-only Python and **log-only by
default**: a hit is appended to `.claude/hooks/logs/hits.jsonl` (gitignored), and the call goes
ahead. A rule blocks only when its id is in `ENFORCE` in `hooklib/config.py`, which is empty.
**Advisory rules** (below) are the one exception to "log-only": they never block, and they tell the
model.

## Install

1. Copy `.claude/hooks/` into place **first**.
2. Merge the `hooks` block of `.claude/settings.json` **after** that.

If you do it the other way round, the matcher fires before the script exists.

Every command ends in `|| exit 0`, so a missing script or an unset `CLAUDE_PROJECT_DIR` can never
exit with code 2. Exit code 2 would block every matched call. The hook shell is bash.

Then run `python .claude/hooks/pre_message.py --self-test` (either entry point runs the whole
suite).

## Layout

| Path | What |
|---|---|
| `pre_message.py` | Thin entry point for the `SendMessage` matcher (PreToolUse) in `.claude/settings.json` |
| `pre_execute.py` | Thin entry point for the `Bash\|PowerShell` matcher (PreToolUse): shell commands |
| `prompt_submit.py` | Thin entry point for UserPromptSubmit (no matcher: it fires on every prompt) |
| `hooklib/` | Shared library, split by concern: `paths` (also Windows path helpers for commands), `calls`, `registry`, `output`, `config`, `runner`, `selftest`, `transcript` (when the session last did anything), `probe` (loopback health probe), `shell` (Bash/PowerShell command parser), `gitrepo` (read-only repo and HEAD reader), `gitcmd` (which git/gh commands a command runs, on which repo and branch) |
| `rules/<action>/<rule>.py` | One module per rule: its `ID`, `MESSAGE`, `SOURCE`, `check(call)` and `CASES` |
| `replay.py` | Runs past transcripts through the rules and counts hits |

`hooklib/calls.py` sorts each call into actions. Today there are three: `message` (sending a message
to another agent or session, PreToolUse), `prompt` (the user submitted a prompt, UserPromptSubmit) and
`execute` (a Bash or PowerShell command, PreToolUse).
A rule runs when one of its `ACTIONS` is present. `ACTIONS` defaults to the rule's directory.

To add a rule:

- For an existing action, create a new module in its directory.
- For a new action, also add a branch in `classify()`, a `rules/<action>/` directory, a thin entry
  point and a matcher.

Only add a matcher for a tool that some rule checks, so no matched call starts a process for nothing.
`Bash|PowerShell` is the busiest matcher: every shell command starts one process (0.07 to 0.09 s of wall
clock here), and a rule must start with a cheap test (`shell.mentions`) before it parses anything.
UserPromptSubmit has no matcher, so every prompt starts one process: keep prompt rules cheap, and
put anything slow (the network) behind a cheap test, as `ticket-viewer-running-after-gap` does.

### Advisory rules (`KIND = "advisory"`)

For events where blocking makes no sense. A UserPromptSubmit hook must never block a prompt, so a
prompt rule is always advisory.

- **A hit is logged AND its text is added to the model's context** (`hookSpecificOutput.additionalContext`,
  exit 0). That reminder is the rule's normal behaviour, not something switched on by `ENFORCE`.
  **Why, instead of "log, and only remind when enforced":** a reminder that is only logged reaches nobody,
  so the rule would do nothing until someone promoted it; and promoting it cannot mean "block",
  because nothing may block a prompt. The cost of a false reminder is one extra paragraph of
  context, and this rule only speaks when the viewer is genuinely down.
- **Log-only for an advisory rule** is `MUTED` in `hooklib/config.py` (empty): a muted rule's hit is
  logged with mode `muted` and nothing is sent to the model. Hit modes in the log: `log`, `enforce`
  (block rules), `advise`, `muted` (advisory rules).
- **Never blocks, by construction.** `respond_prompt` writes only `hookSpecificOutput`: no `decision`,
  `reason` or `continue`. Every entry point ends in `sys.exit(0)` and the command ends in `|| exit 0`.
  An advisory rule named in `ENFORCE` fails the self-test, and `respond()` ignores it.
- **A failed log write never swallows the response.** `runner.process` wraps each `log_hit`, so a full
  disk, a `logs` path that is a file, or a bug in logging still lets the reminder (or a deny in `ENFORCE`
  mode) through. The failure goes to the error log, which is itself best effort.
- **Kind and action must agree, checked when the rules load** (`registry.validate`): a rule on the
  `prompt` action must be `advisory`, and an advisory rule must have the `prompt` action. A rule that
  fails is not loaded and the self-test reports why.
- The prompt text is never logged, only its length.

**Self-test** (`python .claude/hooks/pre_message.py --self-test`). It runs every rule's cases. A case
may carry a fixture `{"root": ..., "files": [...]}`, which the self-test applies to the Call it
builds; production input cannot set it. A fixture with `no_fs: true` also wraps the `os` and
`os.path` filesystem functions and fails the case if any call is made off the fixture root's drive.
That proves a UNC, device or foreign path from a message is never touched. It also runs:

- for shell rules (`execute`): every case must fake the repositories (`{"fake": {"repos": {path: {"branch":
  ..., "refs": [...]}}}}`) or assert `no_fs`, and may set `cwd`; the self-test never reads this machine's
  `.git`. `Bash` and `PowerShell` payloads also go through the adversarial inputs;
- the log-redaction cases in `hooklib/output.py`;
- a timing check: adversarial inputs of 200k characters up to 1 MiB, through every tool shape and
  `sanitize()`, each the best of 3 runs and under 2 s (a scheduler stall must not fail the run, a
  quadratic algorithm still does: it would take tens of seconds);
- an average-speed budget of 5 ms per call;
- for prompt rules: every case fakes the clock, the transcript and the health answer (`Call.fake`; a
  prompt case without one is refused), and **every case runs with the network blocked**: a socket
  connect, `getaddrinfo` or `urlopen` fails the self-test. Plus a 1 MiB prompt and a hostile
  transcript through the prompt rules, the advisory output checks (valid JSON, only
  `hookSpecificOutput`, muted is silent, `ENFORCE` cannot deny, `WORST_CASE_S` at most 1.0 s), the
  probe's own cases (up, unhealthy, other service, HTML, non-HTTP bytes, refused, reset, oversize, a hung
  peer held to its deadline, non-loopback hosts refused) and the transcript reader (block edges at
  every size from 1 byte up, the total-bytes cap, hostile lines, unusable paths);
- **the response survives a failing log** (log write raises, `log_hit` raises, `logs` is a file) for an
  advisory rule and for a block rule in `ENFORCE` mode, **the prompt text never reaches the log**, and
  none of this writes to disk (`log_error` is patched too);
- **kind and action agree**: every rule under `rules/prompt/` is advisory, and `registry.validate`
  rejects each mismatch;
- **import weight**: a child process loads the rules and must not have imported `urllib.request`,
  `http.client`, `ssl` or `socket`.

**Replay**: `python .claude/hooks/replay.py [--rule ID] [--all]`. Shell rules are replayed with the branch
and cwd the transcript recorded for each call (`gitBranch`, `cwd`); set `CLAUDE_PROJECT_DIR` to the project
when replaying a staged copy. The per-rule line gives hits before and on/after the rule's `SINCE`. It also replays prompts (top-level
session files): each prompt is fed to the prompt rules with the clock set to its own timestamp and the
gap taken from the previous conversation entry, then reports the gap distribution and how many prompts
would have triggered a check. The health answer is assumed down there, so the count is an upper bound.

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

---

## ticket-viewer-running-after-gap

- **Rule:** the ticket viewer must be running when work starts again after a long quiet period.
- **Source:** user rule, 2026-09-30: "Make sure that your ticket system is running anytime you detect
  a long period of no conversation and work is just starting". Recorded in `CLAUDE.md` "## Tickets" and
  `.claude/docs/tickets.md` sect. 4 "Check it again when work resumes after a long quiet period".
- **Class:** (c) partly checkable. Noticing the situation and checking are hookable, so the model no
  longer has to remember to. Fixing it is not: the viewer runs as a visible background task of the
  session, which only the model can start, so the hook reminds and never starts anything.
- **Event:** UserPromptSubmit, entry point `prompt_submit.py`, advisory (see above: it adds context and
  never blocks).
- **Checked, in this order (cheap first):**
  1. **The gap.** Now minus the newest `user` or `assistant` entry of the session's own transcript
     (`transcript_path` from the hook input), read from the END of the file in blocks of 256 KB, then 1
     MiB, 4 MiB, up to **8 MiB in total**: each byte is read and scanned once, and a line that straddles a
     block edge is carried into the next block. If the newest 8 MiB hold no conversation entry, the gap
     is unknown and the check goes ahead. Tool results count as activity. Side-chain (sub-agent)
     entries, attachments, queue operations and titles do not. A line that does not parse, has the
     wrong shape (for example `"message": "oops"`) or nests deep enough to raise `RecursionError` is
     skipped, and any other failure (a NUL in the path, a read error) makes the transcript unreadable,
     i.e. the gap is unknown. Nothing in a transcript can make the hook lose its reminder. Claude Code documents that
     the current prompt is not yet in the transcript; as a guard, a newest entry that is this very prompt
     and was written within 5 s is skipped. No state file is used: the transcript already is the record,
     it survives a resume, and the hook has no side effects beyond its log.
  2. **New sessions and unknowns count as "work starting".** A transcript with no conversation entry yet
     (the first prompt), and a missing, unreadable or absent `transcript_path` (gap unknown), both go on
     to the health check. The check costs a few milliseconds when the viewer is up.
  3. **Health.** Only after a long gap: `GET http://127.0.0.1:18490/api/health`. Up means HTTP 2xx and a
     JSON object with `"service": "workbench-tickets"` (the marker test `serve.py` applies to itself).
     Our marker on a non-2xx status (an HTTP 500 from the viewer itself) is **unhealthy**: ours, in
     trouble. Anything else that answers, including a body without the marker and bytes that are not
     HTTP at all (a bad status line), is **foreign**. No answer, a refusal or a reset is **down**.
     Loopback only (any other
     host is refused in code), no system proxy, no redirects, at most 4 KB read, and a hard wall-clock
     deadline of 0.8 s for the whole probe (a worker thread, so a peer that trickles bytes cannot stretch
     it). `serve.py` itself allows 1.5 s; 0.8 s keeps the hook under the 1 s budget.
  4. **Hit** = long gap AND the viewer is not up: down, unhealthy, or something else answers on the port.
     The hit is logged (mode `advise`) and the model is told: the viewer is down, with the restart commands
     from `tickets.md` sect. 4 (`serve.py --stop`, then `python -u src/tools/tickets/serve.py --foreground`
     as a background task, then confirm `/api/health`). For a port held by something else it says to tell
     the user instead, since `serve.py` refuses to start there.
- **Threshold: 30 minutes** (`GAP_THRESHOLD_S` in the rule module, `30 * 60`). Why:
  - An active conversation pauses for seconds to minutes. In the project's only transcript as of
    2026-09-30 (30 prompts), the median gap before a prompt is 144 s and the largest 1132 s (19 min),
    so 30 minutes is above everything seen in live work. The prompts that follow long gaps (a
    restart, a reboot, sleep, lunch) are the ones where a background task has been lost.
  - The cost is asymmetric: the probe is silent and quick when the viewer is up, so a lower threshold
    mostly adds probes. It is not lower because a dead viewer costs about a second per prompt, and a
    viewer the user stopped on purpose would be nagged about after every pause longer than the
    threshold. 15 minutes would have fired once in the transcript above; 60 would have missed nothing.
    The number is a judgement from one transcript: re-run `replay.py` once more sessions exist.
- **Timing, as of 2026-09-30:** an ordinary prompt reads the transcript tail (under 1 ms on the 2.8 MB
  transcript) and does no network. **Import weight:** urllib is imported only when a probe really runs,
  so loading the rules takes about 45 ms instead of about 130 ms; a PreToolUse `SendMessage` and every
  prompt inside the threshold save the difference (about 85 ms).
  **Big transcripts:** the review measured 1.4 to 1.5 s for the first reader, which re-read growing
  chunks from the end and so scanned up to 21.25 MiB (256 KB + 1 + 4 + 16 MiB) for one transcript. The
  reader now reads each byte once and stops at 8 MiB. On a 30 MiB synthetic file with no conversation
  entry in it, the scan itself takes 0.02 s for 200 KB lines and 0.12 to 0.15 s in the worst shape found
  (8 MiB of 150-byte `user` lines that must each be parsed and rejected); the whole hook takes the same
  0.23 to 0.26 s as with a small transcript when the viewer is up. The 1.4 to 1.5 s figure could not
  be reproduced against the new reader, so treat 0.15 s as the measured worst case and the review's
  figure as the old reader's on its input. Viewer up after a gap: about the bare process start. Viewer down:
  about the 0.8 s deadline on top, because on Windows a refused loopback connection does not fail at
  once. Whole-hook wall clock in a subprocess with the viewer down, hung or trickling: 0.90 to 1.13 s
  (bare process start alone is 0.3 to 0.4 s here), under the 1.5 s budget. `settings.json` caps the hook
  at 5 s (the default is 30 s) so nothing can stall a prompt for long.
- **Not hookable:**
  - Starting the viewer: only the model can start a session background task (the hook may not).
  - Whether the model then restarts it, and as a background task rather than detached.
  - A viewer that dies in the middle of a busy session: no gap, no check.
  - Whether "work is just starting" after a gap: a prompt after a long gap is the proxy.
- **Known limits:**
  - Only prompts fire it. A prompt that Claude Code does not send through UserPromptSubmit (if
    task-notification or peer messages skip it) is not checked. The next user prompt catches it.
  - A viewer slower than 0.8 s to answer reads as down (a reminder that is wrong but harmless).
  - A session left open overnight looks the same as one resumed a week later, and both fire.
- **Design edges, accepted and documented (not bugs):**
  - Every prompt starts a process (there is no UserPromptSubmit matcher): about 0.2 to 0.4 s of bare
    Python start here, paid by the existing hook style too.
  - A dead viewer costs about one second per triggering prompt, since a refused loopback connection takes
    nearly the whole deadline on Windows. It is paid once per long gap, and only while the viewer is down.
  - The probe thread is a daemon and may outlive a timed-out probe until the process exits; it cannot
    keep the hook alive.
  - A transcript entry with a timestamp in the future (clock skew) counts as recent activity, so it
    suppresses the check until the clock catches up.
  - The "this prompt is already recorded" guard skips the newest entry only if it is this exact prompt
    text written within 5 s; a prompt sent twice in 5 s after a long gap could be seen as activity once.
  - Task-notification and peer prompts are replayed as prompts but may not reach UserPromptSubmit in
    practice; the rule only ever sees what Claude Code sends it.
  - The 30-minute threshold comes from one transcript.
- **Better fit?** A SessionStart hook would check at startup without needing a prompt, but it cannot see a
  gap inside a session, and the first UserPromptSubmit already covers a new session. Not added.
- **Id:** `ticket-viewer-running-after-gap`
  - **Module:** `rules/prompt/ticket_viewer_after_gap.py`
  - **ACTIONS:** `prompt`; **KIND:** `advisory`
  - **Mode:** advise (adds context, never blocks); `MUTED` makes it log-only
  - **Entry point:** `prompt_submit.py`; **Matcher:** none (UserPromptSubmit has none)
- **Scope:** project hook. The port (`HEALTH_PORT`), marker (`SERVICE_MARKER`), paths and threshold are the
  rule's own constants, and the library (`transcript`, `probe`) is generic. **This could be a global hook,
  because** the mechanism (gap detection, a loopback health check, `additionalContext`) is not specific to
  this project, and the Helbreath project runs its own ticket viewer (port 18480). A global version would
  need a per-project config file (port, marker, restart text) and the user's approval for a global hook.
  Not built; suggested only.
- **Measurements, as of 2026-09-30** (re-run the self-test and `replay.py` for current numbers):
  - **Self-test:** every case passes; 29 cases for this rule with the clock, transcript and health answer
    faked and the network blocked. Must-fire: 45 min and 30 min 1 s of quiet with the viewer down, another
    service on the port, an unhealthy viewer, a new session (empty, or bookkeeping entries only), an
    unreadable transcript (a NUL in the path, a path that does not exist), a recent side-chain entry, a
    recent bookkeeping entry, this prompt already recorded, garbled lines, 100k nested brackets, an old
    entry with a string or null `message`. Must-not-fire: viewer up, 5 min, 29 min 59 s, a recent tool
    result, the same prompt text 20 min ago, a future timestamp, a recent entry with a string `message`, a
    recent entry after a `RecursionError` line, a non-prompt tool call.
  - **Mutation checks** (each fails the self-test): threshold 10 and 60 min, ignoring a healthy viewer, the
    rule in `ENFORCE`, a 1.5 s worst case, no `try` around `log_hit`, `_scan` catching only `ValueError`,
    `last_activity` catching only `OSError`, `_prompt_text` assuming a dict, urllib imported at module
    load, the prompt text in the log, `registry.validate` accepting everything, a prompt rule with
    `KIND = "block"`, a non-HTTP answer read as down, an HTTP 500 with our marker read as up, and the
    byte cap removed. A real probe inside the network guard is caught.
  - **End to end** (subprocess, real sockets on loopback, a synthetic transcript): viewer up after a 3 h gap
    is silent; down, another service, our marker on HTTP 500 (unhealthy), HTTP 500 without the marker,
    non-HTTP bytes, a server that accepts and never answers, a trickling server, a missing transcript, an
    empty path and a NUL in the path all print one JSON line with `additionalContext`, exit 0, and log a hit
    of mode `advise` with only the prompt length. With `logs` a regular file, the reminder is still
    delivered. 100k nested brackets and `"message": "oops"` in the transcript do not lose it either.
  - **Replay:** 1 top-level transcript, 30 prompts (14 human, 14 task-notification, 2 peer). Gaps of 5 min or
    more: 6; 15 min: 1; 30 min: 0; 60 min: 0. **1 prompt would have triggered a check** (the first prompt of
    the session), and with the viewer up it would have been silent.
  - **Ready to enforce?** Nothing to enforce: it cannot block, and it is already live in its normal mode once
    installed. Whether it should **stay advisory**: yes. Its reminder is useful exactly when the viewer is
    down, the false-positive cost is one paragraph, and the replay has too little data to tune the threshold.
    Revisit the threshold after a week of real hits in `logs/hits.jsonl`.

---

## Master moves only by a merged PR (`rules/execute/`)

Three rules, one directory, one shared parser. They are the first rules on the `execute` action
(a Bash or PowerShell command), entry point `pre_execute.py`, matcher `Bash|PowerShell`.

- **Rule:** work happens on `wb-NN-<name>` branches, and nothing reaches `master` except through a
  GitHub PR: push the branch, `gh pr create`, `gh pr merge --merge`. No local commit, merge,
  cherry-pick, rebase or am on `master`, no push to it, and no squash or rebase merge.
- **Source:** user rule, 2026-09-30: "yes from now on you merge as needed, but work in branches and
  utilize PR's". Recorded in `CLAUDE.md` "Git, backups, changelogs" ("Never commit on `master`." and
  the PR paragraph, including "with a merge commit (`gh pr merge --merge`)").
- **Class:** (c) partly checkable.
  - **Hookable:** the shell path. A Bash or PowerShell command that runs `git commit | merge |
    cherry-pick | rebase | am | revert` while this project's repo is on `master`, a `git push` whose
    refspec can move `master`, a `gh pr merge --squash | --rebase`.
  - **Not hookable:** anything that does not pass through a Bash/PowerShell call: an IDE or GitHub
    Desktop, a script or Python subprocess, the `git` that `gh` runs itself, `git reset` /
    `update-ref` / `branch -f master`, `gh api` writes to refs, the GitHub web UI. "Nothing reaches
    master except through a PR" as a guarantee is a server-side property.
- **Better fit? Yes, for the guarantee: GitHub branch protection (or a ruleset) on `master`.**
  Requiring a PR and blocking direct pushes, force pushes and deletion covers every client and
  cannot be skipped from the shell; whether it is available depends on the repo's plan and
  visibility, and it only holds against the owner if it applies to administrators too. Locally, a
  git `reference-transaction` hook (refs/heads/master, prepared) is the closest equivalent: it sees
  commit, merge (fast-forward included), rebase, cherry-pick and `update-ref`, and `--no-verify`
  does not skip it. `pre-commit` does not run for a merge or fast-forward, `pre-merge-commit` only
  for merge commits, and `pre-push` sees the refspecs but `--no-verify` skips it. Git hooks are not
  versioned (a committed directory plus `core.hooksPath`, set on each machine) and would also have to
  allow the legitimate local catch-up after a PR merge. This Claude hook is the part that speaks to
  the model: the same command, with the message that says what to do instead. Use all of them; this
  one is the cheapest and the most helpful, and the least complete.
- **How the shell commands are read** (`hooklib/shell.py`, `gitrepo.py`, `gitcmd.py`; pure text, git
  is never run, files are only read):
  - **Parsing:** quotes ('...', "...", `$'...'`, PowerShell `''` and backtick), `;` `&&` `||` `|`
    newlines, parentheses and braces, redirections (dropped with their target), bash heredocs (the
    body is skipped), PowerShell here-strings, comments, the PowerShell call operator `&`, and
    `$(...)` / backticks, which are parsed by the scanner itself so a heredoc or an apostrophe inside
    them cannot end them early. `bash -c`, `sh -c`, `pwsh -Command`, `cmd /c`, `eval` and
    `Invoke-Expression` are followed to depth 3, and `env`, `command`, `exec`, `sudo -u x`, `time`,
    `nohup`, `timeout [-s SIG] 10s`, `xargs [-I {}]`, `nice -n 10`, `ionice -c 3`, `stdbuf`, `setsid`,
    a leading `VAR=value` and `git.exe` are looked through (each wrapper's value-taking options are
    skipped, so the command after them is still found). An echo, a heredoc body, a
    here-string, a comment, `git log --grep="git commit"` or a Python string that merely mentions a
    command is not a command: no hit.
  - **Variables:** `NAME=literal` / `$NAME = 'literal'` is remembered within the command, so the
    `G="git -C <repo>"; $G commit` and `R=<repo>; git -C "$R" ...` idioms are resolved. Anything else
    with an expansion is unresolved, and an unresolved repo path, branch or refspec means no hit.
  - **Which repository:** only this project's. The repository is found from `call.cwd` (the hook
    input's `cwd`; empty, relative or not a drive path, it falls back to the project root), `git -C <dir>` (relative and Git Bash `/c/...` paths
    resolved, chained `-C` honoured) and a `cd` / `Set-Location` earlier in the command, by walking up
    for `.git` (a linked worktree's `.git` file and `commondir` are followed). It counts when its
    identity (the resolved common git dir) equals that of the repo holding `CLAUDE_PROJECT_DIR`.
    **`git -C <other repo>` on its own `master` is NOT a hit** (decision): `hba-lib`, the game and
    other projects have their own sessions and workflows (CLAUDE.md "Scope"), and this rule is the
    PR standard for THIS project. A linked worktree of this repo is the same repo but has its own
    HEAD, so its branch is read from its own gitdir.
  - **Which branch:** `.git/HEAD` when the call runs, followed through `git switch` / `git checkout`
    earlier in the same command (`git switch master && git commit` is a hit from a wb- branch;
    `git switch -c wb-08 && git commit` from master is not; `git checkout master -- <path>` does not
    switch). Detached HEAD and an unreadable HEAD are "unknown": no hit. Protected branches are
    `config.PROTECTED_BRANCHES` (`master`, `main`).
  - **Never touches a path it should not:** a directory is stat'ed only if it is an absolute drive
    path on the project root's drive. UNC, device (`\\.\`, `\\?\`), other-drive and POSIX targets
    (`git -C \\host\share`, `cd //host/x`) are not touched at all, which the self-test asserts.
  - **Bounds:** at most 128 KiB of a command is read, 50 000 words in total, nesting depth 3, 200 git
    commands per call, one repository lookup per directory. A cheap `git` / `gh` word test runs first,
    so a command that does not mention either costs a regex search.
  - **Known limits:** `--git-dir` / `--work-tree` and `GIT_DIR=` are not resolved (fail open);
    `git rebase <upstream> <branch>` run from master is read as a rebase of master (it switches
    first); a `checkout -t origin/x` is not followed; a command past 128 KiB is read only that far;
    command text built at run time (`eval "$(...)"`, `python -c "os.system(...)"`) is not seen.
- **Cost:** the matcher fires on every Bash/PowerShell call, so every command starts one Python
  process: 0.07 to 0.09 s of wall clock here (process start included), 0.03 ms of evaluation. The
  hook is capped at 5 s in `settings.json` and fails open.
- **Scope:** project hook. **This could be a global hook, because** "protected branches move only by
  PR" is not specific to this project and the parser and repo reader are generic. It is not global
  because the user's statement is this project's standard (it lives in this repo's CLAUDE.md), the
  other repos have their own trunks and workflows, and a global hook would put a process on every
  Bash call of every project. A global version needs a per-repo opt-in (the protected branch list
  and a marker) and the user's approval. Lifting this one is a copy: `hooklib/shell.py`,
  `gitrepo.py`, `gitcmd.py`, `PROTECTED_BRANCHES` in `config.py`, `pre_execute.py`, `rules/execute/`,
  the `Bash|PowerShell` matcher, and the four small additions in `calls.py`, `paths.py`,
  `selftest.py` and `replay.py`. The same library can carry the other prohibitions in CLAUDE.md
  (`git pull`, `reset --hard`, force pushes, history rewrites) as further modules; not built.
- **Self-test (268 cases over all rules, 0 failures):** every shell case fakes the repositories
  (`call.fake["repos"]`: worktree path -> branch and refs) or carries `no_fs`, so the self-test never
  reads this machine's `.git`; a shell case with neither fails the self-test. `Bash` and `PowerShell`
  payloads are also run through the adversarial inputs (200k characters of 13 shell-shaped patterns:
  loops of `git commit`, `git -C`, refspecs, `$(`, `bash -c '`, backticks, unterminated heredocs and
  here-strings, assignments, variable injection, parentheses, quotes, `-s` flags), slowest 0.2 to
  0.45 s over 20 full runs (10 in sequence, 10 with 5 at once) against the 2 s best-of-3 budget. The
  first budget was 0.5 s on a single run, which failed 3 of a reviewer's first 4 runs on a loaded
  machine; no run of the new budget has failed.
- **Mutation checks (each fails the self-test):** a rule that never fires, one that fires on any
  branch, branch tracking off, the drive gate off (the UNC case stats `\\evil.example\share`), heredoc
  bodies parsed as commands, any repo counted as ours, the push and pr-merge checks always `None`,
  `PROTECTED_BRANCHES` empty, `timeout` / `xargs` not treated as wrappers, wrapper options not
  skipped, gh global flags not skipped, any `x/master` accepted as a remote ref, and a relative cwd
  accepted as is. (Putting a block rule in `ENFORCE` is allowed and does not fail.)
- **End to end** (`pre_execute.py` as a subprocess, real `.git` files, real stdin JSON, scratch
  repos): a master project hits on commit, push and squash; a wb- project does not; packed refs are
  read; a second repo on master via `-C`, via cwd and via `cd` is no hit; a linked worktree has its
  own HEAD; the real project repo gives no hit on `git commit` and a hit on `git switch master &&
  git commit`; the project root given in 8.3 form matches a long-form `-C`; garbage stdin, a
  non-string command, a non-object `tool_input`, a non-string `cwd` and the kill switch all exit 0
  silently. Log-only prints nothing, logs one record (mode `log`, tool `Bash` or `PowerShell`). Also checked
  there: remotes read from a real `.git/config` (origin only, origin plus upstream with a spaced
  `[remote   "upstream"]` header, no config file), `timeout` / `xargs` / `gh --repo` commands, and
  a relative, empty or POSIX `cwd` falling back to the project root.

### no-commit-on-master

- **Id:** `no-commit-on-master`; **module:** `rules/execute/no_commit_on_master.py`; **ACTIONS:**
  `execute`; **mode:** log-only; **entry point:** `pre_execute.py`; **SINCE:** `2026-09-30T23:55:18`
  (UTC, the moment of the user's message).
- **Checked:** `git commit | merge | cherry-pick | rebase | am | revert` on this project's repo while
  HEAD is a protected branch.
- **Not a hit:** `--abort`, `--quit`, `--dry-run`, `-h`, `--help`; and `git merge --ff-only
  <remote>/master` (also `FETCH_HEAD`, `@{u}`), the local catch-up after a PR was merged on the
  server, which adds nothing local. `git merge --ff-only <local branch>` is a hit: it moves master
  without a PR. A quoted `"--abort"` (a commit message) is not a flag and does not exempt.
  `<remote>` must be one of the repository's own remotes (the `[remote "x"]` names in its
  `.git/config`, `origin` when the config cannot be read): `wb-07/master` is a local branch spelled
  like a remote ref, so `git merge --ff-only wb-07/master` is a hit, and so is `upstream/master`
  when only `origin` is configured.
- **Cases:** 64 must-fire, 49 must-not-fire (5 of them assert no filesystem access).

### no-push-to-master

- **Id:** `no-push-to-master`; **module:** `rules/execute/no_push_to_master.py`; **ACTIONS:**
  `execute`; **mode:** log-only; **SINCE:** `2026-09-30T23:55:18`.
- **Checked:** a `git push` that can move a protected branch: a refspec whose destination is it
  (`origin master`, `HEAD:master`, `+x:refs/heads/master`, `:master`, `--delete origin master`, a glob
  destination), `HEAD` / no refspec / `-u origin` while HEAD is on it, and `--all` / `--mirror`. The
  remote is not looked at.
- **Not a hit:** a wb- branch, `master` only as a source (`master:wb-07`), `refs/for/master`, `--tags`
  alone, `-n` / `--dry-run` (also in a cluster such as `-nu`), an unresolved refspec.
- **Known noise:** `git push --all` is a hit even when local master equals origin's, because that
  cannot be told from the command.
- **Cases:** 31 must-fire, 28 must-not-fire (2 assert no filesystem access).

### pr-merge-merge-commit

- **Id:** `pr-merge-merge-commit`; **module:** `rules/execute/pr_merge_merge_commit.py`;
  **ACTIONS:** `execute`; **mode:** log-only; **SINCE:** `2026-09-30T23:55:18`.
- **Class:** (b) hookable, with the weakest source of the three: `CLAUDE.md` names the merge commit,
  the user's own words ("work in branches and utilize PR's") do not choose a strategy. It protects
  the shape of `master`'s history (one merge commit per branch). Judgement: worth having as a log, the
  first to relax if squash is ever preferred, and not a candidate for enforcement.
- **Checked:** `gh pr merge` (gh's flags before the subcommand are skipped, with their value:
  `gh --repo a/b pr merge`, `-R a/b`, `--hostname h`) with `--squash` / `-s` or `--rebase` / `-r` (a short flag in a cluster
  such as `-sd` counts) and without `--merge` / `-m`. No strategy flag at all is not a hit (`gh`
  refuses it without a terminal). A flag inside a quoted body or title is ignored.
- **Not checkable:** `gh api` merges with `merge_method=squash`, the web UI, and a repository default.
  Branch protection / repository merge settings are the better fit.
- **Cases:** 17 must-fire, 18 must-not-fire.

### Measurements, as of 2026-09-30 (re-run the self-test and `replay.py` for current numbers)

- **Replay** (17 transcripts, about 600 Bash/PowerShell calls; transcripts record the branch each
  call ran on, `replay.py` feeds it in; run with `CLAUDE_PROJECT_DIR` set to the project):
  - `no-commit-on-master`: **3 hits**. `no-push-to-master`: **1 hit**. `pr-merge-merge-commit`: 0
    (no `gh pr merge` was ever run, so nothing to measure).
  - **Before vs after the rule.** The rule was stated at 23:55:18Z, which is 18:55:18 local
    (UTC-05:00): the transcripts are in UTC and the brief's "18:55Z" is the local time. With the
    real cutoff: **3 before, 1 after**. Read literally as 18:55Z: 2 before (14:19Z, 15:59Z) and 2
    after (23:53Z, 23:55Z). The hits are the PM's legitimate local merges and push from before the
    rule, which are **true positives of the new rule, not false positives**:
    - 14:19:25Z `git checkout -q master && git merge --no-ff -q wb-01-workflow` (the call was
      recorded on wb-01, and the hit comes from following the `checkout`);
    - 15:59:24Z `$G checkout -q master && $G merge --no-ff -q wb-02-hooks` (the `G="git -C ..."`
      idiom, resolved);
    - 23:53:05Z four `git -C ... merge --no-ff` of wb-03..wb-06 after `switch master` (one hit per
      call);
    - 23:55:23Z `git -C ... push origin master`: **after** the cutoff by 5 s. It was issued by the
      turn that was already running when the user's message arrived, so it is a timing race and not a
      violation of the rule as stated.
  - **False-positive sample (hand-checked):** an independent regex over the transcripts found 31
    commands that mention a commit, merge, cherry-pick, rebase, am, revert, push or `gh pr merge`.
    All 4 hits are real and none of the other 27 should fire: they are commits and pushes on wb-
    branches, `printf`/python/heredoc text that only contains the words (several are this task's own
    test code, full of "git commit" strings), and status/log calls. **0 false positives, 0 misses in
    the sample.** As a precision stress, every shell call was replayed as if the repo were always on
    master: 23 of about 600 fire, and all 23 contain a real `git commit`, `git merge` or `git push`
    at command position (the parsed git calls of the six least obvious were listed and checked).
  - **No live data yet.** Nothing has run through the installed hook; `logs/hits.jsonl` is the real
    test, and the replay covers one day of one project.
- **Ready to enforce?** Not yet, and rule 3 never. Rules 1 and 2 are accurate on the data there is
  (4 true hits, no false positive in 31 candidates and 607 calls), but that is one day of one
  project, with the PM as the only committer, and enforcement would deny a `git commit` outright.
  Enforce `no-commit-on-master` and `no-push-to-master` after a soak of real PR cycles with no false
  hit in `hits.jsonl`, and treat branch protection as the real enforcement. Enforcing is one id in
  `ENFORCE`. Until then they are log-only, and the kill switch is `CLAUDE_PROJECT_HOOKS_DISABLE=1`.
