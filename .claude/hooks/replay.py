"""Replay the project's past tool calls through the rules and count what would have fired.

    python .claude/hooks/replay.py [--dir DIR] [--rule ID] [--samples N] [--all]

Shell rules (Bash/PowerShell, rules/execute/) are replayed with the branch the transcript recorded
for each call (`gitBranch`) and the call's own cwd, against CLAUDE_PROJECT_DIR as the project repo.
Set CLAUDE_PROJECT_DIR to the project when replaying a staged copy of the hooks.

DIR defaults to ~/.claude/projects/<slug of CLAUDE_PROJECT_DIR> and is searched recursively
(sub-agent transcripts included) for tool calls. Prompt rules (UserPromptSubmit) are replayed on
the top-level session files only: every prompt is fed to them with the clock set to the prompt's
own timestamp, the gap taken from the previous conversation entry, and the health answer assumed
DOWN, so the count is "prompts that would have triggered a check, if the viewer was down".
Nothing is logged and the network is never touched; output is ASCII.
"""

import argparse
import collections
import glob
import json
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from hooklib import calls, paths, registry, runner, transcript  # noqa: E402

GAP_BUCKETS = (5 * 60, 15 * 60, 30 * 60, 60 * 60, 6 * 3600)


def _ascii(text, limit=220):
    text = " ".join(str(text).split())
    if len(text) > limit:
        text = text[:limit] + "..."
    return text.encode("ascii", "backslashreplace").decode("ascii")


def tool_calls(path):
    """(lineno, timestamp, tool, tool_input, cwd, git branch) for each tool call. cwd and the
    branch are the session's own at that moment; the shell rules replay with them."""
    with open(path, encoding="utf-8", errors="replace") as fh:
        for lineno, line in enumerate(fh, 1):
            try:
                rec = json.loads(line)
            except ValueError:
                continue
            if rec.get("type") != "assistant":
                continue
            content = (rec.get("message") or {}).get("content")
            if not isinstance(content, list):
                continue
            for block in content:
                if isinstance(block, dict) and block.get("type") == "tool_use":
                    yield (lineno, rec.get("timestamp") or "", block.get("name"), block.get("input"),
                           rec.get("cwd"), rec.get("gitBranch"))


def _prompt_kind(rec):
    """'human', 'peer', 'task-notification' or None when the entry is not a prompt at all."""
    if rec.get("type") != "user" or rec.get("isSidechain"):
        return None
    content = (rec.get("message") or {}).get("content")
    if isinstance(content, list) and any(
            isinstance(b, dict) and b.get("type") == "tool_result" for b in content):
        return None
    origin = rec.get("origin")
    if isinstance(origin, dict):
        return origin.get("kind") or "other"
    return None if rec.get("isMeta") else "human"


def prompt_events(path):
    """(lineno, epoch, kind, text, previous conversation epoch | None) for each prompt."""
    previous = None
    with open(path, encoding="utf-8", errors="replace") as fh:
        for lineno, line in enumerate(fh, 1):
            try:
                rec = json.loads(line)
            except ValueError:
                continue
            if not isinstance(rec, dict) or rec.get("type") not in ("user", "assistant"):
                continue
            if rec.get("isSidechain"):
                continue
            ts = transcript.parse_ts(rec.get("timestamp"))
            if ts is None:
                continue
            kind = _prompt_kind(rec)
            if kind:
                content = (rec.get("message") or {}).get("content")
                text = content if isinstance(content, str) else transcript._prompt_text(rec)
                yield lineno, ts, kind, text, previous
            previous = ts


def replay_prompts(tdir, rules):
    """Print the prompt-rule replay. Returns nothing; all output is ASCII."""
    prompt_rules = [r for r in rules if "prompt" in r.ACTIONS]
    files = sorted(glob.glob(os.path.join(tdir, "*.jsonl")))
    kinds = collections.Counter()
    buckets = collections.Counter()
    firsts = 0
    gaps = []
    hits = collections.defaultdict(list)
    for path in files:
        for lineno, ts, kind, text, previous in prompt_events(path):
            kinds[kind] += 1
            if previous is None:
                firsts += 1
            else:
                gap = max(0.0, ts - previous)
                gaps.append(gap)
                for limit in GAP_BUCKETS:
                    if gap >= limit:
                        buckets[limit] += 1
            payload = {"hook_event_name": calls.PROMPT_EVENT, "prompt": text, "session_id": "replay"}
            call = calls.classify(payload)
            call.fake = {"now": ts, "health": "down", "last_activity": previous}
            for rule, evidence in runner.evaluate_call(call, prompt_rules):
                hits[rule.ID].append((kind, os.path.basename(path), lineno, ts, evidence))
    gaps.sort()
    print("")
    print("prompt replay: %d top-level transcript(s), %d prompt(s) (%s)" % (
        len(files), sum(kinds.values()), ", ".join("%s %d" % kv for kv in kinds.most_common())))
    print("  first prompt of a session: %d" % firsts)
    if gaps:
        print("  gap before a later prompt: median %.0f s, max %.0f s, %d gap(s)" % (
            gaps[len(gaps) // 2], gaps[-1], len(gaps)))
        print("  gaps at or over: " + ", ".join(
            "%d min: %d" % (limit // 60, buckets[limit]) for limit in GAP_BUCKETS))
    for rule in prompt_rules:
        rows = hits.get(rule.ID, [])
        print("  rule %s (threshold %d min, viewer assumed down): %d prompt(s) would trigger" % (
            rule.ID, getattr(rule, "GAP_THRESHOLD_S", 0) // 60, len(rows)))
        for kind, fname, lineno, ts, evidence in rows[:10]:
            when = transcript_time(ts)
            print("    %s %s:%d %s | %s" % (when, fname[:12], lineno, kind, _ascii(evidence, 90)))


def transcript_time(epoch):
    import datetime
    return datetime.datetime.fromtimestamp(epoch, datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--dir", default=None, help="transcript directory (recursive)")
    ap.add_argument("--rule", default=None, help="only this rule id")
    ap.add_argument("--samples", type=int, default=10, help="hits printed per rule")
    ap.add_argument("--all", action="store_true", help="print every hit")
    args = ap.parse_args(argv)

    tdir = args.dir or paths.transcripts_dir(paths.project_root())
    files = sorted(glob.glob(os.path.join(tdir, "**", "*.jsonl"), recursive=True))
    rules, errors = registry.load_rules()
    for err in errors:
        print("LOAD ERROR " + _ascii(err))
    if args.rule:
        rules = [r for r in rules if r.ID == args.rule]

    by_tool = collections.Counter()
    hits = collections.defaultdict(list)
    n_calls, worst, total = 0, 0.0, 0.0
    for path in files:
        for lineno, ts, tool, tool_input, cwd, branch in tool_calls(path):
            n_calls += 1
            by_tool[tool] += 1
            t0 = time.perf_counter()
            call = calls.classify({"tool_name": tool, "tool_input": tool_input,
                                   "cwd": cwd if isinstance(cwd, str) else ""})
            if "execute" in call.actions and isinstance(branch, str):
                # The branch the session was on when it issued the call (the transcript records it);
                # every branch name counts as existing, since the refs of that day are not known.
                call.fake = {"repos": {call.root: {"branch": branch, "refs": None}}}
            found = runner.evaluate_call(call, rules)
            dt = (time.perf_counter() - t0) * 1000.0
            total += dt
            worst = max(worst, dt)
            for rule, evidence in found:
                hits[rule.ID].append((ts, os.path.basename(path), lineno, tool, evidence, tool_input))

    print("replay: %d transcript(s) under %s" % (len(files), _ascii(tdir, 400)))
    print("tool calls scanned: %d (%s)" % (n_calls, ", ".join(
        "%s %d" % (t, c) for t, c in by_tool.most_common())))
    print("evaluate time: %.3f ms avg, %.3f ms max" % (total / max(n_calls, 1), worst))
    for rule in [r for r in rules if "prompt" not in r.ACTIONS]:
        rows = hits.get(rule.ID, [])
        since = getattr(rule, "SINCE", "")
        after = [r for r in rows if since and r[0] >= since]
        print("")
        print("rule %s: %d hit(s)%s" % (rule.ID, len(rows),
              " (%d before, %d on/after %s)" % (len(rows) - len(after), len(after), since) if since else ""))
        shown = rows if args.all else rows[:args.samples]
        for ts, fname, lineno, tool, evidence, tool_input in shown:
            print("  %s %s:%d %s | %s" % (ts or "-", fname[:12], lineno, tool, _ascii(evidence, 90)))
            print("      " + _ascii(json.dumps(tool_input, ensure_ascii=True)))
        if len(shown) < len(rows):
            print("  ... %d more (use --all)" % (len(rows) - len(shown)))
    replay_prompts(tdir, rules)
    return 0


if __name__ == "__main__":
    sys.exit(main())
