"""UserPromptSubmit entry point (no matcher: it fires on every prompt). Advisory only: a rule's
message is added to the model's context, and nothing here can block a prompt.
--self-test runs every rule's cases."""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from hooklib.runner import main  # noqa: E402

main()
