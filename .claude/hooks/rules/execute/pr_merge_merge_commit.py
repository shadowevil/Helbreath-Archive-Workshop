"""pr-merge-merge-commit - a PR is landed with a merge commit: `gh pr merge --merge`.

Checked: a Bash or PowerShell command that runs `gh pr merge` (gh's flags before the subcommand, with
or without a value: `gh --repo a/b pr merge`, `gh -R a/b pr merge`, `--hostname h`, are skipped) with --squash / -s or --rebase / -r
(a short flag inside a cluster such as -sd counts) and without --merge / -m. A `gh pr merge` with no
strategy flag is not a hit (gh refuses it without a terminal).

Source, and why it is weaker than the other two: CLAUDE.md "Git, backups, changelogs" names the
merge commit ("merge it ... with a merge commit (`gh pr merge --merge`)"). The user's own words
("work in branches and utilize PR's") do not choose a strategy, so this is a project convention
recorded next to the user's rule, and the history on master (one merge commit per branch) is what it
protects. Log-only, and the first rule of the three to relax if squash is ever preferred.

Not checkable: `gh api` calls with merge_method=squash|rebase, the GitHub UI, a repository default
set to squash (branch protection and repository settings are the better fit), and a strategy held in
a variable the parser cannot resolve.
"""

import re

from hooklib import gitcmd

ID = "pr-merge-merge-commit"
ACTIONS = ("execute",)
SINCE = "2026-09-30T23:55:18"
SOURCE = ('CLAUDE.md "Git, backups, changelogs": branches land through PRs "with a merge commit '
          '(`gh pr merge --merge`)" (the convention recorded beside the user rule of 2026-09-30).')
MESSAGE = (
    "Land a PR with a merge commit: gh pr merge --merge (add --delete-branch if wanted). Squash and "
    "rebase merges rewrite the shape of master's history, which this project keeps as one merge "
    "commit per branch. CLAUDE.md 'Git, backups, changelogs'."
)

_CLUSTER = re.compile(r"^-[A-Za-z]{1,8}$")
_FLAG_VALUE = frozenset(("--repo", "-R", "--hostname"))   # gh flags that take a value as a separate word


def _strategy(args):
    """(squash_or_rebase flag text or None, merge flag seen) from the words after `gh pr merge`."""
    bad, merge = None, False
    for w in args:
        t = w.text
        if w.quoted:
            continue
        if t in ("--squash", "--rebase"):
            bad = bad or t
        elif t == "--merge":
            merge = True
        elif _CLUSTER.match(t):
            if "m" in t[1:]:
                merge = True
            for letter, flag in (("s", "-s"), ("r", "-r")):
                if letter in t[1:]:
                    bad = bad or flag
    return bad, merge


def _subcommand(args):
    """(["pr", "merge"], index after them) from the words after `gh`, skipping flags and their values."""
    found, k = [], 0
    while k < len(args) and len(found) < 2:
        t = args[k].text
        if t in _FLAG_VALUE:
            k += 2
        elif t.startswith("-"):
            k += 1
        else:
            found.append(t)
            k += 1
    return found, k


def check(call):
    for args in gitcmd.analyse(call).gh:
        found, after = _subcommand(args)
        if found != ["pr", "merge"]:
            continue
        bad, merge = _strategy(args[after:])
        if bad and not merge:
            return "gh pr merge %s (the project lands PRs with --merge)" % bad
    return None


_ROOT = r"C:\work\project"
_FX = {"root": _ROOT, "cwd": _ROOT, "fake": {"repos": {_ROOT: {"branch": "wb-07-merge-via-prs"}}}}
_B, _P = "Bash", "PowerShell"

# (must_fire, tool, tool_input, note[, fixture]); the fixture is applied by the self-test only.
CASES = [
    # ---- must fire --------------------------------------------------------------------------
    (True, _B, {"command": "gh pr merge 12 --squash"}, "--squash", _FX),
    (True, _B, {"command": "gh pr merge --squash --delete-branch"}, "--squash, current branch's PR", _FX),
    (True, _B, {"command": "gh pr merge 12 -s"}, "-s", _FX),
    (True, _B, {"command": "gh pr merge 12 --rebase"}, "--rebase", _FX),
    (True, _B, {"command": "gh pr merge 12 -r"}, "-r", _FX),
    (True, _B, {"command": "gh pr merge 12 -sd"}, "-sd cluster", _FX),
    (True, _P, {"command": "gh.exe pr merge https://github.com/o/r/pull/12 --squash"}, "gh.exe with a URL, PowerShell", _FX),
    (True, _B, {"command": "gh pr merge 12 -R shadowevil/Helbreath-Archive-Workshop --rebase --auto"}, "-R then --rebase", _FX),
    (True, _B, {"command": "cd C:/work/project && gh pr merge 12 --squash"}, "after cd", _FX),
    (True, _B, {"command": "bash -c 'gh pr merge 12 --squash'"}, "bash -c", _FX),
    (True, _B, {"command": "gh --repo shadowevil/Helbreath-Archive-Workshop pr merge 12 --squash"}, "--repo before pr merge", _FX),
    (True, _B, {"command": "gh -R shadowevil/Helbreath-Archive-Workshop pr merge 12 --rebase"}, "-R before pr merge", _FX),
    (True, _B, {"command": "gh --repo=a/b pr merge 12 -s"}, "--repo=value before pr merge", _FX),
    (True, _B, {"command": "gh --hostname gh.example.com pr merge 12 --squash"}, "--hostname before pr merge", _FX),
    (True, _B, {"command": "gh -R a/b --hostname h pr merge --rebase"}, "two global flags", _FX),
    (True, _B, {"command": "timeout 60 gh pr merge 12 --squash"}, "timeout around gh", _FX),
    (True, _B, {"command": "gh pr merge 12 --squash --subject \"Add x\" --body \"y\""}, "with a subject and body", _FX),
    # ---- must not fire ----------------------------------------------------------------------
    (False, _B, {"command": "gh pr merge 12 --merge"}, "--merge", _FX),
    (False, _B, {"command": "gh pr merge 12 --merge --delete-branch"}, "--merge --delete-branch", _FX),
    (False, _B, {"command": "gh pr merge 12 -m -d"}, "-m -d", _FX),
    (False, _B, {"command": "gh pr merge 12 -md"}, "-md cluster", _FX),
    (False, _B, {"command": "gh pr merge"}, "no strategy flag (gh refuses without a terminal)", _FX),
    (False, _B, {"command": "gh pr merge 12 --merge --body \"squash this later\""}, "the word squash in a body", _FX),
    (False, _B, {"command": "gh pr create --fill && gh pr merge 12 --merge"}, "create then merge", _FX),
    (False, _B, {"command": "gh pr view 12 --json state; gh pr list --state merged"}, "other gh pr subcommands", _FX),
    (False, _B, {"command": "gh pr create --title \"squash it\" --body x"}, "gh pr create", _FX),
    (False, _B, {"command": "echo \"gh pr merge 12 --squash\""}, "echo mentioning it", _FX),
    (False, _B, {"command": "cat > notes.md <<'EOF'\ngh pr merge 12 --rebase\nEOF"}, "heredoc body", _FX),
    (False, _P, {"command": "@'\ngh pr merge 12 --squash\n'@ | Set-Content n.md"}, "PowerShell here-string", _FX),
    (False, _B, {"command": "git log --grep 'gh pr merge --squash'"}, "git log --grep", _FX),
    (False, _B, {"command": "gh issue merge --squash"}, "not gh pr", _FX),
    (False, _B, {"command": "gh --repo a/b pr merge 12 --merge"}, "--repo with --merge", _FX),
    (False, _B, {"command": "gh -R a/b pr view 12 --json state"}, "-R with another pr subcommand", _FX),
    (False, _B, {"command": "gh --repo pr merge --squash"}, "--repo swallows 'pr' as its value: not a pr merge", _FX),
    (False, _B, {"command": "gh --repo a/b issue merge --squash"}, "--repo with gh issue", _FX),
]
