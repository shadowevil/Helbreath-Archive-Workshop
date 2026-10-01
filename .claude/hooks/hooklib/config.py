"""Hook-wide switches.

ENFORCE is the set of rule ids that block (PreToolUse deny). Every rule not listed here is
log-only: its hits are appended to the hit log and the tool call goes ahead untouched.
A rule is moved in here only after its replay numbers and a human review say it is ready.

ADVISORY rules (KIND = "advisory" in the rule module) never block and are never listed in
ENFORCE (the self-test fails if one is). A hit is logged AND its message is handed to the model
as added context: that reminder is the rule's normal behaviour. MUTED lists advisory rule ids
whose context is withheld, so the hit is only logged (the log-only mode for an advisory rule).
"""

ENFORCE = frozenset()
MUTED = frozenset()

# Set to 1 in the environment to skip every rule (the hooks then exit 0 immediately).
DISABLE_ENV = "CLAUDE_PROJECT_HOOKS_DISABLE"

# Branches that nothing may be committed, merged or pushed to directly: they move only by a
# merged pull request (rules/execute/). Data, so a repo whose trunk is "main" lists it here.
PROTECTED_BRANCHES = ("master", "main")
