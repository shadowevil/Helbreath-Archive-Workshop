"""When did the conversation last do anything?  Reads a session transcript from the END.

last_activity() returns the timestamp of the newest 'user' or 'assistant' entry in the main
conversation (not a sub-agent side chain). Everything else in the transcript (attachments,
queue operations, titles, snapshots) is bookkeeping, not conversation.

The transcript is JSONL and single lines can be large (attachments carry whole system
reminders), so the file is read backwards in blocks of START_BYTES, then 4x, 4x, ... with the
TOTAL read capped at MAX_BYTES (8 MiB). Every byte is read and scanned once: a line that straddles
a block edge is carried into the next block, never parsed in halves. If the newest MAX_BYTES hold no
conversation entry the gap is unknown (UNREADABLE). Nothing is ever written.

Nothing in a transcript may break the caller. A line that does not parse (or parses into the wrong
shape, or is nested deep enough to raise RecursionError) is skipped; anything else that goes wrong
(a bad path, a NUL in it, a read error) makes the whole transcript UNREADABLE, which the rule treats
as "gap unknown" and checks anyway.

Claude Code documents that the prompt that fires UserPromptSubmit is not yet in the transcript.
As a guard against that changing, a newest entry that is this very prompt, written within
JUST_WRITTEN_S of now, is skipped.
"""

import datetime
import json
import os
import re

START_BYTES = 256 * 1024
MAX_BYTES = 8 * 1024 * 1024   # total bytes read, however many blocks it takes
JUST_WRITTEN_S = 5.0

# Outcomes besides an epoch time.
EMPTY = "empty"            # readable, no conversation entry yet (a new session)
UNREADABLE = "unreadable"  # no path, missing file or an error: the gap is unknown

_TYPE_RE = re.compile(r'"type"\s*:\s*"(?:user|assistant)"')


def parse_ts(text):
    """ISO-8601 UTC ('2026-09-30T13:38:38.890Z') -> epoch seconds, or None."""
    if not isinstance(text, str) or len(text) < 19:
        return None
    try:
        value = datetime.datetime.fromisoformat(text.replace("Z", "+00:00"))
        if value.tzinfo is None:
            value = value.replace(tzinfo=datetime.timezone.utc)
        return value.timestamp()
    except (ValueError, OverflowError, OSError):
        return None


def _prompt_text(rec):
    """The text of a user entry's message, or '' when the message has an unexpected shape."""
    message = rec.get("message")
    content = message.get("content") if isinstance(message, dict) else None
    if isinstance(content, str):
        return content.strip()
    if isinstance(content, list):
        parts = [b.get("text") for b in content if isinstance(b, dict) and b.get("type") == "text"]
        return "".join(p for p in parts if isinstance(p, str)).strip()
    return ""


class _Scan(object):
    """What a backward scan remembers between blocks: has the newest entry been seen yet."""
    __slots__ = ("prompt", "now", "first")

    def __init__(self, prompt, now):
        self.prompt = (prompt or "").strip() if isinstance(prompt, str) else ""
        self.now = now
        self.first = True


def _scan(lines, state):
    """Newest conversation timestamp in `lines` (oldest first, str or bytes), or None."""
    for line in reversed(lines):
        try:
            if isinstance(line, bytes):
                line = line.decode("utf-8", "replace")
            if not _TYPE_RE.search(line):
                continue
            rec = json.loads(line)
            if not isinstance(rec, dict) or rec.get("type") not in ("user", "assistant"):
                continue
            if rec.get("isSidechain"):
                continue
            ts = parse_ts(rec.get("timestamp"))
            if ts is None:
                continue
            if state.first:
                state.first = False
                if (rec.get("type") == "user" and state.prompt and _prompt_text(rec) == state.prompt
                        and state.now is not None and abs(state.now - ts) <= JUST_WRITTEN_S):
                    continue  # this prompt itself, already recorded
            return ts
        except Exception:  # one bad line (RecursionError, wrong shape, ...) never ends the scan
            continue
    return None


def last_activity(path, prompt="", now=None, lines=None):
    """(epoch | None, state): state is 'found', EMPTY or UNREADABLE. Never raises.

    `lines` (a list of JSONL strings) replaces the file; the self-test and replay use it so no
    file is opened.
    """
    try:
        if lines is not None:
            ts = _scan(list(lines), _Scan(prompt, now))
            return (ts, "found") if ts is not None else (None, EMPTY)
        if not path or not isinstance(path, str):
            return None, UNREADABLE
        with open(path, "rb") as fh:
            return _tail(fh, prompt, now, START_BYTES)
    except Exception:
        return None, UNREADABLE


def _tail(fh, prompt, now, block):
    """Scan the binary file object `fh` from its end, each byte once, at most MAX_BYTES of it."""
    size = fh.seek(0, os.SEEK_END)
    state = _Scan(prompt, now)
    end = size        # bytes [end, size) have been read
    carry = b""       # the unscanned start of the region read so far: a line cut at `end`
    while True:
        start = max(0, end - block)
        fh.seek(start)
        parts = (fh.read(end - start) + carry).split(b"\n")
        if start > 0:
            carry, parts = parts[0], parts[1:]   # the first piece may be the tail of a longer line
        else:
            carry = b""
        end = start
        ts = _scan(parts, state)
        if ts is not None:
            return ts, "found"
        if start == 0:
            return None, EMPTY
        if size - start >= MAX_BYTES:
            return None, UNREADABLE  # the newest MAX_BYTES hold no conversation entry: unknown
        block = min(block * 4, MAX_BYTES - (size - start))


def self_test():
    """[failure, ...]: the block reader on in-memory files, and hostile lines."""
    import io
    fails = []
    base = 1790780400.0

    def iso(epoch):
        return datetime.datetime.fromtimestamp(epoch, datetime.timezone.utc).strftime(
            "%Y-%m-%dT%H:%M:%S.000Z")

    def line(kind, epoch, pad=0):
        return json.dumps({"type": kind, "timestamp": iso(epoch),
                           "message": {"role": kind, "content": "x" * pad}})

    bulk = json.dumps({"type": "attachment", "timestamp": "2026-09-30T15:00:00.000Z", "pad": "y" * 5000})
    cases = (
        ("last entry in the first block", [line("assistant", base - 100), line("user", base)], base),
        ("entry behind a line longer than the block",
         [line("assistant", base - 7200, 3000), bulk, bulk, bulk], base - 7200),
        ("entry is a line longer than the block itself", [line("user", base - 50, 20000)], base - 50),
        ("no conversation entry at all", [bulk, bulk], None),
        ("empty file", [], None),
        ("multi-byte text across block edges",
         [line("assistant", base - 9), json.dumps({"type": "attachment", "t": "\u00e9" * 3000},
                                                              ensure_ascii=False)], base - 9),
    )
    rows_all = []
    for name, rows, want in cases:
        data = ("\n".join(rows) + ("\n" if rows else "")).encode("utf-8")
        rows_all.append((name, data, want))
        for block in (1, 7, 64, 512, 4096):
            got, state = _tail(io.BytesIO(data), "", None, block)
            if got != want or (state == "found") != (want is not None):
                fails.append("transcript tail '%s' block %d: got %r/%s, wanted %r" % (
                    name, block, got, state, want))

    # The cap is on TOTAL bytes read, and it reads each byte once.
    class Counting(io.BytesIO):
        total = 0

        def read(self, n=-1):
            chunk = io.BytesIO.read(self, n)
            Counting.total += len(chunk)
            return chunk

    saved = MAX_BYTES
    globals()["MAX_BYTES"] = 3000
    try:
        data = ("\n".join([bulk] * 40) + "\n").encode("utf-8")
        fh = Counting(data)
        got, state = _tail(fh, "", None, 100)
        if state != UNREADABLE or got is not None or Counting.total > 3000:
            fails.append("transcript cap: %r/%s after reading %d bytes (cap 3000)" % (
                got, state, Counting.total))
    finally:
        globals()["MAX_BYTES"] = saved

    # Hostile lines: nothing may raise, and the result must still be sensible.
    deep = '{"type":"user","a":' + "[" * 100000
    want_old = base - 7200
    old = line("assistant", want_old)
    hostile = (
        ("100k nested brackets", [old, deep], want_old),
        ("message is a string", [old, json.dumps({"type": "user", "timestamp": iso(base - 10),
                                                   "message": "oops"})], base - 10),
        ("message is a list", [old, json.dumps({"type": "user", "timestamp": iso(base - 10),
                                                 "message": ["x"]})], base - 10),
        ("message is null", [old, json.dumps({"type": "user", "timestamp": iso(base - 10),
                                               "message": None})], base - 10),
        ("content blocks with non-string text", [old, json.dumps({"type": "user",
            "timestamp": iso(base - 10), "message": {"content": [{"type": "text", "text": 5}]}})],
         base - 10),
        ("timestamp is a number", [old, json.dumps({"type": "user", "timestamp": 12345})], want_old),
        ("timestamp out of range", [old, json.dumps({"type": "user",
                                                      "timestamp": "9999-12-31T23:59:59.999Z"})], None),
        ("record is a list", [old, '["type", "user"]'], want_old),
    )
    for name, rows, want in hostile:
        try:
            got, state = last_activity(None, "p", base, lines=rows)
            if want is not None and got != want:
                fails.append("transcript hostile '%s': got %r/%s, wanted %r" % (name, got, state, want))
            got, state = _tail(io.BytesIO(("\n".join(rows) + "\n").encode("utf-8")), "p", base, 64)
            if want is not None and got != want:
                fails.append("transcript hostile (file) '%s': got %r/%s, wanted %r" % (
                    name, got, state, want))
        except Exception as exc:
            fails.append("transcript hostile '%s' raised %s" % (name, type(exc).__name__))

    # A path that cannot be opened is unknown, never an exception.
    for bad in ("", None, 5, "a\0b", "C:\\no\\such\\dir\\x.jsonl", "\0" * 10, "x" * 70000):
        try:
            got, state = last_activity(bad, "p", base)
            if got is not None or state != UNREADABLE:
                fails.append("transcript path %r: got %r/%s" % (str(bad)[:12], got, state))
        except Exception as exc:
            fails.append("transcript path %r raised %s" % (str(bad)[:12], type(exc).__name__))
    return fails
