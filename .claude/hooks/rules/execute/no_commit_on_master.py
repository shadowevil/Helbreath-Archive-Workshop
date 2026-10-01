"""no-commit-on-master - no git command that writes a commit, or moves the branch, runs while the
project's repository is on master (or main: config.PROTECTED_BRANCHES).

Checked: a Bash or PowerShell command that runs `git commit | merge | cherry-pick | rebase | am |
revert` against THIS project's repository (the one holding the project root: the session's cwd, a
`git -C <dir>`, or a `cd` earlier in the command) while HEAD is on a protected branch. HEAD is read
from .git/HEAD and followed through `git switch` / `git checkout` earlier in the same command, so
"git switch master && git commit" is a hit even from a wb- branch. A repository somewhere else (a
sibling project, another clone) is not ours: no hit. The walk (hooklib/gitcmd.py) sees through
$(...), bash -c, pwsh -Command, env/command/exec prefixes and git.exe, and ignores an echo, a
heredoc, a here-string, a comment or an argument that only mentions "git commit".

Not a hit: --abort, --quit, --dry-run, -h, --help, and `git merge --ff-only <remote>/master`
(also FETCH_HEAD, @{u}), which only catches the local master up with what a merged PR already put
on the remote. <remote> must be one of the repository's own remotes (read from .git/config, "origin"
when none can be read): `wb-07/master` is a local branch spelled like a remote ref, and is a hit. `git merge --ff-only <local branch>` IS a hit (it moves master without a PR).

Not checkable: a commit made by another tool (an IDE, GitHub Desktop, a script, a Python
subprocess), `git reset`, `git update-ref`, `git commit-tree`, `git branch -f master`, `git pull`
(a different rule, and CLAUDE.md already forbids it), --git-dir/--work-tree, a repo or branch
named by a variable the parser cannot resolve, and a command longer than hooklib.shell.SCAN_MAX.
"""

import re

from hooklib import gitcmd
from hooklib.config import PROTECTED_BRANCHES

ID = "no-commit-on-master"
ACTIONS = ("execute",)
SINCE = "2026-09-30T23:55:18"
SOURCE = ('CLAUDE.md "Git, backups, changelogs": "Never commit on `master`." and, user rule 2026-09-30: '
          '"yes from now on you merge as needed, but work in branches and utilize PR\'s" - nothing '
          'reaches master except through a PR.')
MESSAGE = (
    "Master does not take local commits or merges. Work on a wb-NN-<name> branch (git switch -c "
    "wb-NN-<name>), commit there, push the branch, open a PR (gh pr create) and land it with "
    "gh pr merge --merge. CLAUDE.md 'Git, backups, changelogs'."
)

_MOVERS = frozenset(("commit", "merge", "cherry-pick", "rebase", "am", "revert"))
_HARMLESS = frozenset(("--abort", "--quit", "--dry-run", "-h", "--help"))
_TRUNKS = "|".join(re.escape(b) for b in PROTECTED_BRANCHES) + "|HEAD"


def _sync_ref(gc):
    """A ref that is the remote's own copy of a trunk: <one of the repo's remotes>/master, FETCH_HEAD, @{u}."""
    remotes = "|".join(re.escape(r) for r in gc.remotes) or "(?!)"
    return re.compile(r"^(?:(?:%s)/(?:%s)|FETCH_HEAD|@\{u(?:pstream)?\})$" % (remotes, _TRUNKS))


def _catches_up_only(gc):
    """`git merge --ff-only <remote>/master`: syncs from the remote, adds nothing local."""
    if gc.sub != "merge" or not any(w.text == "--ff-only" and not w.quoted for w in gc.args):
        return False
    refs = [w.text for w in gc.args if not w.text.startswith("-")]
    ok = _sync_ref(gc)
    return bool(refs) and all(ok.match(r) for r in refs)


def check(call):
    for gc in gitcmd.analyse(call).git:
        if gc.sub not in _MOVERS or gc.branch not in PROTECTED_BRANCHES:
            continue
        if any(w.text in _HARMLESS and not w.quoted for w in gc.args) or _catches_up_only(gc):
            continue
        return "git %s while the project repo is on %s" % (gc.sub, gc.branch)
    return None


_ROOT = r"C:\work\project"
_OTHER = r"C:\work\other"
_WB = "wb-07-merge-via-prs"


def _fx(branch=_WB, cwd=_ROOT, other="master", remotes=None, **extra):
    proj = {"branch": branch, "refs": ["master", _WB, "wb-08-next"]}
    if remotes is not None:
        proj["remotes"] = remotes
    repos = {_ROOT: proj, _OTHER: {"branch": other, "refs": ["master"]}}
    fx = {"root": _ROOT, "cwd": cwd, "fake": {"repos": repos}}
    fx.update(extra)
    return fx


_M = _fx("master")            # the project repo is on master
_W = _fx()                    # the project repo is on a wb- branch
_B, _P = "Bash", "PowerShell"

# (must_fire, tool, tool_input, note[, fixture]); the fixture is applied by the self-test only.
CASES = [
    # ---- must fire: on master ---------------------------------------------------------------
    (True, _B, {"command": "git commit -m x"}, "plain commit on master", _M),
    (True, _B, {"command": "git commit -m \"--abort\""}, "a quoted --abort is a message, not a flag", _M),
    (True, _B, {"command": "git add -A && git commit -q -m 'Fix it'"}, "commit after add", _M),
    (True, _B, {"command": "git commit -F - <<'EOF'\nthe message\nEOF"}, "commit with a heredoc message", _M),
    (True, _B, {"command": "git commit -m \"$(cat <<'EOF'\nFix the parser (it didn't work) and (maybe) more\nEOF\n)\""},
     "commit whose message is a heredoc in $( ) with an apostrophe and parentheses", _M),
    (True, _B, {"command": "echo \"$(cat <<'EOF'\nit's (fine)\nEOF\n)\" && git merge --no-ff x"},
     "merge after a $( ) heredoc with an apostrophe", _M),
    (True, _P, {"command": "git -C C:\\work\\project commit -am x"}, "git -C <project>, PowerShell", _fx("master", _OTHER)),
    (True, _B, {"command": "git -C /c/work/project commit -m x"}, "git -C with a Git Bash path", _fx("master", _OTHER)),
    (True, _B, {"command": "git -C C:/work/project/src commit -m x"}, "git -C a subdirectory of the project", _fx("master", _OTHER)),
    (True, _B, {"command": "git commit -m x"}, "cwd inside the project", _fx("master", _ROOT + r"\src\sub")),
    (True, _B, {"command": "cd C:\\work\\project; git commit -m x"}, "cd into the project first", _fx("master", _OTHER)),
    (True, _P, {"command": "Set-Location C:\\work\\project\nif ($true) { git commit -m x }"}, "Set-Location then an if block", _fx("master", _OTHER)),
    (True, _B, {"command": "git merge --no-ff wb-04-ticket-system"}, "merge a branch into master", _M),
    (True, _B, {"command": "git merge origin/master"}, "merge without --ff-only", _M),
    (True, _B, {"command": "git merge --ff-only wb-07/master"}, "x/master that is not a remote is a local branch", _M),
    (True, _B, {"command": "git merge --ff-only upstream/master"}, "upstream is not a configured remote here", _fx("master", remotes=["origin"])),
    (True, _B, {"command": "git merge --ff-only origin/master"}, "origin is not a configured remote when only others exist", _fx("master", remotes=["fork"])),
    (True, _B, {"command": "git merge --ff-only origin/master wb-07-merge-via-prs"}, "one sync ref and one local branch", _M),
    # ---- must fire: a cwd that cannot be used falls back to the project root ---------------------------
    (True, _B, {"command": "git commit -m x"}, "relative cwd falls back to the project root", _fx("master", "src\\sub")),
    (True, _B, {"command": "git commit -m x"}, "empty cwd falls back to the project root", _fx("master", "")),
    (True, _B, {"command": "git commit -m x"}, "POSIX cwd falls back to the project root", _fx("master", "/home/x")),
    (True, _B, {"command": "git commit -m x"}, "Git Bash cwd of the project", _fx("master", "/c/work/project/src")),
    # ---- must fire: wrappers that run the command after them -------------------------------------------
    (True, _B, {"command": "timeout 5 git commit -m x"}, "timeout", _M),
    (True, _B, {"command": "timeout -s KILL 10s git merge x"}, "timeout with a signal and a duration", _M),
    (True, _B, {"command": "timeout --kill-after=2 5 git commit -m x"}, "timeout --kill-after=", _M),
    (True, _B, {"command": "echo a | xargs git commit -m"}, "xargs", _M),
    (True, _B, {"command": "echo a | xargs -I {} git merge {}"}, "xargs -I {}", _M),
    (True, _B, {"command": "xargs -n 1 -P 2 git cherry-pick < shas.txt"}, "xargs -n -P", _M),
    (True, _B, {"command": "nice -n 10 git commit -m x"}, "nice -n 10", _M),
    (True, _B, {"command": "ionice -c 3 git commit -m x"}, "ionice -c 3", _M),
    (True, _B, {"command": "nohup git rebase origin/master"}, "nohup", _M),
    (True, _B, {"command": "stdbuf -oL git commit -m x"}, "stdbuf", _M),
    (True, _B, {"command": "setsid git commit -m x"}, "setsid", _M),
    (True, _B, {"command": "sudo -u builder git commit -m x"}, "sudo -u user", _M),
    (True, _B, {"command": "env -u FOO BAR=1 git commit -m x"}, "env -u and an assignment", _M),
    (True, _B, {"command": "timeout 5 nice -n 5 git commit -m x"}, "two wrappers", _M),
    (True, _B, {"command": "git merge --ff-only wb-07-merge-via-prs"}, "ff-only of a LOCAL branch moves master without a PR", _M),
    (True, _B, {"command": "git cherry-pick abc1234"}, "cherry-pick on master", _M),
    (True, _B, {"command": "git rebase origin/master"}, "rebase on master", _M),
    (True, _B, {"command": "git am < patch.mbox"}, "am on master", _M),
    (True, _B, {"command": "git revert HEAD"}, "revert on master", _M),
    (True, _B, {"command": "git commit --amend --no-edit"}, "amend on master", _M),
    # ---- must fire: the same through wrappers and prefixes -----------------------------------
    (True, _P, {"command": "& git commit -m x"}, "call operator", _M),
    (True, _P, {"command": "git.exe cherry-pick abc"}, "git.exe", _M),
    (True, _B, {"command": "FOO=1 git commit -m x"}, "env assignment prefix", _M),
    (True, _B, {"command": "env GIT_AUTHOR_NAME=x git commit -m x"}, "env prefix", _M),
    (True, _B, {"command": "command git commit -m x"}, "command prefix", _M),
    (True, _B, {"command": "time git merge x"}, "time prefix", _M),
    (True, _B, {"command": "bash -c \"git commit -m x\""}, "bash -c", _M),
    (True, _B, {"command": "sh -lc 'git rebase origin/master'"}, "sh -lc", _M),
    (True, _B, {"command": "powershell -NoProfile -Command \"git commit -m x\""}, "powershell -Command", _M),
    (True, _B, {"command": "cmd /c git commit -m x"}, "cmd /c", _M),
    (True, _B, {"command": "echo \"$(git commit -m x)\""}, "command substitution inside an echo", _M),
    (True, _B, {"command": "echo `git commit -m x`"}, "backtick substitution", _M),
    (True, _B, {"command": "eval 'git commit -m x'"}, "eval", _M),
    (True, _B, {"command": "G=\"git -C C:/work/project\"; $G commit -m x"}, "variable holding git -C <project>", _fx("master", _OTHER)),
    (True, _B, {"command": "R=C:/work/project; git -C \"$R\" commit -m x"}, "variable holding the repo path", _fx("master", _OTHER)),
    (True, _P, {"command": "$R = 'C:\\work\\project'\ngit -C $R commit -m x"}, "PowerShell variable holding the repo path", _fx("master", _OTHER)),
    (True, _B, {"command": "if true; then git commit -m x; fi"}, "inside if/then", _M),
    (True, _B, {"command": "echo start\ngit commit -m x"}, "second line", _M),
    # ---- must fire: the branch changes inside the command ------------------------------------
    (True, _B, {"command": "git switch master && git commit -m x"}, "switch to master, then commit (HEAD is wb-)", _W),
    (True, _B, {"command": "git checkout master; git merge --no-ff wb-07-merge-via-prs"}, "checkout master, then merge", _W),
    (True, _P, {"command": "git -C C:\\work\\project switch master\ngit -C C:\\work\\project merge x"}, "PowerShell switch then merge", _W),
    (True, _B, {"command": "git checkout -b wb-09-x && git checkout master && git commit -m x"}, "back to master", _W),
    # ---- must not fire ----------------------------------------------------------------------
    (False, _B, {"command": "git commit -m x"}, "commit on a wb- branch", _W),
    (False, _P, {"command": "git -C C:\\work\\project commit -am x"}, "git -C on a wb- branch", _W),
    (False, _B, {"command": "git -C C:/work/other commit -m x"}, "another repository on master is not ours", _fx(_WB, _ROOT, "master")),
    (False, _B, {"command": "git commit -m x"}, "cwd is another repository on master", _fx(_WB, _OTHER, "master")),
    (False, _B, {"command": "cd C:\\work\\other && git commit -m x"}, "cd into another repository", _fx("master", _ROOT, "master")),
    (False, _B, {"command": "git commit -m x"}, "detached HEAD", _fx(None)),
    (False, _B, {"command": "git switch -c wb-08-next && git commit -m x"}, "switch away from master, then commit", _M),
    (False, _B, {"command": "git checkout wb-08-next; git merge --no-ff x"}, "checkout an existing branch, then merge", _M),
    (False, _B, {"command": "git checkout master -- a.txt; git commit -m x"}, "checkout <rev> -- <path> does not switch", _W),
    (False, _B, {"command": "git switch master"}, "just switching to master", _W),
    (False, _B, {"command": "git status; git log master --oneline; git diff; git branch -a"}, "read-only git on master", _M),
    (False, _B, {"command": "git add -A && git status --short"}, "add on master", _M),
    (False, _B, {"command": "git merge --abort"}, "merge --abort", _M),
    (False, _B, {"command": "git rebase --abort"}, "rebase --abort", _M),
    (False, _B, {"command": "git commit --dry-run"}, "commit --dry-run", _M),
    (False, _B, {"command": "git merge --ff-only origin/master"}, "catch local master up with the remote", _M),
    (False, _B, {"command": "git merge --ff-only @{u}"}, "catch up with the upstream", _M),
    (False, _B, {"command": "git merge --ff-only upstream/master"}, "a second configured remote", _fx("master", remotes=["origin", "upstream"])),
    (False, _B, {"command": "git merge --ff-only origin/main"}, "main on the remote", _fx("master", remotes=["origin"])),
    (False, _B, {"command": "echo \"git commit -m x\""}, "echo mentioning git commit", _M),
    (False, _B, {"command": "echo 'run git merge later' && printf '%s\\n' 'git rebase'"}, "echo and printf", _M),
    (False, _B, {"command": "cat > notes.md <<'EOF'\ngit commit -m x\ngit merge y\nEOF\nls"}, "heredoc body", _M),
    (False, _B, {"command": "cat <<-EOF\n\tgit commit\n\tEOF\nls"}, "heredoc <<- with tabbed terminator", _M),
    (False, _P, {"command": "@'\ngit commit -m x\n'@ | Set-Content notes.md"}, "PowerShell here-string", _M),
    (False, _P, {"command": "@\"\ngit commit -m x\n\"@ | Set-Content notes.md"}, "PowerShell expandable here-string", _M),
    (False, _B, {"command": "git log --grep=\"git commit\" --oneline"}, "git log --grep", _M),
    (False, _B, {"command": "ls # git commit"}, "comment", _M),
    (False, _B, {"command": "python -c \"import os; os.system('git commit -m x')\""}, "string inside python -c: not parsed (documented limit)", _M),
    (False, _B, {"command": "grep -rn 'git commit' ."}, "grep for the words", _M),
    (False, _B, {"command": "gh pr merge 12 --merge"}, "gh pr merge --merge", _M),
    (False, _B, {"command": "git -C $DIR commit -m x"}, "unresolvable repo path: fails open", _M),
    (False, _B, {"command": "cd $X; git commit -m x"}, "unresolvable cd: fails open", _fx("master", _OTHER)),
    (False, _B, {"command": "cd ~; git commit -m x"}, "cd ~: fails open", _fx("master", _OTHER)),
    (False, _B, {"command": "git --git-dir=C:/work/project/.git commit -m x"}, "--git-dir: not resolved, fails open", _fx("master", _OTHER)),
    (False, _B, {"command": "git commit -m x"}, "cwd outside every repository", _fx("master", r"C:\elsewhere")),
    (False, _B, {"command": "ls -la"}, "no git at all", _M),
    (False, _B, {"command": "timeout 5 git status"}, "timeout around a read-only command", _M),
    (False, _B, {"command": "timeout 5 echo git commit"}, "timeout around an echo", _M),
    (False, _B, {"command": "echo a | xargs echo git commit"}, "xargs around an echo", _M),
    (False, _B, {"command": "xargs -I {} git log {}"}, "xargs around git log", _M),
    (False, _B, {"command": "nice -n 10 git commit -m x"}, "nice around a commit on a wb- branch", _W),
    (False, _B, {"command": "timeout 5 git commit -m x"}, "timeout around a commit on a wb- branch", _W),
    (False, _B, {"command": "git commit -m x"}, "relative cwd on a wb- branch still falls back and is fine", _fx(_WB, "src\\sub")),
    (False, _B, {"command": "git commit -m x"}, "empty cwd, wb- branch", _fx(_WB, "")),
    # UNC, device, other-drive and POSIX -C targets: no hit, and never a filesystem call (real mode)
    (False, _B, {"command": "git -C \\\\evil.example\\share\\r commit -m x"}, "UNC -C target is never touched", {"root": _ROOT, "cwd": _ROOT, "no_fs": True}),
    (False, _B, {"command": "git -C //evil.example/share/r commit -m x"}, "UNC with slashes is never touched", {"root": _ROOT, "cwd": _ROOT, "no_fs": True}),
    (False, _B, {"command": "git -C D:\\elsewhere\\r commit -m x"}, "another drive is never touched", {"root": _ROOT, "cwd": _ROOT, "no_fs": True}),
    (False, _B, {"command": "git -C /etc/repo commit -m x"}, "POSIX path is never touched", {"root": _ROOT, "cwd": _ROOT, "no_fs": True}),
    (False, _B, {"command": "cd \\\\evil.example\\share && git commit -m x"}, "cd to a UNC path is never touched", {"root": _ROOT, "cwd": _ROOT, "no_fs": True}),
]
