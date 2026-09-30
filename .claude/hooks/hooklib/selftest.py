"""Run every rule's must-fire and must-not-fire cases through the full pipeline, plus the
library checks: log redaction and worst-case timing on adversarial input.

A case may carry a fixture {"root": dir, "files": [paths relative to root that exist]}. It is
applied here, on the Call the self-test builds; production input has no way to set it.
"""

import contextlib
import ntpath
import os
import sys
import time

from . import calls, config, output, registry, runner

REQUIRED = ("ID", "MESSAGE", "SOURCE", "CASES", "check")
BUDGET_MS = 5.0          # average evaluate() time per case, all rules loaded
ADVERSARIAL_S = 0.5      # any single 200k-character input, per tool shape
_N = 200000

ADVERSARIAL = [
    ("colons", ":" * _N),
    ("letters", "a" * _N),
    ("digits", "1" * _N),
    ("dots", "a." * (_N // 2)),
    ("dashes", "-" * _N),
    ("newlines", "x\n" * (_N // 2)),
    ("quotes", "'\"" * (_N // 2)),
    ("ids", "WB-0001 " * (_N // 8)),
    ("json-paths", "WB-0001.json " * (_N // 13)),
    ("reply-then-junk", "WB-0001 C:\\p\\WB-0001.json" + "x" * _N),
    ("backslashes", "\\" * _N),
    ("keyvals", "token=" * (_N // 6)),
    ("userinfo", "http://" + "u:" * (_N // 2)),
    ("bearer", "Bearer " * (_N // 7)),
    ("a-dash-1MiB", "a-" * (1 << 19)),
    ("0-dash-1MiB", "0-" * (1 << 19)),
]


def _ascii(text):
    try:
        text.encode("ascii")
        return True
    except UnicodeEncodeError:
        return False


_FS_FUNCS = (
    (os.path, ("realpath", "exists", "lexists", "isfile", "isdir", "samefile", "getsize")),
    (os, ("stat", "lstat", "open", "listdir", "scandir")),
)


@contextlib.contextmanager
def _record_fs():
    """Record the first argument of every filesystem call made inside the block."""
    seen, saved = [], []
    for mod, names in _FS_FUNCS:
        for name in names:
            orig = getattr(mod, name, None)
            if orig is None:
                continue

            def wrap(*args, _orig=orig, _name=name, **kwargs):
                seen.append((_name, str(args[0]) if args else ""))
                return _orig(*args, **kwargs)

            saved.append((mod, name, orig))
            setattr(mod, name, wrap)
    try:
        yield seen
    finally:
        for mod, name, orig in saved:
            setattr(mod, name, orig)


def _run_case(case):
    """Classify, apply the case's fixture (if any) to the Call, evaluate.

    Returns (hits, fs_violations). With fixture no_fs=True, every filesystem call made while
    evaluating must be on the fixture root's drive (only realpath(root) may run); a call on a
    UNC / device / other-drive / POSIX path is a violation.
    """
    tool, tool_input = case[1], case[2]
    call = calls.classify({"tool_name": tool, "tool_input": tool_input})
    fixture = case[4] if len(case) > 4 and isinstance(case[4], dict) else {}
    if fixture:
        call.root = fixture.get("root", call.root)
        call.fake_files = frozenset(fixture.get("files", ()))
    if not fixture.get("no_fs"):
        return runner.evaluate_call(call), []
    drive = ntpath.normcase(ntpath.normpath(call.root))[:2]
    with _record_fs() as seen:
        hits = runner.evaluate_call(call)
    bad = ["%s(%s)" % (n, a) for n, a in seen
           if not ntpath.normcase(ntpath.normpath(a or ".")).startswith(drive)]
    return hits, bad


def _payloads(text):
    yield {"tool_name": "SendMessage", "tool_input": {"to": "uds:x", "message": text}}
    yield {"tool_name": "SendMessage", "tool_input": {"to": "uds:x", "message": "WB-0001.json " + text}}
    yield {"tool_name": "SendMessage", "tool_input": {"to": text, "message": text}}


def check_adversarial():
    fails, worst = [], (0.0, "")
    for name, text in ADVERSARIAL:
        for i, payload in enumerate(list(_payloads(text)) + [None]):
            t0 = time.perf_counter()
            if payload is None:
                output.sanitize({"message": text})
                shape = "sanitize"
            else:
                runner.evaluate(payload)
                shape = "%s#%d" % (payload["tool_name"], i)
            dt = time.perf_counter() - t0
            if dt > worst[0]:
                worst = (dt, "%s/%s" % (name, shape))
            if dt > ADVERSARIAL_S:
                fails.append("timing: %s via %s took %.2f s (budget %.1f s)" % (
                    name, shape, dt, ADVERSARIAL_S))
    return fails, worst


def run(out=None):
    out = out or sys.stdout
    rules, errors = registry.load_rules()
    fails = []
    for err in errors:
        fails.append("load: " + err)
    seen = set()
    n_cases = 0
    n_nofs = 0
    for rule in rules:
        missing = [a for a in REQUIRED if not hasattr(rule, a)]
        if missing:
            fails.append("%s: missing %s" % (rule.__name__, ", ".join(missing)))
            continue
        if rule.ID in seen:
            fails.append("%s: duplicate id" % rule.ID)
        seen.add(rule.ID)
        if not _ascii(rule.MESSAGE):
            fails.append("%s: MESSAGE is not ASCII" % rule.ID)
        kinds = set(bool(c[0]) for c in rule.CASES)
        if kinds != {True, False}:
            fails.append("%s: needs at least one must-fire and one must-not-fire case" % rule.ID)
        for case in rule.CASES:
            must_fire, note = case[0], case[3]
            n_cases += 1
            hits, fs_bad = _run_case(case)
            fired = any(r is rule for r, _ev in hits)
            if fired != bool(must_fire):
                fails.append("%s: %s case failed: %s" % (
                    rule.ID, "must-fire" if must_fire else "must-not-fire", note))
            if fs_bad:
                fails.append("%s: filesystem touched for '%s': %s" % (
                    rule.ID, note, ", ".join(fs_bad[:3])))
            if len(case) > 4 and isinstance(case[4], dict) and case[4].get("no_fs"):
                n_nofs += 1
    for rid in config.ENFORCE:
        if rid not in seen:
            fails.append("config: ENFORCE names unknown rule %s" % rid)

    # Speed on ordinary input: every case through every rule.
    t0 = time.perf_counter()
    for rule in rules:
        for case in getattr(rule, "CASES", ()):
            _run_case(case)
    avg = (time.perf_counter() - t0) * 1000.0 / max(n_cases, 1)
    if avg > BUDGET_MS:
        fails.append("speed: %.2f ms per call exceeds %.1f ms" % (avg, BUDGET_MS))

    fails.extend(output.check_redaction())
    adv_fails, worst = check_adversarial()
    fails.extend(adv_fails)

    for f in fails:
        out.write("FAIL " + f.encode("ascii", "backslashreplace").decode("ascii") + "\n")
    out.write(
        "self-test: %d rule(s), %d case(s) (%d with a no-filesystem assertion), %d redaction "
        "case(s), %d adversarial input(s) x %d shapes, %d failure(s)\n" % (
            len(rules), n_cases, n_nofs, len(output.REDACTION_CASES), len(ADVERSARIAL),
            len(list(_payloads(""))) + 1, len(fails)))
    out.write("  %.3f ms/call avg; slowest adversarial %.3f s (%s); enforce set: %s\n" % (
        avg, worst[0], worst[1], ", ".join(sorted(config.ENFORCE)) or "(empty, log-only)"))
    return 1 if fails else 0
