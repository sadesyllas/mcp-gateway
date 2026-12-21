#!/usr/bin/env python3
"""Optional per-user trust and exact hosts entry for the Mac running Colima."""

import argparse
import os
from pathlib import Path
import subprocess
import sys

sys.dont_write_bytecode = True
from local_profile import PRIOR_LOCAL, check_mount, check_profile_roots, require_home
from local_https import NAMES, PREVIOUS_NAMES, LOCAL, check_certificate, check_return, project_id, run, verified_fingerprint

HOSTS = Path("/etc/hosts")
KEYCHAIN = Path.home() / "Library/Keychains/login.keychain-db"


def mapping(folder, install, names=NAMES):
    # Only an exact line with this private profile's random marker belongs to us.
    data = HOSTS.read_bytes()
    lines = data.decode().splitlines()
    sudo = ["sudo"] if sys.stdin.isatty() else ["sudo", "-n"]
    additions = []
    for host in names:
        entry = f"127.0.0.1 {host} # {project_id(folder)}"
        if install:
            addresses = set()
            for line in lines:
                fields = line.lower().split("#")[0].split()
                if host in [item.rstrip(".") for item in fields[1:]]:
                    addresses.add(fields[0])
            if addresses == {"127.0.0.1"}:
                continue
            if addresses or (data and not data.endswith(b"\n")):
                raise SystemExit("Check the existing hosts mapping or missing final newline. No change made.")
            additions.append(entry + "\n")
        elif entry in lines:
            pattern = entry.replace(".", "[.]")
            run(*sudo, "/usr/bin/sed", "-i", "", f"/^{pattern}$/d", HOSTS)
    if additions:
        run(*sudo, "/usr/bin/tee", "-a", HOSTS, input="".join(additions).encode(), stdout=subprocess.DEVNULL)


def trust(folder, install):
    if install:
        check_certificate(folder)
    cert = folder / "portal.crt"
    marker = folder / "trusted"
    digest = verified_fingerprint(folder)
    owned = marker.exists()
    if not owned and not install:
        return

    def present():
        result = run("security", "find-certificate", "-a", "-Z", KEYCHAIN, stdout=subprocess.PIPE)
        return digest.encode() in result.stdout.upper()

    exists = present()
    if not install:
        if exists:
            run("security", "delete-certificate", "-Z", digest, "-t", KEYCHAIN)
        marker.unlink()
        return

    if exists and not owned:
        raise SystemExit("This certificate already exists outside our managed trust settings.")
    if not exists:
        # Record intent atomically before asking Keychain to change trust. After a
        # crash the exact fingerprint and actual keychain state allow either retry or undo.
        if not owned:
            pending = folder / "trusted.pending"
            pending.write_text(digest)
            pending.replace(marker)
        try:
            run("security", "add-trusted-cert", "-r", "trustRoot", "-p", "ssl", "-k", KEYCHAIN, cert)
        except subprocess.CalledProcessError:
            if not present():
                marker.unlink()
            raise
    for host in NAMES:
        run("security", "verify-cert", "-q", "-L", "-p", "ssl", "-n", host, "-c", cert)


def configure(folder, install, previous=False):
    project_id(folder)
    if install:
        if previous:
            raise SystemExit("Previous addresses are supported for removal only.")
        check_mount(folder / "config")
        check_return(folder / "config", folder)
        mapping(folder, True)
        trust(folder, True)
    else:
        # Validate ownership before touching even the exact tagged lines.
        # A retry is safe if removal stopped after deleting the certificate.
        trust(folder, False)
        mapping(folder, False, PREVIOUS_NAMES if previous else NAMES)


if __name__ == "__main__":
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["install", "remove"])
    parser.add_argument("--previous", action="store_true", help="Remove only the previous profile's integration.")
    args = parser.parse_args()
    require_home()
    check_profile_roots()
    try:
        configure(PRIOR_LOCAL if args.previous else LOCAL, args.action == "install", args.previous)
    except subprocess.CalledProcessError:
        raise SystemExit("Authorization or verification failed. Run in Terminal, or use remove to undo partial setup.")
