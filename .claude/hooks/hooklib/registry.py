"""Discover rule modules: rules/<action>/<rule>.py, one module per rule.

A rule module defines:
  ID       unique rule id (str)
  MESSAGE  what the agent is told when the rule is enforced (ASCII)
  SOURCE   where the rule was stated
  CASES    [(must_fire: bool, tool_name, tool_input, note[, fixture]), ...] - at least one of
           each; fixture = {"root": dir, "files": [paths that exist]}, applied by the self-test
           to the Call it builds (production input cannot set it)
  check(call) -> evidence string when the call breaks the rule, else None
  ACTIONS  optional; defaults to (<its directory>,). Set it when a rule spans actions.
  SINCE    optional ISO date the rule took effect (replay splits hits before/after it)
  KIND     optional; "block" (default: log-only until named in config.ENFORCE, then PreToolUse
           deny) or "advisory" (never blocks; a hit is logged and advice() or MESSAGE is added
           to the model's context; config.MUTED withholds it). Advisory rules must not be in
           ENFORCE.
  advice   optional advice(evidence) -> context text for an advisory hit
  WORST_CASE_S  optional; an advisory rule that waits on the network declares its worst case,
           and the self-test requires it to be 1.0 s or less

A prompt rule (ACTIONS = ("prompt",)) has cases shaped (must_fire, "UserPromptSubmit", {prompt,
session_id, transcript_path}, note, {"fake": {...}}). The fake fixture (Call.fake) replaces the
clock ("now"), the transcript ("lines" or "last_activity") and the network ("health"): a prompt
case without one is refused, and the self-test fails any case that opens a socket.
"""

import importlib
import os

from . import paths

_CACHE = None
KINDS = ("block", "advisory")


def validate(mod, action):
    """[problem, ...] for a rule module that sits under rules/<action>/.

    A prompt rule can never block (a UserPromptSubmit hook must not), so it must be advisory, and
    an advisory rule is only ever spoken through a prompt, so it must act on it. A rule that fails
    is not loaded, and the self-test reports why.
    """
    kind = getattr(mod, "KIND", "block")
    actions = tuple(getattr(mod, "ACTIONS", None) or (action,))
    problems = []
    if kind not in KINDS:
        problems.append("KIND %r is neither 'block' nor 'advisory'" % (kind,))
    if "prompt" in actions and kind != "advisory":
        problems.append("a rule on the prompt action must be KIND = 'advisory' (a prompt is never blocked)")
    if kind == "advisory" and "prompt" not in actions:
        problems.append("an advisory rule must have the prompt action (nothing else delivers its message)")
    if action == "prompt" and "prompt" not in actions:
        problems.append("a rule under rules/prompt/ must include the prompt action")
    return problems


def load_rules():
    """(rules, errors). A module that fails to import is reported, never fatal."""
    global _CACHE
    if _CACHE is not None:
        return _CACHE
    rules, errors = [], []
    base = paths.RULES_DIR
    for action in sorted(os.listdir(base)) if os.path.isdir(base) else []:
        d = os.path.join(base, action)
        if not os.path.isdir(d) or action.startswith(("_", ".")):
            continue
        for fn in sorted(os.listdir(d)):
            if not fn.endswith(".py") or fn.startswith("_"):
                continue
            name = "rules.%s.%s" % (action, fn[:-3])
            try:
                mod = importlib.import_module(name)
                problems = validate(mod, action)
                if problems:
                    errors.append("%s: %s" % (name, "; ".join(problems)))
                    continue
                mod.ACTIONS = tuple(getattr(mod, "ACTIONS", None) or (action,))
                mod.HOME = action
                rules.append(mod)
            except Exception as exc:  # a broken rule must not take the others down
                errors.append("%s: %s: %s" % (name, type(exc).__name__, exc))
    _CACHE = (rules, errors)
    return _CACHE
