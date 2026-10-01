"""Where things live. Nothing project-specific: the root comes from CLAUDE_PROJECT_DIR."""

import ntpath
import os
import re

# .../.claude/hooks
HOOKS_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
RULES_DIR = os.path.join(HOOKS_DIR, "rules")


def project_root(payload=None):
    """CLAUDE_PROJECT_DIR if set, else the directory holding .claude/."""
    env = os.environ.get("CLAUDE_PROJECT_DIR")
    if env:
        return os.path.abspath(env)
    return os.path.dirname(os.path.dirname(HOOKS_DIR))


def log_dir(root):
    return os.path.join(root, ".claude", "hooks", "logs")


def hit_log(root):
    return os.path.join(log_dir(root), "hits.jsonl")


def error_log(root):
    return os.path.join(log_dir(root), "errors.log")


def claude_config_dir():
    env = os.environ.get("CLAUDE_CONFIG_DIR")
    if env:
        return env
    return os.path.join(os.path.expanduser("~"), ".claude")


def transcripts_dir(root):
    """~/.claude/projects/<slug>, where the slug is the root with every non-alnum as '-'."""
    slug = re.sub(r"[^A-Za-z0-9]", "-", os.path.abspath(root))
    return os.path.join(claude_config_dir(), "projects", slug)


# ---- Windows path helpers for shell commands (lexical: nothing here touches the filesystem) ----

_GITBASH_DRIVE_RE = re.compile(r"^/(?:cygdrive/)?([A-Za-z])(?:/(.*))?$")
_DRIVE_ABS_RE = re.compile(r"^[A-Za-z]:[\\/]")
_BS = "\\"


def lex(path):
    """Lexical form for comparing paths: normpath + normcase, no trailing separator."""
    return ntpath.normcase(ntpath.normpath(path)).rstrip(_BS)


def to_native(path):
    """A path as written in a command -> Windows form. '/c/Users/x' (Git Bash) becomes
    'C:\\Users\\x', other '/' become a backslash. None for anything that cannot be resolved
    without the shell: '~', a variable, an empty string."""
    path = (path or "").strip()
    if not path or path[0] == "~" or "$" in path:
        return None
    m = _GITBASH_DRIVE_RE.match(path)
    if m:
        return m.group(1).upper() + ":" + _BS + (m.group(2) or "").replace("/", _BS)
    return path.replace("/", _BS)


def join(base, path):
    """Resolve `path` (as written in a command) against `base`; None when it cannot be known."""
    native = to_native(path)
    if native is None:
        return None
    if _DRIVE_ABS_RE.match(native):
        return ntpath.normpath(native)
    if native.startswith(_BS * 2):      # UNC or device form: returned as is, never touched
        return native
    if base is None:
        return None
    if native.startswith(_BS):          # rooted on the current drive
        return ntpath.normpath(ntpath.splitdrive(base)[0] + native)
    return ntpath.normpath(ntpath.join(base, native))


def is_drive_abs(path):
    """True for an absolute drive path (C:\\x or C:/x)."""
    return bool(path) and bool(_DRIVE_ABS_RE.match(path))


def is_local_abs(path, root):
    """True only for an absolute drive path on the project root's drive. UNC, device, other-drive
    and POSIX forms are never stat'ed (a UNC stat is a network call)."""
    if not path or not _DRIVE_ABS_RE.match(path):
        return False
    return ntpath.normcase(path[:2]) == ntpath.normcase(ntpath.splitdrive(root or "")[0])
