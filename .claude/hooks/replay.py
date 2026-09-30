"""Replay the project's past tool calls through the rules and count what would have fired.

    python .claude/hooks/replay.py [--dir DIR] [--rule ID] [--samples N] [--all]

DIR defaults to ~/.claude/projects/<slug of CLAUDE_PROJECT_DIR> and is searched recursively
(sub-agent transcripts included). Nothing is logged; output is ASCII.
"""

import argparse
import collections
import glob
import json
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from hooklib import paths, registry, runner  # noqa: E402


def _ascii(text, limit=220):
    text = " ".join(str(text).split())
    if len(text) > limit:
        text = text[:limit] + "..."
    return text.encode("ascii", "backslashreplace").decode("ascii")


def tool_calls(path):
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
                    yield lineno, rec.get("timestamp") or "", block.get("name"), block.get("input")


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
        for lineno, ts, tool, tool_input in tool_calls(path):
            n_calls += 1
            by_tool[tool] += 1
            t0 = time.perf_counter()
            _call, found = runner.evaluate({"tool_name": tool, "tool_input": tool_input}, rules)
            dt = (time.perf_counter() - t0) * 1000.0
            total += dt
            worst = max(worst, dt)
            for rule, evidence in found:
                hits[rule.ID].append((ts, os.path.basename(path), lineno, tool, evidence, tool_input))

    print("replay: %d transcript(s) under %s" % (len(files), _ascii(tdir, 400)))
    print("tool calls scanned: %d (%s)" % (n_calls, ", ".join(
        "%s %d" % (t, c) for t, c in by_tool.most_common())))
    print("evaluate time: %.3f ms avg, %.3f ms max" % (total / max(n_calls, 1), worst))
    for rule in rules:
        rows = hits.get(rule.ID, [])
        since = getattr(rule, "SINCE", "")
        after = [r for r in rows if since and r[0] >= since]
        print("")
        print("rule %s: %d hit(s)%s" % (rule.ID, len(rows),
              " (%d on/after %s)" % (len(after), since) if since else ""))
        shown = rows if args.all else rows[:args.samples]
        for ts, fname, lineno, tool, evidence, tool_input in shown:
            print("  %s %s:%d %s | %s" % (ts or "-", fname[:12], lineno, tool, _ascii(evidence, 90)))
            print("      " + _ascii(json.dumps(tool_input, ensure_ascii=True)))
        if len(shown) < len(rows):
            print("  ... %d more (use --all)" % (len(rows) - len(shown)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
