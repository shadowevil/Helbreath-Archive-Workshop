"""What git and gh commands a Bash or PowerShell command runs, and what branch the project's
repository is on when each one does.

    analyse(call) -> Analysis(git=[GitCall], gh=[[Word]])      (memoised on call.cache)

- git calls are listed only when they act on THIS project's repository: the repository that holds
  call.root, reached by the session's cwd (call.cwd, else call.root), by `git -C <dir>` (relative
  paths and Git Bash /c/... paths resolved), or by a `cd` earlier in the same command. A repository
  somewhere else (a sibling project, a worktree of another clone) is not ours and is not listed.
  `--git-dir` / `--work-tree`, an unresolvable directory ($VAR, ~) or a path off the project's
  drive: not listed (the hook fails open).
- branch is the branch HEAD points at when the call runs. It starts as .git/HEAD and follows
  `git switch` / `git checkout` earlier in the same command line, so "git switch master; git
  commit" is seen as a commit on master. None means detached or unknown.
- the walk goes into $(...), backticks, `bash -c '...'`, `sh -c`, `pwsh -Command`, `cmd /c`,
  `eval` and `Invoke-Expression`, to MAX_DEPTH, and sees through env/command/exec/sudo/time
  prefixes, `&`, git.exe and a leading VAR=value. An echo, a heredoc, a here-string, a comment or
  an argument that merely contains the words "git commit" is not a command and never listed.
"""

import ntpath
import re

from . import config, gitrepo, paths, shell

_CD = frozenset(("cd", "chdir", "pushd", "set-location", "sl", "push-location"))
_BASH = frozenset(("bash", "sh", "zsh", "dash", "ksh"))
_PWSH = frozenset(("pwsh", "powershell"))
# Wrappers that run the command after them -> their options that take a value as a separate word.
_WRAPPERS = {
    "command": (), "exec": (), "nohup": (), "time": (), "setsid": (), "stdbuf": (),
    "sudo": ("-u", "-g", "-h", "-p", "-C", "-D", "-r", "-t", "-U", "-T"),
    "env": ("-u", "-C", "-S"),
    "timeout": ("-s", "-k", "--signal", "--kill-after"),
    "nice": ("-n", "--adjustment"),
    "ionice": ("-c", "-n", "-p", "-P", "-u", "--class", "--classdata"),
    "xargs": ("-n", "-I", "-P", "-d", "-L", "-E", "-s", "-a", "--max-args", "--max-procs",
              "--delimiter", "--max-lines", "--arg-file"),
}
_PREFIX = frozenset(("&", ".", "builtin", "!", "if", "then", "else", "elif", "do", "while", "until",
                     "{", "}", "call")) | frozenset(_WRAPPERS)
_DURATION = re.compile(r"^\d+(?:\.\d+)?[smhd]?$")
_ASSIGN = re.compile(r"^[A-Za-z_][A-Za-z0-9_]*=")
_BASH_C = re.compile(r"^-[A-Za-z]*c[A-Za-z]*$")
_PWSH_C = re.compile(r"(?i)^-c(?:o(?:m(?:m(?:a(?:nd?)?)?)?)?)?$")
_GLOBAL_VALUE = frozenset(("-c", "--namespace", "--super-prefix", "--config-env"))
MAX_GIT_CALLS = 200      # git commands analysed in one command line; the rest are not looked at


class GitCall(object):
    __slots__ = ("sub", "args", "branch", "remotes")

    def __init__(self, sub, args, branch, remotes=()):
        self.sub = sub          # "commit", "push", ... (lower-case)
        self.args = args        # [shell.Word] after the subcommand
        self.branch = branch    # HEAD's branch when it runs, or None
        self.remotes = remotes  # the repo's remote names (filled in for `merge` only)


class Analysis(object):
    __slots__ = ("git", "gh")

    def __init__(self):
        self.git = []           # [GitCall] on the project's repository
        self.gh = []            # [[Word]] after `gh`


def _base(word):
    name = re.split(r"[\\/]", word.text.lower())[-1]
    return re.sub(r"\.(?:exe|cmd|bat)$", "", name)


def _parse_git(words):
    """(subcommand Word, [arg Word], [-C Word], odd) or None. odd: --git-dir / --work-tree seen."""
    i, n, c_paths, odd = 0, len(words), [], False
    while i < n:
        t = words[i].text
        if t == "-C":
            if i + 1 >= n:
                return None
            c_paths.append(words[i + 1])
            i += 2
        elif t in _GLOBAL_VALUE:
            i += 2
        elif t in ("--git-dir", "--work-tree"):
            odd = True
            i += 2
        elif t.startswith(("--git-dir=", "--work-tree=")):
            odd = True
            i += 1
        elif t.startswith("-"):
            i += 1
        else:
            break
    if i >= n or words[i].dyn:
        return None
    return words[i], words[i + 1:], c_paths, odd


class _Walk(object):
    def __init__(self, call, result):
        self.call = call
        self.res = result
        cwd = paths.to_native(call.cwd) if call.cwd else None
        # A cwd that is not an absolute drive path (empty, relative, odd) cannot place the command:
        # the project root is the best answer, and the hook never gives up on a call for it.
        self.cwd = ntpath.normpath(cwd) if paths.is_drive_abs(cwd) else call.root
        self.remote_names = {}
        self.branches = {}          # repo ident -> branch the walk believes HEAD is on
        self.found = {}             # directory -> Repo | None, so a loop of git calls stats once
        self.budget = [shell.MAX_UNITS]
        self.project = gitrepo.find(call.root, call)

    def run(self, text, sh, depth):
        self.walk(shell.statements(text, sh, self.budget, depth), sh, depth)

    def walk(self, stmts, sh, depth):
        for stmt in stmts:
            for inner in stmt.subs:                 # $(...) and backticks run first
                saved = self.cwd
                self.walk(inner, sh, depth + 1)
                self.cwd = saved
            self.statement(stmt.words, sh, depth)

    def nested(self, text, sh, depth):
        saved = self.cwd
        self.run(text, sh, depth + 1)
        self.cwd = saved

    # ---- one simple command ----------------------------------------------------------------

    def statement(self, words, sh, depth):
        i, n = 0, len(words)
        while i < n and not words[i].dyn:
            t = words[i].text.lower()
            if t in _PREFIX:
                i += 1
                takes_value = _WRAPPERS.get(t)
                if takes_value is not None:
                    while i < n and words[i].text.startswith("-") and not words[i].quoted:
                        i += 2 if words[i].text in takes_value else 1
                    if t == "timeout" and i < n and _DURATION.match(words[i].text):
                        i += 1
            elif sh == "bash" and _ASSIGN.match(words[i].text):
                i += 1
            else:
                break
        if i >= n or words[i].dyn:
            return
        cmd, rest = _base(words[i]), words[i + 1:]
        if cmd == "git":
            self.git(rest)
        elif cmd == "gh":
            self.res.gh.append(rest)
        elif cmd in _CD:
            self.chdir(rest)
        elif depth >= shell.MAX_DEPTH:
            return
        elif cmd in _BASH:
            for k, w in enumerate(rest):
                if _BASH_C.match(w.text):
                    if k + 1 < len(rest):
                        self.nested(rest[k + 1].text, "bash", depth)
                    break
        elif cmd in _PWSH:
            for k, w in enumerate(rest):
                if _PWSH_C.match(w.text):
                    self.nested(" ".join(x.text for x in rest[k + 1:]), "pwsh", depth)
                    break
        elif cmd == "cmd":
            for k, w in enumerate(rest):
                if w.text.lower() in ("/c", "/k"):
                    self.nested(" ".join(x.text for x in rest[k + 1:]), "bash", depth)
                    break
        elif cmd == "eval":
            self.nested(" ".join(x.text for x in rest), "bash", depth)
        elif cmd in ("invoke-expression", "iex"):
            self.nested(" ".join(x.text for x in rest), "pwsh", depth)

    def chdir(self, words):
        target = None
        for w in words:
            if not w.text.startswith("-") or w.quoted:
                target = w
                break
        if target is None or target.dyn:
            self.cwd = None                                 # cd, cd -, cd $X: unknown from here on
        else:
            self.cwd = paths.join(self.cwd, target.text)

    # ---- git ---------------------------------------------------------------------------------

    def git(self, words):
        parsed = _parse_git(words)
        if parsed is None or parsed[3]:
            return
        sub, args, c_paths, _odd = parsed
        target = self.cwd
        for w in c_paths:
            target = None if w.dyn else paths.join(target, w.text)
        if len(self.res.git) >= MAX_GIT_CALLS:
            return
        if target and target not in self.found:
            self.found[target] = gitrepo.find(target, self.call)
        repo = self.found.get(target) if target else None
        if repo is None or self.project is None or repo.ident != self.project.ident:
            return
        if repo.ident not in self.branches:
            self.branches[repo.ident] = gitrepo.head_branch(repo, self.call)
        name = sub.text.lower()
        names = ()
        if name == "merge":
            if repo.ident not in self.remote_names:
                self.remote_names[repo.ident] = gitrepo.remotes(repo, self.call)
            names = self.remote_names[repo.ident]
        self.res.git.append(GitCall(name, args, self.branches[repo.ident], names))
        if name in ("switch", "checkout"):
            self.track(repo, name, args)

    def set_branch(self, repo, word):
        self.branches[repo.ident] = None if word is None or word.dyn else word.text

    def track(self, repo, sub, args):
        """Follow `git switch` / `git checkout` so a later call in the same command sees the new HEAD."""
        if sub == "checkout" and any(w.text == "--" for w in args):
            return                                          # restoring paths, not switching
        k, n = 0, len(args)
        while k < n:
            t = args[k].text
            if t in ("-c", "-C", "--create", "--force-create", "--orphan") and sub == "switch" or (
                    t in ("-b", "-B", "--orphan") and sub == "checkout"):
                self.set_branch(repo, args[k + 1] if k + 1 < n else None)
                return
            if t in ("-d", "--detach"):
                self.set_branch(repo, None)
                return
            if t.startswith("-"):
                k += 1
                continue
            word = args[k]
            if sub == "switch" or word.dyn or word.text in config.PROTECTED_BRANCHES or gitrepo.branch_exists(
                    repo, word.text, self.call):
                self.set_branch(repo, word)
            return


def analyse(call):
    """The Analysis of call.command, computed once per call."""
    got = call.cache.get("gitcmd")
    if got is not None:
        return got
    result = Analysis()
    call.cache["gitcmd"] = result
    if call.command and shell.mentions(call.command):
        _Walk(call, result).run(call.command, "pwsh" if call.tool == "PowerShell" else "bash", 0)
    return result
