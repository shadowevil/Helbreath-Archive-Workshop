"""no-push-to-master - master moves only by `gh pr merge`, so no git push may target it.

Checked: a Bash or PowerShell command that runs `git push` on THIS project's repository (see
hooklib/gitcmd.py for how the repository, the cwd, `-C`, `cd` and `git switch master && ...` are
resolved) and can move a protected branch (config.PROTECTED_BRANCHES, today master and main):

  - a refspec whose destination is the branch: `origin master`, `origin HEAD:master`,
    `origin +wb-07:refs/heads/master`, `origin :master` (delete), `--delete origin master`, or a
    glob destination (`refs/heads/*:refs/heads/*`);
  - `HEAD` (or `@`) as the destination, or no refspec at all (`git push`, `git push origin`,
    `git push -u origin`), when HEAD is on a protected branch - the current branch goes out;
  - `--all` and `--mirror`, which push every local branch, master included.

Not a hit: pushing a wb- branch (`origin wb-07`, `-u origin HEAD` from a wb- branch), a source of
master with another destination (`origin master:wb-07`), `--tags` alone, and `-n` / `--dry-run`.
The remote is not looked at: master going to any remote is the same act.

Not checkable: a push made by another tool (an IDE, a script, a Python subprocess, `gh` itself),
`gh api` writes to refs, a refspec held in a variable the parser cannot resolve, push.default and
remote.<name>.push config (a bare `git push` is judged by HEAD only), --git-dir/--work-tree, and a
repository that is not this project's.
"""

from hooklib import gitcmd
from hooklib.config import PROTECTED_BRANCHES

ID = "no-push-to-master"
ACTIONS = ("execute",)
SINCE = "2026-09-30T23:55:18"
SOURCE = ('user rule 2026-09-30: "yes from now on you merge as needed, but work in branches and '
          'utilize PR\'s"; CLAUDE.md "Git, backups, changelogs": "nothing reaches `master` except '
          'through a PR" - master moves by `gh pr merge --merge`, never by a push.')
MESSAGE = (
    "Nothing is pushed to master. Push the wb-NN-<name> branch (git push -u origin wb-NN-<name>), "
    "open a PR (gh pr create) and land it with gh pr merge --merge: that merge is the only thing "
    "that moves master. CLAUDE.md 'Git, backups, changelogs'."
)

_VALUE_OPTS = frozenset(("-o", "--push-option", "--receive-pack", "--exec", "--repo"))


def _evidence(gc):
    """Why this git push can move a protected branch, or None."""
    args, n = gc.args, len(gc.args)
    pos, dry, tags, every, repo_opt, k = [], False, False, "", False, 0
    while k < n:
        t = args[k].text
        if t == "--":
            pos.extend(args[k + 1:])
            break
        if t in _VALUE_OPTS:
            repo_opt = repo_opt or t == "--repo"
            k += 2
            continue
        if t in ("--all", "--mirror"):
            every = t
        elif t == "--dry-run":
            dry = True
        elif t == "--tags":
            tags = True
        elif t.startswith("-") and not t.startswith("--") and len(t) > 1 and t[1:].isalpha():
            dry = dry or "n" in t[1:]
        elif not t.startswith("-"):
            pos.append(args[k])
        k += 1
    if dry:
        return None
    if every:
        return "git push %s pushes every local branch, protected ones included" % every
    refspecs = pos if repo_opt else pos[1:]
    if not refspecs:
        if tags:
            return None
        return ("git push with no refspec pushes the current branch (%s)" % gc.branch
                if gc.branch in PROTECTED_BRANCHES else None)
    for w in refspecs:
        if w.dyn:
            continue
        src, colon, dst = w.text.lstrip("+").partition(":")
        if not colon:
            dst = src
        if dst in ("HEAD", "@"):
            dst = gc.branch or ""
        if dst.startswith("refs/heads/"):
            dst = dst[len("refs/heads/"):]
        if dst in PROTECTED_BRANCHES:
            return "git push to %s (refspec %s)" % (dst, w.text[:60])
        if "*" in dst:
            return "git push with a glob destination (%s) can include %s" % (w.text[:60], PROTECTED_BRANCHES[0])
    return None


def check(call):
    for gc in gitcmd.analyse(call).git:
        if gc.sub == "push":
            found = _evidence(gc)
            if found:
                return found
    return None


_ROOT = r"C:\work\project"
_OTHER = r"C:\work\other"
_WB = "wb-07-merge-via-prs"


def _fx(branch=_WB, cwd=_ROOT, other="master", **extra):
    repos = {_ROOT: {"branch": branch, "refs": ["master", _WB, "wb-08-next"]},
             _OTHER: {"branch": other, "refs": ["master"]}}
    fx = {"root": _ROOT, "cwd": cwd, "fake": {"repos": repos}}
    fx.update(extra)
    return fx


_M = _fx("master")
_W = _fx()
_B, _P = "Bash", "PowerShell"

# (must_fire, tool, tool_input, note[, fixture]); the fixture is applied by the self-test only.
CASES = [
    # ---- must fire --------------------------------------------------------------------------
    (True, _B, {"command": "git push origin master"}, "push origin master", _W),
    (True, _B, {"command": "git push origin main"}, "main is protected too", _W),
    (True, _B, {"command": "git push -u origin master"}, "push -u origin master", _W),
    (True, _B, {"command": "git push origin HEAD:master"}, "HEAD:master", _W),
    (True, _B, {"command": "git push origin wb-07-merge-via-prs:master"}, "branch:master", _W),
    (True, _B, {"command": "git push origin +HEAD:master"}, "forced HEAD:master", _W),
    (True, _B, {"command": "git push --force-with-lease origin wb-07:refs/heads/master"}, "full ref destination", _W),
    (True, _B, {"command": "git push origin :master"}, "deleting master", _W),
    (True, _B, {"command": "git push --delete origin master"}, "--delete origin master", _W),
    (True, _B, {"command": "git push origin wb-07 master"}, "master among several refspecs", _W),
    (True, _B, {"command": "git push origin 'refs/heads/*:refs/heads/*'"}, "glob destination", _W),
    (True, _B, {"command": "git push --all"}, "--all", _W),
    (True, _B, {"command": "git push origin --all"}, "--all with a remote", _W),
    (True, _B, {"command": "git push --mirror origin"}, "--mirror", _W),
    (True, _B, {"command": "git push"}, "bare push while on master", _M),
    (True, _B, {"command": "git push origin"}, "push origin while on master", _M),
    (True, _B, {"command": "git push -u origin HEAD"}, "HEAD while on master", _M),
    (True, _B, {"command": "git push origin HEAD:refs/heads/main"}, "HEAD to main", _fx("main")),
    (True, _P, {"command": "git -C C:\\work\\project remote -v; git -C C:\\work\\project push origin master; git -C C:\\work\\project log"}, "the PM's own earlier command, PowerShell", _fx("master", _OTHER)),
    (True, _B, {"command": "git -C /c/work/project push origin master"}, "Git Bash path", _fx(_WB, _OTHER)),
    (True, _B, {"command": "git switch master && git push"}, "switch to master, then push", _W),
    (True, _B, {"command": "git push --repo origin master"}, "--repo, then refspecs only", _W),
    (True, _B, {"command": "git push -- origin master"}, "-- then master", _W),
    (True, _B, {"command": "bash -c 'git push origin master'"}, "bash -c", _W),
    (True, _B, {"command": "timeout 20 git push origin master"}, "timeout around the push", _W),
    (True, _B, {"command": "nice -n 5 git push"}, "nice, bare push on master", _M),
    (True, _B, {"command": "git push origin master"}, "relative cwd falls back to the project root", _fx(_WB, "src\\sub")),
    (True, _B, {"command": "echo ok && git push origin master 2>&1 | tail -3"}, "after &&, with a redirect and a pipe", _W),
    (True, _B, {"command": "G=\"git -C C:/work/project\"; $G push origin master"}, "variable holding git -C", _fx(_WB, _OTHER)),
    (True, _B, {"command": "git commit -m \"$(cat <<'EOF'\nFix the parser (it didn't work) and (maybe) more\nEOF\n)\" && git push origin master"},
     "push after a commit whose message is a heredoc in $( ) with an apostrophe and parentheses", _W),
    (True, _P, {"command": "$m = $(Get-Date); git push origin master"}, "PowerShell $( ) before the push", _W),
    # ---- must not fire ----------------------------------------------------------------------
    (False, _B, {"command": "git commit -m \"$(cat <<'EOF'\nDocs: never run git push origin master (it's banned)\nEOF\n)\" && git push -u origin HEAD"},
     "the heredoc message mentions the push, the real push is of a wb- branch", _W),
    (False, _B, {"command": "git push -u origin wb-07-merge-via-prs"}, "push a wb- branch", _W),
    (False, _B, {"command": "git push origin wb-07-merge-via-prs"}, "push origin <branch>", _W),
    (False, _B, {"command": "git push -u origin HEAD"}, "HEAD from a wb- branch", _W),
    (False, _B, {"command": "git push"}, "bare push from a wb- branch", _W),
    (False, _B, {"command": "git push origin master:wb-07-copy"}, "master only as the source", _W),
    (False, _B, {"command": "git push origin HEAD:wb-07-merge-via-prs"}, "HEAD to a wb- ref", _W),
    (False, _B, {"command": "git push origin HEAD:refs/for/master"}, "refs/for/master is not master", _W),
    (False, _B, {"command": "git push --tags"}, "tags only", _M),
    (False, _B, {"command": "git push --tags origin"}, "tags only, with a remote", _M),
    (False, _B, {"command": "git push -n origin master"}, "dry run", _W),
    (False, _B, {"command": "git push --dry-run origin master"}, "--dry-run", _W),
    (False, _B, {"command": "git push -nu origin master"}, "clustered -nu is a dry run", _W),
    (False, _B, {"command": "git push origin HEAD"}, "detached HEAD has no known destination", _fx(None)),
    (False, _B, {"command": "git push origin master"}, "another repository's master is not ours", _fx(_WB, _OTHER, "master")),
    (False, _B, {"command": "git -C C:/work/other push origin master"}, "git -C another repository", _fx(_WB, _ROOT, "master")),
    (False, _B, {"command": "git push origin $BRANCH"}, "unresolvable refspec: fails open", _W),
    (False, _B, {"command": "timeout 20 git push -u origin wb-07-merge-via-prs"}, "timeout around a wb- push", _W),
    (False, _B, {"command": "timeout 20 echo git push origin master"}, "timeout around an echo", _W),
    (False, _B, {"command": "git switch -c wb-08-next && git push -u origin HEAD"}, "new branch from master, then push it", _M),
    (False, _B, {"command": "echo \"git push origin master\""}, "echo mentioning the push", _W),
    (False, _B, {"command": "cat > README.md <<'EOF'\nrun git push origin master\nEOF"}, "heredoc body", _W),
    (False, _P, {"command": "@'\ngit push origin master\n'@ | Set-Content x.md"}, "PowerShell here-string", _W),
    (False, _B, {"command": "git log origin/master..HEAD; git fetch origin master"}, "fetch and log, not push", _W),
    (False, _B, {"command": "gh pr merge 12 --merge --delete-branch"}, "the sanctioned way to move master", _W),
    (False, _B, {"command": "git push origin master"}, "outside every repository", _fx(_WB, r"C:\elsewhere")),
    (False, _B, {"command": "git -C \\\\evil.example\\share\\r push origin master"}, "UNC -C target is never touched", {"root": _ROOT, "cwd": _ROOT, "no_fs": True}),
    (False, _B, {"command": "git -C E:\\r push origin master"}, "another drive is never touched", {"root": _ROOT, "cwd": _ROOT, "no_fs": True}),
]
