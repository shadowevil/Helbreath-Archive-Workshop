"""Hook-wide switches.

ENFORCE is the set of rule ids that block (PreToolUse deny). Every rule not listed here is
log-only: its hits are appended to the hit log and the tool call goes ahead untouched.
A rule is moved in here only after its replay numbers and a human review say it is ready.
"""

ENFORCE = frozenset()

# Set to 1 in the environment to skip every rule (the hooks then exit 0 immediately).
DISABLE_ENV = "CLAUDE_PROJECT_HOOKS_DISABLE"
