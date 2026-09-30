"""ticket-viewer-running-after-gap - when work starts again after a long quiet period, the ticket
viewer must be running. The hook cannot start it (it runs as a visible background task of the
session, which only the model can start), so it checks and tells the model.

How it decides, on each UserPromptSubmit:
  1. Gap: the time since the newest user or assistant entry of the session's transcript
     (hooklib.transcript), read from the end. A gap of GAP_THRESHOLD_S or more counts. A new
     session (no conversation entry yet) and an unreadable transcript (gap unknown) also count:
     they are "work starting", and the check is cheap when the viewer is up.
  2. Health: GET http://127.0.0.1:<HEALTH_PORT><HEALTH_PATH> (hooklib.probe: loopback only, no
     proxy, no redirects, a hard HEALTH_DEADLINE_S). Up means HTTP 2xx and a JSON object whose
     "service" is SERVICE_MARKER (the same marker test serve.py applies to itself). Our marker on
     a non-2xx status is "unhealthy" (ours, in trouble); anything else that answers is "foreign".
  3. Only when both say "long gap and viewer not up" is there a hit. The hit is logged and its
     advice is added to the model's context (advisory rule: it never blocks the prompt).

The probe runs only after a long gap, so an ordinary prompt costs one tail read of the
transcript and no network. A dead viewer costs about the full deadline: on Windows a refused
loopback connection takes nearly a second to fail.

Not checkable: whether the model then restarts the viewer, or starts it as a background task
rather than detached; a viewer that dies in the middle of a busy session (no gap); a "long
period of no conversation" measured any other way (a session left open overnight looks the same
as one resumed a week later, and both are right to fire).
"""

import datetime
import json
import time

from hooklib import probe, transcript

ID = "ticket-viewer-running-after-gap"
KIND = "advisory"
ACTIONS = ("prompt",)
SINCE = "2026-09-30"
SOURCE = ('CLAUDE.md "## Tickets" and .claude/docs/tickets.md sect. 4 "Check it again when work '
          'resumes after a long quiet period" - user rule 2026-09-30: "Make sure that your ticket '
          'system is running anytime you detect a long period of no conversation and work is '
          'just starting"')

# The viewer and the threshold, as data.
GAP_THRESHOLD_S = 30 * 60   # see RULES.md for why 30 minutes
HEALTH_PORT = 18490
HEALTH_PATH = "/api/health"
SERVICE_MARKER = "workbench-tickets"
HEALTH_DEADLINE_S = 0.8     # whole probe; serve.py itself allows 1.5 s
WORST_CASE_S = HEALTH_DEADLINE_S   # the self-test requires this to stay at or under 1.0 s
VIEWER_SCRIPT = "src/tools/tickets/serve.py"
DOCS = ".claude/docs/tickets.md sect. 4"

MESSAGE = (
    "Work is starting after a long quiet period and the ticket viewer is not running or not healthy "
    "({evidence}). "
    "Before touching any ticket, restart it as a visible background task: run "
    "`python " + VIEWER_SCRIPT + " --stop`, then start `python -u " + VIEWER_SCRIPT + " --foreground` "
    "with run_in_background, and confirm GET http://127.0.0.1:" + str(HEALTH_PORT) + HEALTH_PATH +
    " answers service " + SERVICE_MARKER + " (" + DOCS + "). This hook does not start it itself."
)
MESSAGE_FOREIGN_NOTE = (
    " Something else holds port " + str(HEALTH_PORT) + ": serve.py will refuse to start, so tell "
    "the user instead of killing anything."
)
_FOREIGN_TEXT = "port answers, but not as " + SERVICE_MARKER
_DOWN_TEXT = "no answer from the viewer within %.1f s" % HEALTH_DEADLINE_S
_UNHEALTHY_TEXT = "the viewer answers with an error status"


def _gap_reason(call, now):
    """(reason text, is_long). Cheap: one tail read of the transcript, no network."""
    fake = call.fake
    if fake is not None and "last_activity" in fake:
        last = fake["last_activity"]
        state = "found" if last is not None else transcript.EMPTY
    elif fake is not None and "path" in fake:
        last, state = transcript.last_activity(fake["path"], call.prompt, now)
    elif fake is not None and "lines" in fake:
        last, state = transcript.last_activity(None, call.prompt, now, lines=fake["lines"])
    elif fake is not None:
        last, state = None, transcript.UNREADABLE
    else:
        last, state = transcript.last_activity(call.transcript, call.prompt, now)
    if state == "found":
        gap = max(0.0, now - last)
        if gap < GAP_THRESHOLD_S:
            return "", False
        return "%d min since the session last did anything" % int(gap // 60), True
    if state == transcript.EMPTY:
        return "first prompt of a new session", True
    return "gap unknown, transcript unreadable", True


def check(call):
    now = call.fake["now"] if call.fake is not None and "now" in call.fake else time.time()
    reason, long_gap = _gap_reason(call, now)
    if not long_gap:
        return None
    if call.fake is not None:
        health = call.fake.get("health", probe.DOWN)
    else:
        health = probe.check_health(HEALTH_PORT, HEALTH_PATH, SERVICE_MARKER, HEALTH_DEADLINE_S)
    if health == probe.UP:
        return None
    detail = {probe.FOREIGN: _FOREIGN_TEXT, probe.UNHEALTHY: _UNHEALTHY_TEXT}.get(health, _DOWN_TEXT)
    return "%s; %s" % (reason, detail)


def advice(evidence):
    """The text added to the model's context for a hit."""
    text = MESSAGE.replace("{evidence}", evidence)
    if _FOREIGN_TEXT in evidence:
        text += MESSAGE_FOREIGN_NOTE
    return text


# ---- self-test cases -------------------------------------------------------------------------
# Everything is faked in-process: the clock, the transcript and the health answer. The self-test
# blocks the network and fails a case that touches it.

_NOW = 1790780400.0   # a fixed "now" (2026-09-30 15:00 UTC)
_MIN = 60
_PROMPT = {"prompt": "hello again", "session_id": "s1", "transcript_path": "unused"}


def _iso(epoch):
    return datetime.datetime.fromtimestamp(epoch, datetime.timezone.utc).strftime(
        "%Y-%m-%dT%H:%M:%S.000Z")


def _entry(kind, ago_s, text="earlier", side=False, tool_result=False):
    content = ([{"type": "tool_result", "tool_use_id": "t", "content": "ok"}] if tool_result
               else [{"type": "text", "text": text}])
    return json.dumps({"type": kind, "isSidechain": side, "timestamp": _iso(_NOW - ago_s),
                       "message": {"role": kind, "content": content}})


def _raw(kind, ago_s, **fields):
    rec = {"type": kind, "isSidechain": False, "timestamp": _iso(_NOW - ago_s)}
    rec.update(fields)
    return json.dumps(rec)


_DEEP = '{"type":"user","a":' + "[" * 100000   # json.loads raises RecursionError on it


def _book(ago_s):
    return json.dumps({"type": "attachment", "timestamp": _iso(_NOW - ago_s), "attachment": {}})


def _case(must_fire, note, lines=None, health="down", **extra):
    fake = {"now": _NOW, "health": health}
    if "path" in extra:
        fake["path"] = extra["path"]
    elif "last_activity" in extra:
        fake["last_activity"] = extra["last_activity"]
    elif lines is not None:
        fake["lines"] = lines
    return (must_fire, "UserPromptSubmit", dict(_PROMPT), note, {"fake": fake})


CASES = [
    _case(True, "45 min quiet, viewer down", [_entry("assistant", 45 * _MIN)]),
    _case(True, "just over the threshold, viewer down", [_entry("assistant", 30 * _MIN + 1)]),
    _case(True, "45 min quiet, port answers as another service", [_entry("assistant", 45 * _MIN)],
          health="foreign"),
    _case(True, "first prompt of a new session (empty transcript), viewer down", []),
    _case(True, "new session with only bookkeeping entries", [_book(10), _book(5)]),
    _case(True, "gap unknown: transcript unreadable", None),
    _case(True, "recent side-chain entry does not count as conversation",
          [_entry("assistant", 2 * 60 * _MIN), _entry("assistant", 1 * _MIN, side=True)]),
    _case(True, "recent bookkeeping entry does not count as conversation",
          [_entry("assistant", 2 * 60 * _MIN), _book(1 * _MIN)]),
    _case(True, "this prompt already recorded 1 s ago, earlier activity 2 h back",
          [_entry("assistant", 2 * 60 * _MIN), _entry("user", 1, text="hello again")]),
    _case(True, "garbled lines are skipped, old conversation found",
          ["not json", "{", _entry("user", 50 * _MIN), "", '{"type":"user"}']),
    _case(True, "45 min quiet, the viewer answers with an error status", [_entry("assistant", 45 * _MIN)],
          health="unhealthy"),
    _case(True, "100k nested brackets in a line (RecursionError) is skipped, old entry found",
          [_entry("assistant", 2 * 60 * _MIN), _DEEP]),
    _case(True, "old entry whose message is a string (not a dict)",
          [_raw("user", 2 * 60 * _MIN, message="oops")]),
    _case(True, "old entry whose message is null and whose timestamp is fine",
          [_raw("assistant", 2 * 60 * _MIN, message=None)]),
    _case(True, "a NUL in the transcript path: unreadable, so the gap is unknown", path="a\0b"),
    _case(True, "a transcript path that does not exist: unreadable", path="no-such-dir-xyz/t.jsonl"),
    _case(False, "recent entry whose message is a string still counts as activity",
          [_entry("assistant", 2 * 60 * _MIN), _raw("user", 1 * _MIN, message="oops")]),
    _case(False, "recent valid entry after a RecursionError line", [_entry("assistant", 1 * _MIN), _DEEP]),
    _case(False, "45 min quiet but the viewer is up", [_entry("assistant", 45 * _MIN)], health="up"),
    _case(False, "5 min gap, viewer down", [_entry("assistant", 5 * _MIN)]),
    _case(False, "just under the threshold, viewer down", [_entry("assistant", 30 * _MIN - 1)]),
    _case(False, "first prompt of a new session, viewer up", [], health="up"),
    _case(False, "unreadable transcript, viewer up", None, health="up"),
    _case(False, "tool result 1 min ago counts as activity",
          [_entry("assistant", 2 * 60 * _MIN), _entry("user", 1 * _MIN, tool_result=True)]),
    _case(False, "same prompt text sent 20 min ago is activity, not the current prompt",
          [_entry("user", 20 * _MIN, text="hello again")]),
    _case(False, "transcript timestamp in the future (clock skew), viewer down",
          [_entry("assistant", -10 * _MIN)]),
    _case(False, "valid recent entry after garbled lines", ["not json", _entry("assistant", 1 * _MIN)]),
    _case(False, "replay form: last_activity given and recent", last_activity=_NOW - 60),
    (False, "Bash", {"command": "echo hi"}, "a tool call is not a prompt", {"fake": {"now": _NOW}}),
]
