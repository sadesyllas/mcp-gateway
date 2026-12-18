#!/usr/bin/env python3
"""Manage MCPKoskino's local Colima portal. See docs/local-https.md."""

import argparse
import ipaddress
import os
from pathlib import Path
import re
import secrets
import shutil
import socket
import stat
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
HOST = "atlassian-mcp.mcpkoskino.test"
LOCAL = Path.home() / ".mcpkoskino" / "atlassian-mcp"
DEPLOYMENT = LOCAL.with_name("atlassian-mcp-live")
OPENSSL = os.environ.get("OPENSSL", "openssl")


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def certificate(folder, name):
    key, cert = folder / (name + ".key"), folder / (name + ".crt")
    dns = HOST if name == "portal" else name
    extensions = ["-addext", "basicConstraints=critical,CA:FALSE"]
    if name == "portal":
        extensions += ["-addext", "subjectAltName=DNS:" + HOST, "-addext", "extendedKeyUsage=serverAuth",
                       "-addext", "keyUsage=critical,digitalSignature,keyEncipherment"]
    run(OPENSSL, "req", "-newkey", "rsa:2048", "-nodes", "-x509", "-sha256", "-days", "30",
        "-subj", "/CN=" + dns, "-keyout", key, "-out", cert, *extensions, stderr=subprocess.PIPE)
    if name != "provider":
        run(OPENSSL, "pkcs12", "-export", "-inkey", key, "-in", cert, "-out", folder / (name + ".pfx"),
            "-passout", "pass:", "-keypbe", "AES-256-CBC", "-certpbe", "AES-256-CBC")
        key.unlink()


def create_project(folder):
    with (folder / "project").open("x") as stream:
        stream.write("mcpkoskino-local-" + secrets.token_hex(8))


def prepare(folder):
    folder.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    if folder.exists():
        return
    with tempfile.TemporaryDirectory(dir=folder.parent) as temp:
        staging = Path(temp)
        for name in ("portal", "provider", "oauth_signing", "oauth_encryption"):
            certificate(staging, name)
        password = secrets.token_hex(32)
        (staging / "postgres_password").write_text(password)
        (staging / "oauth_database").write_text("Host=postgres;Database=postgres;Username=postgres;Password=" + password)
        (staging / "proxy_secret").write_text(secrets.token_hex(32))
        create_project(staging)
        shutil.copytree(ROOT / "config/examples/local", staging / "config")
        staging.rename(folder)


def project_id(folder):
    project = (folder / "project").read_text()
    if not re.fullmatch("mcpkoskino-local-[a-f0-9]{16}", project):
        raise SystemExit("Unrecognized local project.")
    return project


def compose(folder, *args, **kwargs):
    project = project_id(folder)
    normal = folder == DEPLOYMENT
    override = [] if normal else ["-f", "tests/https/controlled.yaml"]
    env = dict(os.environ, LOCAL_DIR=str(folder), LOCAL_UID=str(os.getuid()),
               SECRET_DIR=str(folder / "secrets" if normal else folder),
               TLS_DIR=str(LOCAL if normal else folder))
    return run("docker", "--context", "colima", "compose", "-p", project, "-f", "compose.yaml",
               "-f", "compose.https.yaml", *override, *args, env=env, cwd=ROOT, **kwargs)


def stop_forward(folder):
    control = folder / "tunnel.sock"
    try:
        original = control.lstat()
    except FileNotFoundError:
        return
    if not stat.S_ISSOCK(original.st_mode) or original.st_uid != os.getuid():
        raise SystemExit("Unexpected tunnel control path. Check the local project directory.")
    try:
        run("ssh", "-F", "/dev/null", "-S", control, "-O", "exit", "colima", timeout=5)
    except subprocess.CalledProcessError:
        # SSH also fails for live masters that refused shutdown. Only remove the
        # same socket after the kernel confirms there is no listener behind it.
        with socket.socket(socket.AF_UNIX) as probe:
            probe.settimeout(1)
            try:
                probe.connect(str(control))
            except ConnectionRefusedError:
                if os.path.samestat(original, control.lstat()):
                    control.unlink()
                    return
        raise


def forward(folder):
    # Avoid Lima's automatic port publishing. Use a separate control socket so
    # closing our own tunnel never terminates the VM's shared SSH connection.
    stop_forward(folder)
    portal = compose(folder, "ps", "-q", "portal", stdout=subprocess.PIPE, text=True).stdout.strip()
    address = run("docker", "--context", "colima", "inspect", "-f",
                  "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}",
                  portal, stdout=subprocess.PIPE, text=True).stdout.strip()
    target = ipaddress.IPv4Address(address)
    config = folder / "ssh.config"
    with config.open("w") as stream:
        run("colima", "ssh-config", "--profile", "default", stdout=stream)
    run("ssh", "-F", config, "-M", "-S", folder / "tunnel.sock", "-fN",
        "-o", "ControlPersist=no", "-o", "ExitOnForwardFailure=yes",
        "-L", f"127.0.0.1:18443:{target}:8443", "colima")


def up(folder):
    if folder == DEPLOYMENT:
        if not (LOCAL / "portal.pfx").is_file() or not (folder / "config").is_dir():
            raise SystemExit("Prepare the local TLS certificate and private deployment first.")
        if not (folder / "project").exists():
            create_project(folder)
    else:
        prepare(folder)
    compose(folder, "up", "-d", "--build", "--wait", "--wait-timeout", "90")
    compose(folder, "exec", "-T", "portal", "dotnet", "MCPKoskino.Portal.Host.dll", "--validate")
    forward(folder)


def down(folder):
    if (folder / "project").exists():
        project_id(folder)
        stop_forward(folder)
        compose(folder, "down", "--volumes", "--rmi", "local")


def main():
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["up", "down"])
    parser.add_argument("--deployment", action="store_true", help="Use the normal image and separately prepared private mounts.")
    args = parser.parse_args()
    folder = DEPLOYMENT if args.deployment else LOCAL
    if any(path.is_symlink() or path.resolve().is_relative_to(ROOT) for path in (LOCAL, folder)):
        raise SystemExit("Local files must be outside the checkout.")
    if args.action == "up":
        up(folder)
    else:
        down(folder)


if __name__ == "__main__":
    main()
