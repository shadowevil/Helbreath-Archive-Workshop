"""Where things live. Nothing project-specific: the root comes from CLAUDE_PROJECT_DIR."""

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
