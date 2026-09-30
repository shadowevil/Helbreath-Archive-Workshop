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
"""

import importlib
import os

from . import paths

_CACHE = None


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
                mod.ACTIONS = tuple(getattr(mod, "ACTIONS", None) or (action,))
                mod.HOME = action
                rules.append(mod)
            except Exception as exc:  # a broken rule must not take the others down
                errors.append("%s: %s: %s" % (name, type(exc).__name__, exc))
    _CACHE = (rules, errors)
    return _CACHE
