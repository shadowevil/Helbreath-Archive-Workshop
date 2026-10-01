"""Normalise a hook payload into a Call and classify the action(s) it performs.

Actions (each maps to a directory under rules/):
  message - sends a message to another agent or session (SendMessage, a PreToolUse tool call)
  prompt  - the user submitted a prompt (the UserPromptSubmit event, no tool involved)
  execute - runs a shell command (Bash or PowerShell, a PreToolUse tool call)
A call can carry several actions; a rule runs when any of its ACTIONS is present. A new kind of
action is a new branch in classify() plus a rules/<action>/ directory.

Production input only ever fills a Call from the payload; nothing in the payload can set the
project root or fake file existence (the self-test does that on the Call it builds).
"""

from . import paths

MESSAGE_TOOLS = ("SendMessage",)
EXECUTE_TOOLS = ("Bash", "PowerShell")
PROMPT_EVENT = "UserPromptSubmit"
MAX_TEXT = 1 << 20  # inspect at most 1 MiB of any one field


class Call(object):
    __slots__ = ("tool", "input", "actions", "to", "message", "root", "fake_files",
                 "event", "prompt", "session", "transcript", "fake", "command", "cwd", "cache")

    def __init__(self, tool, tool_input):
        self.tool = tool or ""
        self.input = tool_input if isinstance(tool_input, dict) else {}
        self.actions = set()
        self.to = ""
        self.message = ""
        self.root = ""
        self.fake_files = None  # set only by the self-test: paths (relative to root) that exist
        self.event = ""         # hook_event_name, e.g. UserPromptSubmit ("" for the tool tests)
        self.prompt = ""        # the submitted prompt text (prompt action)
        self.session = ""       # session_id
        self.transcript = ""    # transcript_path: the session's JSONL file
        # Set only by the self-test and replay, never from a payload: {"now": epoch,
        # "health": "up"|"down"|"foreign", "lines": [JSONL], "last_activity": epoch|None}.
        # A rule that would touch the clock, the network or a file uses it instead when present.
        self.fake = None
        self.command = ""       # the shell command line (execute action)
        self.cwd = ""           # the session's working directory when it ran (execute action)
        self.cache = {}         # per-call memo shared by the rules (hooklib.gitcmd.analyse)


def _text(value):
    return str(value)[:MAX_TEXT] if value else ""


def classify(payload):
    tool = payload.get("tool_name") or ""
    call = Call(tool, payload.get("tool_input"))
    inp = call.input
    call.root = paths.project_root(payload)

    call.event = _text(payload.get("hook_event_name"))
    if call.event == PROMPT_EVENT:
        call.prompt = _text(payload.get("prompt"))
        call.session = _text(payload.get("session_id"))
        call.transcript = _text(payload.get("transcript_path"))
        call.actions.add("prompt")

    if tool in MESSAGE_TOOLS:
        call.to = _text(inp.get("to"))
        call.message = _text(inp.get("message"))
        if call.message:
            call.actions.add("message")
    if tool in EXECUTE_TOOLS:
        call.command = _text(inp.get("command"))
        call.cwd = _text(payload.get("cwd"))
        if call.command:
            call.actions.add("execute")
    return call
