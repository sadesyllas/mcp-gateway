#!/usr/bin/env python3
"""Optional per-user trust and exact hosts entry for the Mac running Colima."""

import argparse
import hashlib
import os
from pathlib import Path
import ssl
import subprocess
import sys

sys.dont_write_bytecode = True
from local_https import HOST, LOCAL, project_id, run

HOSTS = Path("/etc/hosts")
KEYCHAIN = Path.home() / "Library/Keychains/login.keychain-db"


def mapping(folder, install):
    # Only an exact line with this private profile's random marker belongs to us.
    entry = f"127.0.0.1 {HOST} # {project_id(folder)}"
    data = HOSTS.read_bytes()
    lines = data.decode().splitlines()
    sudo = ["sudo"] if sys.stdin.isatty() else ["sudo", "-n"]
    if install:
        addresses = set()
        for line in lines:
            fields = line.lower().split("#")[0].split()
            if HOST in [item.rstrip(".") for item in fields[1:]]:
                addresses.add(fields[0])
        if addresses == {"127.0.0.1"}:
            return
        if addresses or (data and not data.endswith(b"\n")):
            raise SystemExit("Check the existing hosts mapping or missing final newline. No change made.")
        run(*sudo, "/usr/bin/tee", "-a", HOSTS, input=(entry + "\n").encode(), stdout=subprocess.DEVNULL)
    elif entry in lines:
        pattern = entry.replace(".", "[.]")
        run(*sudo, "/usr/bin/sed", "-i", "", f"/^{pattern}$/d", HOSTS)


def trust(folder, install):
    cert = folder / "portal.crt"
    marker = folder / "trusted"
    digest = hashlib.sha256(ssl.PEM_cert_to_DER_cert(cert.read_text())).hexdigest().upper()
    if marker.exists() and marker.read_text() != digest:
        raise SystemExit("Certificate changed. Preserve the original fingerprint for cleanup.")
    if install:
        if not marker.exists():
            existing = run("security", "find-certificate", "-a", "-Z", KEYCHAIN, stdout=subprocess.PIPE)
            if digest.encode() in existing.stdout:
                raise SystemExit("This certificate already exists outside our managed trust settings.")
            run("security", "add-trusted-cert", "-r", "trustRoot", "-p", "ssl", "-s", HOST, "-k", KEYCHAIN, cert)
            marker.write_text(digest)
        run("security", "verify-cert", "-q", "-L", "-p", "ssl", "-n", HOST, "-c", cert)
    elif marker.exists():
        run("security", "delete-certificate", "-Z", digest, "-t", KEYCHAIN)
        marker.unlink()


if __name__ == "__main__":
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["install", "remove"])
    install = parser.parse_args().action == "install"
    try:
        mapping(LOCAL, install)
        trust(LOCAL, install)
    except subprocess.CalledProcessError:
        raise SystemExit("Authorization or verification failed. Run in Terminal, or use remove to undo partial setup.")
