"""Read-only view of a git repository: which one a directory belongs to, and its current branch.

Only files are read (.git, HEAD, commondir, refs/heads/<name>, packed-refs); git is never run.
A path is touched only after a lexical gate: an absolute drive path on the project root's drive.
UNC, device, other-drive and POSIX paths are never stat'ed (a UNC stat is a network call).

The self-test and the replay fake the repositories with call.fake["repos"]:
    {worktree path: {"branch": "master" | None (detached), "refs": [branch names] | None (all exist)}}
and then no filesystem call is made at all.
"""

import ntpath
import os
import re

from . import paths

MAX_UP = 40            # directories walked upwards looking for .git
MAX_READ = 1 << 20     # bytes read from any one file
_NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._/-]*$")
_REMOTE_RE = re.compile(r'^[ \t]*\[remote[ \t]+"([^"\r\n]{1,100})"[ \t]*\]', re.M)
DEFAULT_REMOTE = "origin"


class Repo(object):
    __slots__ = ("ident", "gitdir", "common", "fake")

    def __init__(self, ident, gitdir=None, common=None, fake=None):
        self.ident = ident      # comparable identity: the common git dir, resolved
        self.gitdir = gitdir
        self.common = common
        self.fake = fake        # the fake repo's dict, in the self-test and replay


def _read(path, limit=4096):
    with open(path, "rb") as fh:
        return fh.read(limit).decode("utf-8", "replace")


def _fake_repos(call):
    fake = getattr(call, "fake", None)
    if isinstance(fake, dict) and isinstance(fake.get("repos"), dict):
        return fake["repos"]
    return None


def _from_gitdir(gitdir, call):
    """Repo for a git directory (a linked worktree's points at its common directory)."""
    if not paths.is_local_abs(gitdir, call.root):
        return None
    common = gitdir
    try:
        link = _read(ntpath.join(gitdir, "commondir")).strip()
        if link:
            common = paths.join(gitdir, link) or gitdir
            if not paths.is_local_abs(common, call.root):
                return None
    except OSError:
        pass
    try:
        ident = ntpath.normcase(os.path.realpath(common))
    except (OSError, ValueError):
        ident = paths.lex(common)
    return Repo(ident, gitdir, common)


def find(path, call):
    """The Repo that directory `path` belongs to, or None. Never raises."""
    try:
        return _find(path, call)
    except (OSError, ValueError):
        return None


def _find(path, call):
    if not path:
        return None
    fake = _fake_repos(call)
    if fake is not None:
        want = paths.lex(path)
        best = None
        for key, state in fake.items():
            k = paths.lex(key)
            if (want == k or want.startswith(k + "\\")) and (best is None or len(k) > len(best[0])):
                best = (k, state)
        return Repo(best[0], fake=best[1] if isinstance(best[1], dict) else {}) if best else None
    path = ntpath.normpath(path)
    if not paths.is_local_abs(path, call.root):
        return None
    d = path
    for _ in range(MAX_UP):
        dot = ntpath.join(d, ".git")
        if os.path.isdir(dot):
            return _from_gitdir(dot, call)
        if os.path.isfile(dot):
            first = _read(dot).strip().splitlines()[:1]
            if first and first[0].startswith("gitdir:"):
                target = paths.join(d, first[0][7:].strip())
                return _from_gitdir(target, call) if target else None
            return None
        parent = ntpath.dirname(d)
        if parent == d:
            break
        d = parent
    return None


def head_branch(repo, call):
    """The branch HEAD points at, or None (detached, unreadable, or a fake repo with none)."""
    if repo is None:
        return None
    if repo.fake is not None:
        return repo.fake.get("branch")
    try:
        head = _read(ntpath.join(repo.gitdir, "HEAD")).strip()
    except OSError:
        return None
    return head[len("ref: refs/heads/"):] if head.startswith("ref: refs/heads/") else None


def remotes(repo, call):
    """Names of the repository's remotes, read from its config; ("origin",) when none can be read.
    A fake repo lists them under "remotes"."""
    if repo is None:
        return (DEFAULT_REMOTE,)
    if repo.fake is not None:
        listed = repo.fake.get("remotes")
        return tuple(listed) if listed is not None else (DEFAULT_REMOTE,)
    try:
        text = _read(ntpath.join(repo.common, "config"), MAX_READ)
    except OSError:
        return (DEFAULT_REMOTE,)
    found = tuple(dict.fromkeys(_REMOTE_RE.findall(text)))
    return found or (DEFAULT_REMOTE,)


def branch_exists(repo, name, call):
    """True when refs/heads/<name> exists (a fake repo with refs=None says yes to everything)."""
    if repo is None or not _NAME_RE.match(name or "") or ".." in name:
        return False
    if repo.fake is not None:
        refs = repo.fake.get("refs")
        return True if refs is None else name in refs
    try:
        if os.path.isfile(ntpath.join(repo.common, "refs", "heads", *name.split("/"))):
            return True
        packed = _read(ntpath.join(repo.common, "packed-refs"), MAX_READ).replace("\r", "")
        return (" refs/heads/" + name + "\n") in (packed + "\n")
    except OSError:
        return False
