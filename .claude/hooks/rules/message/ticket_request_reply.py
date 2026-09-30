"""ticket-request-reply-format - the reply to a cross-session ticket request is exactly
'<ID> <absolute path to that ticket's JSON>', sent after the ticket exists.

Scope of the check (the only part of the rule with a strong signal): a SendMessage addressed to
a cross-session 'from' address (scheme-prefixed, e.g. uds:\\\\.\\pipe\\...) whose text cites a
ticket JSON file (<PREFIX>-NNNN.json). Such a message is taken to be the reply, and must be
exactly: the id, one space, the absolute path <project>/.claude/tickets/<ID>.json of an existing
ticket whose id matches, and at most one trailing newline.

The path from the message is checked purely lexically (ntpath normpath + normcase) before any
filesystem access: UNC and device paths (\\\\host, //host, \\\\?\\, \\\\.\\), non-drive paths,
'..' components and other drives fail closed, and it must sit in <root>\\.claude\\tickets\\. Only
then is the file stat'ed. realpath runs on the project ROOT only (it comes from
CLAUDE_PROJECT_DIR), so a root spelled through a junction or an 8.3 short name still matches; a
message path spelled in 8.3 short form while the root is not does not (never resolved).

Not checkable here: whether an incoming message is a ticket request, whether a NEW ticket was
filed (rather than an old one updated), the provenance line in the ticket body, a reply sent to
a bare session name, and "filing is not doing".
"""

import ntpath
import os
import re

ID = "ticket-request-reply-format"
ACTIONS = ("message",)
SINCE = "2026-09-30"
SOURCE = ('.claude/docs/tickets.md sect. 6 "Ticket requests from other agents" and CLAUDE.md '
          '"## Tickets" - user rule 2026-09-30: "any ticket requests passed to you should be filed '
          'as a new ticket, and your response should be the ticket number and the path to the '
          'ticket\'s json path in question."')
MESSAGE = (
    "A reply to a cross-session ticket request is exactly one line: the ticket id, one space, and "
    "the absolute path of its JSON file, e.g. 'WB-0007 <project>\\.claude\\tickets\\WB-0007.json', "
    "sent after the ticket is filed with tickets.py new (tickets.md sect. 6). Nothing else goes "
    "in the reply; tell the user separately."
)

# The ticket system, as data.
TICKET_PREFIX = "WB"
TICKET_DIR = (".claude", "tickets")
MAX_REPLY = 2048  # a longer message cannot be a bare '<id> <path>' reply

_ID = re.escape(TICKET_PREFIX) + r"-\d{4,}"
_CITES_RE = re.compile(r"(?i)(?<![\w-])" + re.escape(TICKET_PREFIX) + r"-\d{4,}\.json\b")
# Exactly '<ID> <path>.json', one space, upper-case id, at most one trailing \n or \r\n.
_REPLY_RE = re.compile(r"(" + _ID + r") ([^\s][^\r\n]{0,1024}?\.[jJ][sS][oO][nN])(?:\r?\n)?\Z")
_CROSS_SESSION_TO_RE = re.compile(r"^[a-z][a-z0-9+.-]{1,15}:", re.I)
_SEP = "[\\\\/]"  # regex class: backslash or slash
_UNC_RE = re.compile("^" + _SEP + "{2}")   # \\host, //host, \\?\, \\.\ - never touched
_DRIVE_ABS_RE = re.compile("^[A-Za-z]:" + _SEP)
_ROOT_FORMS = {}


def _lex(path):
    """Purely lexical Windows normalisation: no filesystem access."""
    return ntpath.normcase(ntpath.normpath(path))


def _root_forms(root):
    """Lexical forms of the project root: as given, and its realpath (resolves an 8.3 short
    name or a junction). realpath runs on the ROOT only - it comes from CLAUDE_PROJECT_DIR,
    never from the message."""
    if root not in _ROOT_FORMS:
        forms = {_lex(root).rstrip("\\")}
        try:
            forms.add(_lex(os.path.realpath(root)).rstrip("\\"))
        except (OSError, ValueError):
            pass
        _ROOT_FORMS[root] = tuple(sorted(forms))
    return _ROOT_FORMS[root]


def _exists(path, call):
    if call.fake_files is not None:  # self-test fixture: paths relative to call.root
        return any(_lex(ntpath.join(call.root, f)) == _lex(path) for f in call.fake_files)
    return os.path.isfile(path)


def check(call):
    if not call.message or not _CROSS_SESSION_TO_RE.match(call.to.strip()):
        return None
    if not _CITES_RE.search(call.message[:65536]):
        return None
    m = _REPLY_RE.match(call.message) if len(call.message) <= MAX_REPLY else None
    if not m:
        return "reply is not exactly '<id> <json path>' (one space, upper-case id, one line)"
    tid, path = m.group(1), m.group(2)
    # ---- lexical gate: nothing below touches the filesystem until the path is proven local
    if _UNC_RE.match(path):
        return "ticket path is a UNC or device path: %s" % path[:200]
    if not _DRIVE_ABS_RE.match(path):
        return "ticket path is not an absolute drive path: %s" % path[:200]
    parts = re.split(_SEP, path)
    if ".." in parts:
        return "ticket path contains '..': %s" % path[:200]
    if parts[-1].lower() != (tid + ".json").lower():
        return "id %s does not match the path's file %s" % (tid, path[:200])
    lexpath = _lex(path)
    roots = _root_forms(call.root)
    if lexpath[:2] not in set(r[:2] for r in roots):
        return "ticket path is on another drive than the project: %s" % path[:200]
    tail = "\\" + "\\".join(TICKET_DIR) + "\\"
    if not any(lexpath.startswith(r + ntpath.normcase(tail)) for r in roots):
        return "path is not under this project's ticket directory: %s" % path[:200]
    if not any(lexpath == r + ntpath.normcase(tail + tid + ".json") for r in roots):
        return "path is not this project's ticket file: %s" % path[:200]
    # ---- the path is now a local file inside <root>\.claude\tickets\ - safe to stat
    if not _exists(path, call):
        return "ticket file does not exist yet (file the ticket before replying): %s" % path[:200]
    return None


_ROOT = r"C:\work\project"
_FIX = {"root": _ROOT, "files": [r".claude\tickets\WB-0007.json", r".claude\tickets\WB-10001.json"]}
_OK = _ROOT + r"\.claude\tickets\WB-0007.json"
# Same fixture, and the self-test asserts no filesystem call touches the message's path.
_NOFS = dict(_FIX, no_fs=True)
_XS = "uds:\\\\.\\pipe\\LOCAL\\cc-msg-5d9622072e9dc5a81b9a0f6f8110117b"
_S = "SendMessage"

# (must_fire, tool, tool_input, note[, fixture]); the fixture is applied by the self-test only.
CASES = [
    # ---- must fire -------------------------------------------------------------------------
    (True, _S, {"to": _XS, "message": "Filed as WB-0007: " + _OK + " - thanks!"},
     "extra text around the reply", _FIX),
    (True, _S, {"to": _XS, "message": "WB-0007 " + _OK + "\nI will start on it tomorrow."},
     "second line after the reply", _FIX),
    (True, _S, {"to": _XS, "message": "WB-0007\t" + _OK}, "tab instead of one space", _FIX),
    (True, _S, {"to": _XS, "message": "WB-0007  " + _OK}, "two spaces", _FIX),
    (True, _S, {"to": _XS, "message": "wb-0007 " + _ROOT + r"\.claude\tickets\wb-0007.json"},
     "lower-case id", _FIX),
    (True, _S, {"to": _XS, "message": "  WB-0007 " + _OK}, "leading whitespace", _FIX),
    (True, _S, {"to": _XS, "message": "WB-0007 " + _OK + "\n\n"}, "two trailing newlines", _FIX),
    (True, _S, {"to": _XS, "message": r"WB-0007 .claude\tickets\WB-0007.json"},
     "relative path", _FIX),
    (True, _S, {"to": _XS, "message": "WB-0008 " + _OK}, "id does not match the file", _FIX),
    (True, _S, {"to": _XS, "message": r"WB-0007 C:\other\repo\.claude\tickets\WB-0007.json"},
     "another project's ticket dir", _FIX),
    (True, _S, {"to": _XS, "message": "WB-0007 " + _ROOT + r"\.claude\tickets\..\tickets\WB-0007.json"},
     "'..' traversal fails closed", _FIX),
    (True, _S, {"to": _XS, "message": "WB-0009 " + _ROOT + r"\.claude\tickets\WB-0009.json"},
     "ticket not filed yet", _FIX),
    (True, _S, {"to": _XS, "message": "WB-0007 " + _OK + "\r\n\r\n"}, "two trailing CRLFs", _FIX),
    # UNC and device paths: must fire, and must never reach the filesystem
    (True, _S, {"to": _XS, "message": r"WB-0007 \\evil.example\share\WB-0007.json"},
     "UNC path \\\\host\\share", _NOFS),
    (True, _S, {"to": _XS, "message": "WB-0007 //evil.example/share/WB-0007.json"},
     "UNC path //host/share", _NOFS),
    (True, _S, {"to": _XS, "message": r"WB-0007 \\?\UNC\evil.example\share\WB-0007.json"},
     "extended UNC \\\\?\\UNC\\", _NOFS),
    (True, _S, {"to": _XS, "message": "WB-0007 \\\\?\\" + _OK},
     "extended-length local \\\\?\\C:\\...", _NOFS),
    (True, _S, {"to": _XS, "message": r"WB-0007 \\.\pipe\WB-0007.json"},
     "device path \\\\.\\pipe", _NOFS),
    (True, _S, {"to": _XS, "message": r"WB-0007 D:\work\project\.claude\tickets\WB-0007.json"},
     "another drive", _NOFS),
    (True, _S, {"to": _XS, "message": "WB-0007 /etc/WB-0007.json"}, "POSIX absolute path", _NOFS),
    (True, _S, {"to": _XS, "message": r"WB-0007 C:\work\elsewhere\WB-0007.json"},
     "same drive, outside the ticket directory", _NOFS),
    # ---- must not fire ---------------------------------------------------------------------
    (False, _S, {"to": _XS, "message": "WB-0007 " + _OK}, "the exact reply", _FIX),
    (False, _S, {"to": _XS, "message": "WB-0007 " + _OK + "\n"}, "one trailing newline", _FIX),
    (False, _S, {"to": _XS, "message": "WB-0007 " + _OK + "\r\n"}, "one trailing CRLF", _FIX),
    (False, _S, {"to": _XS, "message": "WB-0007 " + _ROOT.lower() + r"\.claude\tickets\wb-0007.JSON"},
     "file name in another case (Windows is case-insensitive)", _FIX),
    (False, _S, {"to": _XS, "message": "WB-0007 " + _ROOT.lower() + "/.claude/tickets/WB-0007.json"},
     "forward slashes and a lower-case root", _FIX),
    (False, _S, {"to": _XS, "message": "WB-10001 " + _ROOT + r"\.claude\tickets\WB-10001.json"},
     "five-digit id", _FIX),
    (False, _S, {"to": "aea3fbe3a760f54ab",
                 "message": "Work on WB-0007 (" + _OK + ") next; report back."},
     "message to a subagent citing a ticket", _FIX),
    (False, _S, {"to": "main", "message": "Done: WB-0007 " + _OK + " updated."},
     "subagent reporting to main", _FIX),
    (False, _S, {"to": _XS, "message": "The zstd fix is merged; nothing for you to do."},
     "cross-session message without a ticket path", _FIX),
    (False, _S, {"to": _XS, "message": "Is WB-0007 still needed?"},
     "cross-session message naming a ticket but no json path", _FIX),
    (False, "Bash", {"command": "echo 'WB-0007 x.json'"}, "not a SendMessage", _FIX),
]
