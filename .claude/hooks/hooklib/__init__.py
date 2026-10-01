"""Shared library for the project's Claude Code hooks.

Split by concern:
  paths     - project root, hook dir, hit log, transcript dir, Windows path helpers for commands
  calls     - normalises a hook payload into a Call and classifies its action(s)
  transcript- when did the session last do anything (reads the JSONL from the end)
  probe     - loopback-only HTTP health probe with a hard deadline
  shell     - splits a Bash or PowerShell command line into statements of words (quotes, heredocs,
              $(...), simple variables); pure text, linear and bounded
  gitrepo   - read-only view of a git repository: which one a directory is in, HEAD's branch
  gitcmd    - which git and gh commands a shell command runs, on which repository and branch
  registry  - discovers rule modules under rules/<action>/
  output    - hit log, redaction, the log-only / enforce decision
  config    - the enforce set and the kill switch
  runner    - evaluate() and the fail-open main() used by every entry point
  selftest  - runs every rule's must-fire / must-not-fire cases (and applies case fixtures)

Stdlib only. Everything printed is ASCII.
"""
