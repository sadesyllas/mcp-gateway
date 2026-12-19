#!/usr/bin/env python3
"""Supervised Cloudflare check. Only call whoami after verifying the exact allowlist."""

import sys

sys.dont_write_bytecode = True
from oauth_probe import check, post, run

TOOL = "cf__whoami"
TOOLS = (TOOL, "cf__search", "cf__docs")


def verify(redemption, send=post):
    check(redemption, TOOLS, TOOL, send)


if __name__ == "__main__":
    run(verify, __doc__)
