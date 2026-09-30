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
    """(call, [(rule, evidence), ...]) for one hook payload. Never logs."""
    call = calls.classify(payload)
    return call, evaluate_call(call, rules)


def process(payload, call=None, out=None):
    """Evaluate one hook payload, log its hits and write the response.

    A failing log write must never swallow the response: a reminder, or a deny in ENFORCE mode,
    is still delivered, and the failure goes to the error log (which is itself best effort).
    `call` lets the self-test pass a Call it has faked; production passes only the payload.
    """
    call = call or calls.classify(payload)
    hits = evaluate_call(call)
    if not hits:
        return
    root = call.root
    for rule, evidence in hits:
        try:
            output.log_hit(root, payload, rule, evidence)
        except Exception:
            output.log_error(root)
    if payload.get("hook_event_name") == calls.PROMPT_EVENT:
        output.respond_prompt(hits, out=out)
    else:
        output.respond(hits, out=out)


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
            process(payload)
    except Exception:
        # Fail open: record the error and let the tool call through.
        output.log_error(paths.project_root(payload if isinstance(payload, dict) else None))
    sys.exit(0)
