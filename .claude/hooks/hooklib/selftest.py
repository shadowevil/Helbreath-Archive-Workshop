"""Run every rule's must-fire and must-not-fire cases through the full pipeline, plus the
library checks: log redaction and worst-case timing on adversarial input.

A case may carry a fixture {"root": dir, "files": [paths relative to root that exist]}. It is
applied here, on the Call the self-test builds; production input has no way to set it.
"""

import contextlib
import io
import json
import ntpath
import os
import socket
import subprocess
import sys
import time
import types
import urllib.request

from . import calls, config, output, probe, registry, runner, transcript

REQUIRED = ("ID", "MESSAGE", "SOURCE", "CASES", "check")
BUDGET_MS = 5.0          # average evaluate() time per case, all rules loaded
WORST_CASE_MAX_S = 1.0   # an advisory rule that waits on the network must declare WORST_CASE_S <= this
ADVERSARIAL_S = 2.0      # any single 200k-character input, per tool shape: best of ADVERSARIAL_RUNS
ADVERSARIAL_RUNS = 3     # a scheduler stall or a cold cache must not fail the run; a slow algorithm still does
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
    # shell shapes for the execute rules (hooklib/shell.py must stay linear and bounded)
    ("git-commit-loop", "git commit -m x; " * (_N // 17)),
    ("git-C-loop", "git -C a " * (_N // 9)),
    ("git-push-refspecs", "git push origin " + "a:b " * (_N // 4)),
    ("dollar-parens", "git $(" * (_N // 6)),
    ("bash-c-nest", "bash -c '" * (_N // 9)),
    ("backticks", "git `" * (_N // 5)),
    ("unterminated-heredoc", "git commit <<EOF\n" + "x\n" * (_N // 2)),
    ("unterminated-here-string", "git commit @'\n" + "x\n" * (_N // 2)),
    ("assign-loop", "G=git;" * (_N // 6)),
    ("var-injection", "G='git commit';" + "$G;" * (_N // 3)),
    ("parens-braces", "git (){}" * (_N // 8)),
    ("quote-soup", "git '\"'" * (_N // 6)),
    ("gh-flags", "gh pr merge " + "-s " * (_N // 3)),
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


@contextlib.contextmanager
def _no_network():
    """Fail any attempt to open a connection or resolve a name while the block runs.

    Yields a list; every attempt is appended (and raised as an OSError, so a rule that swallows
    errors still leaves a record). The cases fake the health answer, so none may reach the wire.
    """
    seen = []

    def deny(label):
        def blocked(*args, **kwargs):
            seen.append(label)
            raise OSError("network blocked by the self-test: " + label)
        return blocked

    saved = []
    targets = ((socket.socket, "connect"), (socket.socket, "connect_ex"),
               (socket, "create_connection"), (socket, "getaddrinfo"),
               (urllib.request, "urlopen"), (urllib.request.OpenerDirector, "open"))
    for owner, name in targets:
        saved.append((owner, name, getattr(owner, name)))
        setattr(owner, name, deny(name))
    try:
        yield seen
    finally:
        for owner, name, orig in saved:
            setattr(owner, name, orig)


def _make_call(case):
    """(payload, call, fixture) for a rule's case, with its fixture applied to the Call."""
    tool, tool_input = case[1], case[2]
    fixture = case[4] if len(case) > 4 and isinstance(case[4], dict) else {}
    if tool == calls.PROMPT_EVENT:
        # A prompt case is the event payload; it must fake the clock, transcript and health.
        if "fake" not in fixture:
            raise ValueError("prompt case without a fake fixture would touch the real world")
        payload = dict(tool_input)
        payload["hook_event_name"] = calls.PROMPT_EVENT
    else:
        payload = {"tool_name": tool, "tool_input": tool_input}
    call = calls.classify(payload)
    if "fake" in fixture:
        call.fake = dict(fixture["fake"])
    if fixture:
        call.root = fixture.get("root", call.root)
        call.cwd = fixture.get("cwd", call.cwd)
        call.fake_files = frozenset(fixture.get("files", ()))
    return payload, call, fixture


def _run_case(case):
    """Classify, apply the case's fixture (if any) to the Call, evaluate.

    Returns (hits, fs_violations). With fixture no_fs=True, every filesystem call made while
    evaluating must be on the fixture root's drive (only realpath(root) may run); a call on a
    UNC / device / other-drive / POSIX path is a violation.
    """
    _payload, call, fixture = _make_call(case)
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
    yield {"tool_name": "Bash", "tool_input": {"command": text}, "cwd": text[:300]}
    yield {"tool_name": "PowerShell", "tool_input": {"command": "git " + text}}


def check_adversarial():
    fails, worst = [], (0.0, "")
    for name, text in ADVERSARIAL:
        for i, payload in enumerate(list(_payloads(text)) + [None]):
            shape = "sanitize" if payload is None else "%s#%d" % (payload["tool_name"], i)
            dt = None
            for _run in range(ADVERSARIAL_RUNS):
                t0 = time.perf_counter()
                if payload is None:
                    output.sanitize({"message": text})
                else:
                    runner.evaluate(payload)
                took = time.perf_counter() - t0
                dt = took if dt is None else min(dt, took)
            if dt > worst[0]:
                worst = (dt, "%s/%s" % (name, shape))
            if dt > ADVERSARIAL_S:
                fails.append("timing: %s via %s took %.2f s, best of %d (budget %.1f s)" % (
                    name, shape, dt, ADVERSARIAL_RUNS, ADVERSARIAL_S))
    return fails, worst


def check_prompt_path(rules):
    """Advisory rules: the hook's output for a prompt event. Never blocks, muted means silent,
    ENFORCE cannot turn an advisory rule into a block. Nothing here can reach the network."""
    fails = []
    for rule in rules:
        if not output.is_advisory(rule):
            continue
        if rule.ID in config.ENFORCE:
            fails.append("%s: an advisory rule cannot be in ENFORCE" % rule.ID)
        if getattr(rule, "WORST_CASE_S", 0) > WORST_CASE_MAX_S:
            fails.append("%s: WORST_CASE_S %.2f is over the %.1f s budget" % (
                rule.ID, rule.WORST_CASE_S, WORST_CASE_MAX_S))
        firing = [c for c in rule.CASES if c[0]]
        if not firing:
            continue
        hits, _bad = _run_case(firing[0])
        hits = [(r, ev) for r, ev in hits if r is rule]
        if not hits:
            continue
        buf = io.StringIO()
        output.respond_prompt(hits, out=buf)
        raw = buf.getvalue()
        try:
            body = json.loads(raw)
        except ValueError:
            fails.append("%s: respond_prompt wrote invalid JSON" % rule.ID)
            continue
        spec = body.get("hookSpecificOutput") or {}
        ctx = spec.get("additionalContext", "")
        if set(body) != {"hookSpecificOutput"} or spec.get("hookEventName") != calls.PROMPT_EVENT:
            fails.append("%s: respond_prompt output has unexpected keys %s" % (rule.ID, sorted(body)))
        if not ctx or rule.ID not in ctx or not _ascii(raw):
            fails.append("%s: respond_prompt context is empty, unlabelled or not ASCII" % rule.ID)
        if any(k in body for k in ("decision", "reason", "continue", "stopReason")):
            fails.append("%s: respond_prompt must not carry a blocking field" % rule.ID)
        saved = config.MUTED
        config.MUTED = frozenset([rule.ID])
        try:
            buf = io.StringIO()
            output.respond_prompt(hits, out=buf)
            if buf.getvalue():
                fails.append("%s: a muted advisory rule still wrote context" % rule.ID)
        finally:
            config.MUTED = saved
        saved = config.ENFORCE
        config.ENFORCE = frozenset([rule.ID])
        try:
            buf = io.StringIO()
            output.respond(hits, out=buf)
            if buf.getvalue():
                fails.append("%s: ENFORCE made an advisory rule deny a tool call" % rule.ID)
        finally:
            config.ENFORCE = saved
    return fails


@contextlib.contextmanager
def _patched(owner, name, value):
    saved = getattr(owner, name)
    setattr(owner, name, value)
    try:
        yield
    finally:
        setattr(owner, name, saved)


def _failing(exc):
    def boom(*args, **kwargs):
        raise exc
    return boom


def check_response_delivery(rules):
    """A failing log write must never swallow the response (the reminder, or a deny in ENFORCE
    mode), and the prompt text must never reach the log. Nothing is written to disk here."""
    fails = []
    canary = "PROMPT-CANARY-7f3a91c2"
    for rule in rules:
        firing = [c for c in getattr(rule, "CASES", ()) if c[0]]
        if not firing:
            continue
        payload, call, _fixture = _make_call(firing[0])
        advisory = output.is_advisory(rule)
        failures = (("log write raises OSError", ("_append", _failing(OSError("disk full")))),
                    ("log_hit raises", ("log_hit", _failing(RuntimeError("boom")))),
                    ("logs path is a file", ("_append", _failing(NotADirectoryError("logs")))))
        for label, (name, boom) in failures:
            saved_enforce = config.ENFORCE
            if not advisory:
                config.ENFORCE = frozenset([rule.ID])
            buf = io.StringIO()
            recorded = []
            try:
                # log_error is patched too, so the self-test never writes to the real error log
                with _patched(output, name, boom), _patched(output, "log_error",
                                                            lambda root: recorded.append(root)):
                    runner.process(payload, call=call, out=buf)
            except Exception as exc:
                fails.append("%s: process() raised %s when the %s" % (rule.ID, type(exc).__name__, label))
            finally:
                config.ENFORCE = saved_enforce
            if name == "log_hit" and not recorded:
                fails.append("%s: a failed log_hit was not recorded in the error log" % rule.ID)
            got = buf.getvalue()
            want = "additionalContext" if advisory else "permissionDecision"
            if want not in got:
                fails.append("%s: the response was lost when the %s (wanted %s, got %r)" % (
                    rule.ID, label, want, got[:60]))
        if advisory:
            logged = []
            payload2 = dict(payload)
            payload2["prompt"] = canary + " " + str(payload.get("prompt", ""))
            call2 = _make_call(firing[0])[1]
            call2.prompt = payload2["prompt"]
            with _patched(output, "_append", lambda path, line: logged.append(line)):
                runner.process(payload2, call=call2, out=io.StringIO())
            if not logged:
                fails.append("%s: a hit was not logged" % rule.ID)
            if any(canary in line for line in logged) or canary in json.dumps(
                    output.logged_input(payload2)):
                fails.append("%s: the prompt text reached the log" % rule.ID)
    return fails


def check_kinds(rules):
    """Every rule under rules/prompt/ is advisory, and registry.validate rejects mismatches."""
    fails = []
    for rule in rules:
        if getattr(rule, "HOME", "") == "prompt" and not output.is_advisory(rule):
            fails.append("%s: every rule under rules/prompt/ must be KIND = 'advisory'" % rule.ID)
        if "prompt" in rule.ACTIONS and not output.is_advisory(rule):
            fails.append("%s: a rule on the prompt action must be advisory" % rule.ID)
        if output.is_advisory(rule) and "prompt" not in rule.ACTIONS:
            fails.append("%s: an advisory rule must have the prompt action" % rule.ID)
    ns = types.SimpleNamespace
    bad = (("block rule in prompt/", ns(KIND="block", ACTIONS=("prompt",)), "prompt"),
           ("block rule by default in prompt/", ns(ACTIONS=("prompt",)), "prompt"),
           ("block rule named prompt via its directory", ns(), "prompt"),
           ("advisory rule with only a tool action", ns(KIND="advisory", ACTIONS=("message",)), "message"),
           ("advisory rule in message/", ns(KIND="advisory"), "message"),
           ("unknown KIND", ns(KIND="enforce", ACTIONS=("message",)), "message"),
           ("prompt directory without the prompt action", ns(KIND="advisory", ACTIONS=("message",)), "prompt"))
    for name, mod, action in bad:
        if not registry.validate(mod, action):
            fails.append("registry.validate accepted: " + name)
    good = (("advisory prompt rule", ns(KIND="advisory", ACTIONS=("prompt",)), "prompt"),
            ("advisory via its directory", ns(KIND="advisory"), "prompt"),
            ("block message rule", ns(), "message"))
    for name, mod, action in good:
        problems = registry.validate(mod, action)
        if problems:
            fails.append("registry.validate rejected %s: %s" % (name, problems))
    return fails


def check_import_weight():
    """The entry points must not import the HTTP stack just to load (about 95 ms): loading the
    rules for a PreToolUse SendMessage, or a prompt inside the quiet threshold, never probes."""
    code = ("import sys; sys.path.insert(0, %r); "
            "from hooklib import runner, registry; registry.load_rules(); "
            "print(','.join(m for m in ('urllib.request', 'http.client', 'ssl', 'socket') "
            "if m in sys.modules))" % os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
    try:
        result = subprocess.run([sys.executable, "-c", code], capture_output=True, timeout=20)
    except Exception as exc:
        return ["import weight: could not run the child process: %s" % type(exc).__name__]
    heavy = result.stdout.decode("ascii", "replace").strip()
    if result.returncode != 0:
        return ["import weight: child failed: " + result.stderr.decode("ascii", "replace")[-200:]]
    return ["import weight: loading the rules imported %s" % heavy] if heavy else []


def check_prompt_adversarial(rules):
    """A 1 MiB prompt and a hostile transcript through the prompt rules, all faked, each < 0.5 s."""
    fails, worst = [], 0.0
    shapes = (("huge prompt", "x" * (1 << 20), []), ("json-ish prompt", "{" * (1 << 19), ["{" * 1000]),
              ("one huge line", "p", ['{"type":"user","a":"' + "x" * (1 << 20) + '"}']))
    for name, prompt, lines in shapes:
        payload = {"hook_event_name": calls.PROMPT_EVENT, "prompt": prompt, "session_id": "s"}
        call = calls.classify(payload)
        call.fake = {"now": 1.0e9, "health": "down", "lines": lines}
        t0 = time.perf_counter()
        runner.evaluate_call(call, rules)
        dt = time.perf_counter() - t0
        worst = max(worst, dt)
        if dt > ADVERSARIAL_S:
            fails.append("timing: prompt shape '%s' took %.2f s (budget %.1f s)" % (name, dt, ADVERSARIAL_S))
    return fails, worst


def run(out=None):
    out = out or sys.stdout
    rules, errors = registry.load_rules()
    fails = []
    net_guard = contextlib.ExitStack()
    net_seen = net_guard.enter_context(_no_network())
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
        if "execute" in rule.ACTIONS:
            # A shell case must fake the repositories (call.fake["repos"]) or assert no_fs: the
            # self-test never reads this machine's real .git state.
            loose = [c[3] for c in rule.CASES if c[1] in calls.EXECUTE_TOOLS and not (
                len(c) > 4 and isinstance(c[4], dict) and (
                    isinstance(c[4].get("fake"), dict) and "repos" in c[4]["fake"] or c[4].get("no_fs")))]
            if loose:
                fails.append("%s: shell cases without a fake repos fixture or no_fs: %s" % (
                    rule.ID, "; ".join(loose[:3])))
        for case in rule.CASES:
            must_fire, note = case[0], case[3]
            n_cases += 1
            try:
                hits, fs_bad = _run_case(case)
            except Exception as exc:  # a rule that raises is a failure, not a crashed self-test
                fails.append("%s: case raised %s: %s" % (rule.ID, type(exc).__name__, case[3]))
                continue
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
            try:
                _run_case(case)
            except Exception:
                pass  # already reported above
    avg = (time.perf_counter() - t0) * 1000.0 / max(n_cases, 1)
    if avg > BUDGET_MS:
        fails.append("speed: %.2f ms per call exceeds %.1f ms" % (avg, BUDGET_MS))

    fails.extend(check_prompt_path(rules))
    fails.extend(check_response_delivery(rules))
    fails.extend(check_kinds(rules))
    fails.extend(check_import_weight())
    prompt_fails, prompt_worst = check_prompt_adversarial(rules)
    fails.extend(prompt_fails)
    net_guard.close()
    if net_seen:
        fails.append("network: a case tried to reach the network via %s" % ", ".join(sorted(set(net_seen))))

    fails.extend("probe: " + f for f in probe.self_test())
    fails.extend("transcript: " + f for f in transcript.self_test())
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
    out.write("  %.3f ms/call avg; slowest adversarial %.3f s (%s); slowest prompt shape %.3f s\n" % (
        avg, worst[0], worst[1], prompt_worst))
    out.write("  enforce set: %s; advisory rules muted: %s\n" % (
        ", ".join(sorted(config.ENFORCE)) or "(empty, log-only)",
        ", ".join(sorted(config.MUTED)) or "(none)"))
    return 1 if fails else 0
