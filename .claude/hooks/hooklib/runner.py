"""evaluate() and the fail-open main() shared by every entry point."""

import json
import os
import sys

from . import calls, config, output, paths, registry


def evaluate_call(call, rules=None):
    """[(rule, evidence), ...] for an already classified Call. Never logs."""
    if not call.actions:
        return []
    if rules is None:
        rules, _errors = registry.load_rules()
    hits = []
    for rule in rules:
        if not call.actions.intersection(rule.ACTIONS):
            continue
        evidence = rule.check(call)
        if evidence:
            hits.append((rule, evidence))
    return hits


def evaluate(payload, rules=None):
    """(call, [(rule, evidence), ...]) for one PreToolUse payload. Never logs."""
    call = calls.classify(payload)
    return call, evaluate_call(call, rules)


def main(argv=None):
    argv = sys.argv[1:] if argv is None else argv
    if "--self-test" in argv:
        from . import selftest
        sys.exit(selftest.run())
    if os.environ.get(config.DISABLE_ENV) == "1":
        sys.exit(0)
    payload = {}
    try:
        raw = sys.stdin.buffer.read().decode("utf-8", "replace")
        payload = json.loads(raw) if raw.strip() else {}
        if isinstance(payload, dict):
            _call, hits = evaluate(payload)
            if hits:
                root = paths.project_root(payload)
                for rule, evidence in hits:
                    output.log_hit(root, payload, rule, evidence)
                output.respond(hits)
    except Exception:
        # Fail open: record the error and let the tool call through.
        output.log_error(paths.project_root(payload if isinstance(payload, dict) else None))
    sys.exit(0)
