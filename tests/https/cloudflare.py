#!/usr/bin/env python3
"""Supervised Cloudflare check. Only call whoami after verifying the exact allowlist."""

import sys

sys.dont_write_bytecode = True
from oauth_probe import check, post, run

TOOL = "cf__whoami"
TOOLS = (TOOL, "cf__search", "cf__docs")
CHECKS = ("call", "list", "skip", "expiry", "disconnect")


def verify(redemption, send=post, *, mode="call"):
    """Only the default call check invokes whoami. Every other check uses listing alone."""
    if mode not in CHECKS:
        raise ValueError("Unknown check.")

    def wait_for_removal():
        action = "the grant expires" if mode == "expiry" else "you confirm Disconnect everywhere for cloudflare/default"
        input(f"Stay signed in. Press Return after {action} to check the list again. ")

    check(redemption, () if mode == "skip" else TOOLS, TOOL if mode == "call" else None, send,
          before_empty_relist=wait_for_removal if mode in ("expiry", "disconnect") else None)


if __name__ == "__main__":
    run(verify, __doc__, checks=CHECKS)
