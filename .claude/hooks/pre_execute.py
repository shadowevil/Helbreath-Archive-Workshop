"""PreToolUse entry point, matcher: Bash|PowerShell.  --self-test runs every rule's cases."""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from hooklib.runner import main  # noqa: E402

main()
