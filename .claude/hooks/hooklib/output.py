"""Hit log, redaction and the log-only / enforce decision. Everything written is ASCII.

Redaction runs on the raw strings of tool_input BEFORE serialising (so JSON escaping cannot
hide a quote from the patterns), and the logs rotate at MAX_LOG_BYTES to a single .1 file.
"""

import datetime
import json
import os
import re
import sys
import traceback

from . import config, paths

MAX_LOG_BYTES = 1 << 20
MASK = "<redacted>"

_KEYS = (r"[\w-]{0,32}(?:token|secret|passw(?:or)?d|pwd|api[_-]?key|apikey|access[_-]?key|"
         r"session(?:id)?|sid|cookie|auth(?:orization)?|credentials?)|key")
_REDACT = (
    # scheme://user:password@host
    (re.compile(r"(?i)(\b[a-z][a-z0-9+.-]{0,15}://[^\s/@:'\"]{1,64}:)[^\s/@'\"]{1,256}@"),
     r"\1" + MASK + "@"),
    # curl -u user:password, --user, --proxy-user
    (re.compile(r"(?i)((?:^|\s)(?:-u|--user|-U|--proxy-user)\s{0,8}['\"]?[^\s:'\"]{1,64}:)"
                r"[^\s'\"]{1,256}"), r"\1" + MASK),
    # Authorization schemes: Bearer x, Basic x, Digest x
    (re.compile(r"(?i)\b(bearer|basic|digest|negotiate)(\s{1,8})[A-Za-z0-9._~+/=-]{4,}"),
     r"\1\2" + MASK),
    # key/value: token=x, "token": "x", $env:API_TOKEN="x", ?key=x, Cookie: session=x
    (re.compile(r"(?i)(\b(?:" + _KEYS + r")\b['\"]?\s{0,4}[:=]\s{0,4}['\"]?)"
                r"(?:(?:bearer|basic)\s{1,8})?[^\s'\"&;,}\])]{1,512}"), r"\1" + MASK),
)
_RUN_RE = re.compile(r"(?<![A-Za-z0-9_\-+/=])[A-Za-z0-9_\-+/=]{24,}(?![A-Za-z0-9_\-+/=])")


def _mask_run(m):
    run = m.group(0)
    # Keep word/path-like runs (letters, '-', '_', '/' only) readable; anything carrying a
    # digit, '+' or '=' is treated as a possible secret.
    if re.search(r"[0-9+=]", run):
        return MASK
    return run


def redact(text):
    for rx, repl in _REDACT:
        text = rx.sub(repl, text)
    return _RUN_RE.sub(_mask_run, text)


MAX_FIELD = 4096   # strings are cut to this BEFORE redaction (the log keeps 600 chars anyway)
KEEP_KEYS = ("to",)  # top-level tool_input fields logged verbatim: the address is not a secret


def sanitize(value, _depth=0):
    """Deep copy of a JSON-like value with every string truncated, then redacted.

    Top-level KEEP_KEYS (the SendMessage 'to' address) are kept as-is, only truncated.
    """
    if _depth > 16:
        return MASK
    if isinstance(value, str):
        return redact(value[:MAX_FIELD])
    if isinstance(value, dict):
        return {str(k): (v[:300] if _depth == 0 and k in KEEP_KEYS and isinstance(v, str)
                         else sanitize(v, _depth + 1))
                for k, v in list(value.items())[:256]}
    if isinstance(value, (list, tuple)):
        return [sanitize(v, _depth + 1) for v in list(value)[:256]]
    return value


# Self-test data: (template, secret). {S} is replaced by the secret; after sanitize() no
# 12-character slice of the secret may survive in the serialised output.
_TOK = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4"
_B64 = "YWRtaW46c2VjcmV0cGFzc3dvcmQxMjM="
REDACTION_CASES = [
    ('$env:API_TOKEN="{S}"', _TOK),
    ("$t='{S}'", _TOK),
    ("curl -d '{{\"token\":\"{S}\"}}' http://example.test:9000/x", _TOK),
    ("curl -u admin:{S} http://example.test:9000/x", _TOK),
    ("curl 'http://example.test:9000/api?key={S}'", _TOK),
    ("curl -H 'Cookie: session={S}' http://example.test:9000/x", _TOK),
    ("curl -H 'Authorization: Basic {S}' http://example.test:9000/x", _B64),
    ("curl -H \"Authorization: Bearer {S}\" http://example.test:9000/x", _TOK),
    ("curl http://admin:{S}@example.test:9000/x", _TOK),
    ("python -c \"t = '{S}'\"", _TOK),
]


def check_redaction():
    """[failure, ...] for REDACTION_CASES."""
    fails = []
    for template, secret in REDACTION_CASES:
        raw = template.replace("{S}", secret).replace("{{", "{").replace("}}", "}")
        out = json.dumps(sanitize({"command": raw}), ensure_ascii=True)
        leaked = [secret[i:i + 12] for i in range(len(secret) - 11) if secret[i:i + 12] in out]
        if leaked:
            fails.append("redaction leaked in: " + template)
    return fails


def ascii_safe(text):
    return text.encode("ascii", "backslashreplace").decode("ascii")


def _now():
    return datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def _append(path, line):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    try:
        if os.path.getsize(path) >= MAX_LOG_BYTES:
            os.replace(path, path + ".1")
    except OSError:
        pass
    with open(path, "a", encoding="utf-8") as fh:
        fh.write(line + "\n")


def is_advisory(rule):
    return getattr(rule, "KIND", "block") == "advisory"


def mode_of(rule):
    if is_advisory(rule):
        return "muted" if rule.ID in config.MUTED else "advise"
    return "enforce" if rule.ID in config.ENFORCE else "log"


def logged_input(payload):
    """What of the payload goes in the log. A prompt is never logged, only its size."""
    if payload.get("hook_event_name") == "UserPromptSubmit":
        prompt = payload.get("prompt")
        return {"event": "UserPromptSubmit", "prompt_chars": len(prompt) if isinstance(prompt, str) else 0}
    return sanitize(payload.get("tool_input"))


def log_hit(root, payload, rule, evidence):
    raw = json.dumps(logged_input(payload), ensure_ascii=True)
    record = {
        "ts": _now(),
        "rule": rule.ID,
        "mode": mode_of(rule),
        "tool": payload.get("tool_name") or payload.get("hook_event_name"),
        "session": payload.get("session_id"),
        "evidence": ascii_safe(redact(str(evidence)[:MAX_FIELD]))[:300],
        "input": raw[:600],
    }
    _append(paths.hit_log(root), json.dumps(record, ensure_ascii=True))


def log_error(root):
    try:
        _append(paths.error_log(root), _now() + " " + ascii_safe(traceback.format_exc())[-4000:])
    except Exception:
        pass


def respond_prompt(hits, out=None):
    """UserPromptSubmit: hand advisory messages to the model as added context. Never blocks:
    there is no decision, no reason and no non-zero exit, only hookSpecificOutput."""
    lines = []
    for rule, evidence in hits:
        if is_advisory(rule) and rule.ID not in config.MUTED:
            lines.append("[%s] %s" % (rule.ID, rule.advice(evidence) if hasattr(rule, "advice")
                                      else "%s (%s)" % (rule.MESSAGE, evidence)))
    if not lines:
        return
    body = {"hookSpecificOutput": {"hookEventName": "UserPromptSubmit",
                                   "additionalContext": ascii_safe("\n".join(lines))}}
    (out or sys.stdout).write(json.dumps(body, ensure_ascii=True) + "\n")


def respond(hits, out=None):
    """Print the hook decision. Log-only hits print nothing; enforced hits deny the call."""
    enforced = [(r, ev) for r, ev in hits if r.ID in config.ENFORCE and not is_advisory(r)]
    if not enforced:
        return
    reason = " | ".join("[%s] %s" % (r.ID, r.MESSAGE) for r, _ev in enforced)
    body = {
        "hookSpecificOutput": {
            "hookEventName": "PreToolUse",
            "permissionDecision": "deny",
            "permissionDecisionReason": ascii_safe(reason),
        }
    }
    (out or sys.stdout).write(json.dumps(body, ensure_ascii=True) + "\n")
