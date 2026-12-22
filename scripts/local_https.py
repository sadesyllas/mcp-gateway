#!/usr/bin/env python3
"""Manage MCPGateway's local Colima portal. See docs/local-https.md."""

import argparse
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import socket
import ssl
import stat
import subprocess
import sys
import tempfile

sys.dont_write_bytecode = True
from local_profile import (CLIENT, CONFIG, DEPLOYMENT, HOME, LEGACY, LOCAL, PORTAL, PRIOR_LOCAL,
                           PRIOR_PORTAL, PROXY, ROOT, SECRETS, TLS, WORKLOAD, check_file, check_mount,
                           check_paths, check_profile_roots, controlled_profiles, install, migrate,
                           overlaps, private_directory, require_home, save, unique_object)

HOST = PORTAL + ".mcpgateway.test"
PREVIOUS_NAMES = (PRIOR_PORTAL + ".mcpkoskino.test", "auth.mcpkoskino.test")
CALLBACK = "auth.mcpgateway.test"
NAMES = (HOST, CALLBACK)
OPENSSL = os.environ.get("OPENSSL", "openssl")


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def certificate(folder, name):
    key, cert = folder / (name + ".key"), folder / (name + ".crt")
    dns = HOST if name == "portal" else name
    extensions = ["-addext", "basicConstraints=critical,CA:FALSE"]
    if name == "portal":
        extensions += ["-addext", "subjectAltName=" + ",".join("DNS:" + host for host in NAMES),
                       "-addext", "extendedKeyUsage=serverAuth",
                       "-addext", "keyUsage=critical,digitalSignature,keyEncipherment"]
    run(OPENSSL, "req", "-newkey", "rsa:2048", "-nodes", "-x509", "-sha256", "-days", "30",
        "-subj", "/CN=" + dns, "-keyout", key, "-out", cert, *extensions, stderr=subprocess.PIPE)
    if name != "provider":
        run(OPENSSL, "pkcs12", "-export", "-inkey", key, "-in", cert, "-out", folder / (name + ".pfx"),
            "-passout", "pass:", "-keypbe", "AES-256-CBC", "-certpbe", "AES-256-CBC")
        key.unlink()


def fingerprint(pem):
    return hashlib.sha256(ssl.PEM_cert_to_DER_cert(pem)).hexdigest().upper()


def verified_fingerprint(folder):
    """Match the original trust marker even when removing an expired or previous leaf."""
    cert, marker = folder / "portal.crt", folder / "trusted"
    for path in (cert, marker, folder / "trusted.pending"):
        check_file(path)
    try:
        digest = fingerprint(cert.read_text())
        if marker.exists() and marker.read_text() != digest:
            raise SystemExit("Certificate changed. Preserve the original fingerprint for cleanup.")
        return digest
    except (OSError, ValueError):
        raise SystemExit("Cannot verify the original leaf and trust marker.") from None


def check_certificate(folder):
    # Never rotate the leaf while a trust marker or an old project can refer to it.
    cert = folder / "portal.crt"
    bundle = folder / "portal.pfx"
    check_file(bundle)
    digest = verified_fingerprint(folder)
    try:
        # Inspect only the public leaf from the passwordless Kestrel bundle.
        # Reject ambiguous bundles instead of guessing which leaf is served.
        public = run(OPENSSL, "pkcs12", "-in", bundle, "-passin", "pass:", "-clcerts", "-nokeys",
                     capture_output=True, text=True).stdout
        leaves = re.findall(r"-----BEGIN CERTIFICATE-----.*?-----END CERTIFICATE-----", public, re.DOTALL)
        if len(leaves) != 1 or fingerprint(leaves[0]) != digest:
            raise ValueError()
        result = run(OPENSSL, "x509", "-in", cert, "-noout", "-text", "-checkend", "0", capture_output=True, text=True)
    except (OSError, ValueError, subprocess.CalledProcessError):
        raise SystemExit("Expected portal.pfx and portal.crt with the same TLS leaf. See docs/local-https.md.") from None
    names = {name.strip() for line in result.stdout.splitlines() if "DNS:" in line for name in line.split(",")}
    if names != {"DNS:" + name for name in NAMES} or "CA:FALSE" not in result.stdout:
        raise SystemExit("Expected the two-name non-CA TLS leaf. See the safe upgrade in docs/local-https.md.")


def check_return(config, tls):
    try:
        defaults = json.loads((config / "defaults.json").read_text(), object_pairs_hook=unique_object)
    except (OSError, ValueError):
        raise SystemExit("Cannot read local defaults.json.") from None
    if not isinstance(defaults, dict) or defaults.get("callbackOrigin") != "https://" + CALLBACK:
        raise SystemExit("Set the shared callbackOrigin before startup. See docs/local-https.md.")
    check_certificate(tls)
    # Pin only the local launcher. Independent deployments use the host's
    # configurable origins. Don't accept an old portal beside the new one.
    portals = config / "portals"
    try:
        local = json.loads((portals / (PORTAL + ".json")).read_text(), object_pairs_hook=unique_object)
    except (OSError, ValueError):
        raise SystemExit("Expected the local portal definition. See docs/local-https.md.") from None
    if (not isinstance(local, dict) or "id" in local or "version" in local or local.get("origin") != "https://" + HOST or
            not isinstance(local.get("hosts", []), list) or
            (portals / (PRIOR_PORTAL + ".json")).exists()):
        raise SystemExit("Check the local portal filename and origins. See docs/local-https.md.")
    for path in portals.glob("*.json"):
        try:
            document = json.loads(path.read_text(), object_pairs_hook=unique_object)
            if any(host.lower().rstrip(".") in PREVIOUS_NAMES for host in [*document.get("hosts", []), document["origin"].removeprefix("https://").rstrip("/")]):
                raise SystemExit("Remove obsolete local hosts before startup.")
        except (OSError, ValueError, KeyError, TypeError, AttributeError):
            raise SystemExit("Cannot read local portal definitions.") from None


def create_project(folder):
    with (folder / "project").open("x") as stream:
        stream.write("mcpgateway-local-" + secrets.token_hex(8))


def prepare_credentials(folder):
    # Publish files atomically. The database string can be completed after
    # interruption using the password, but never invent a replacement password.
    private_directory(folder)
    password = folder / "postgres_password"
    database = folder / "oauth_database"
    if database.exists() and not password.is_file():
        raise SystemExit("Restore the matching PostgreSQL password first.")
    with tempfile.TemporaryDirectory(dir=folder) as temp:
        staging = Path(temp)
        if not password.exists():
            (staging / password.name).write_text(secrets.token_hex(32))
            install(staging / password.name, password)
        if not database.exists():
            value = password.read_text().rstrip("\r\n").replace('"', '""')
            (staging / database.name).write_text(
                'Host=postgres;Database=postgres;Username=postgres;Password="' + value + '"')
            install(staging / database.name, database)
        for name in ("oauth_signing", "oauth_encryption"):
            pfx = folder / (name + ".pfx")
            if not pfx.exists():
                certificate(staging, name)
                install(staging / pfx.name, pfx)


def prepare(folder):
    folder.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    if folder.exists():
        return
    with tempfile.TemporaryDirectory(dir=folder.parent) as temp:
        staging = Path(temp)
        for name in ("portal", "provider"):
            certificate(staging, name)
        prepare_credentials(staging)
        (staging / "proxy_secret").write_text(secrets.token_hex(32))
        create_project(staging)
        shutil.copytree(ROOT / "config/examples/local", staging / "config")
        staging.rename(folder)


def deployment_project(*, new=False):
    if not CONFIG.is_dir():
        raise SystemExit("Migrate or prepare the private configuration first.")
    if (DEPLOYMENT / "project").exists():
        project_id(DEPLOYMENT)
        if new:
            raise SystemExit("A private project already exists. Keep its original ID.")
        private_directory(DEPLOYMENT)
        return
    # A configured database mount can live outside the deployment. Never
    # silently assign a new volume to credentials from an existing project.
    if not new and any((folder / name).exists() for folder in {SECRETS, DEPLOYMENT / "secrets"}
                       for name in ("oauth_database", "postgres_password")):
        raise SystemExit("Restore the original project ID. For an intentional fresh trial, see docs/rename.md.")
    private_directory(DEPLOYMENT)
    create_project(DEPLOYMENT)


def project_id(folder):
    check_file(folder / "project")
    if not (folder / "project").exists():
        raise SystemExit("Missing local project ID. Restore the original file.")
    project = (folder / "project").read_text()
    if not re.fullmatch("mcp(?:gateway|koskino)-local-[a-f0-9]{16}", project):
        raise SystemExit("Unrecognized local project.")
    if folder in (DEPLOYMENT, LEGACY):
        peers = controlled_profiles()
    elif folder in (LOCAL, PRIOR_LOCAL):
        peers = {DEPLOYMENT}
    else:
        peers = set()
    for peer in peers:
        marker = peer / "project"
        check_file(marker)
        if marker.is_file() and marker.read_text() == project:
            raise SystemExit("Private and controlled project IDs must differ.")
    return project


def compose(folder, *args, graph=None, **kwargs):
    project = project_id(folder)
    normal = folder == DEPLOYMENT
    override = "compose.deployment.yaml" if normal else "tests/https/controlled.yaml"
    env = dict(os.environ, LOCAL_UID=str(os.getuid()), MCPGATEWAY_LOCAL_DIR=str(folder),
               MCPGATEWAY_CONFIG_DIR=str(graph or (CONFIG if normal else folder / "config")),
               MCPGATEWAY_SECRET_DIR=str(SECRETS if normal else folder),
               MCPGATEWAY_TLS_DIR=str(TLS if normal else folder))
    return run("docker", "--context", "colima", "compose", "-p", project, "-f", "compose.yaml",
               "-f", "compose.https.yaml", "-f", override, *args, env=env, cwd=ROOT, **kwargs)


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
    if folder != DEPLOYMENT:
        prepare(folder)
        check_mount(folder / "config")
        check_return(folder / "config", folder)
    else:
        check_return(CONFIG, TLS)
        deployment_project()
    compose(folder, "up", "-d", "--build", "--wait", "--wait-timeout", "90")
    compose(folder, "exec", "-T", "portal", "dotnet", "MCPGateway.Portal.Host.dll", "--validate")
    forward(folder)


def down(folder):
    if (folder / "project").exists():
        project_id(folder)
        stop_forward(folder)
        compose(folder, "down", "--volumes", "--rmi", "local")


def main():
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["stage", "home", "migrate", "new-project", "prepare", "save-proxy", "save-workload",
                                           "validate", "up", "down", "drain", "cleanup-preview", "cleanup-apply"])
    parser.add_argument("--controlled", action="store_true", help="Maintain the existing synthetic project.")
    parser.add_argument("--source", type=Path, help="Independent graph for controlled validation.")
    parser.add_argument("--expected", help="Graph fingerprint from independent validation.")
    parser.add_argument("--receipt", help="Receipt for the drained database and intended graph.")
    parser.add_argument("--deployment", action="store_true", help="Use the normal image and separately prepared private mounts.")
    args = parser.parse_args()
    maintenance = args.action in ("drain", "cleanup-preview", "cleanup-apply")
    if args.action == "stage" and args.deployment:
        parser.error("Stage creates only an isolated controlled fixture.")
    if args.controlled and (args.deployment or not (maintenance or args.action == "validate")):
        parser.error("Use --controlled only for controlled validation and maintenance.")
    if args.source and not (args.action == "validate" and args.controlled):
        parser.error("Use --source with validate --controlled.")
    if maintenance and not (args.deployment or args.controlled):
        parser.error("Maintenance requires --deployment or --controlled and the existing project.")
    for value, required, name in ((args.expected, args.action.startswith("cleanup-"), "--expected"),
                                  (args.receipt, args.action == "cleanup-apply", "--receipt")):
        if required != (value is not None) or value is not None and not re.fullmatch("[0-9A-F]{64}", value):
            parser.error(f"Check {name} for this action.")
    if args.action == "home":
        require_home()
        print(HOME)
        return
    if args.action == "stage":
        require_home()
        check_profile_roots()
        if os.path.lexists(PRIOR_LOCAL) or os.path.lexists(LOCAL):
            raise SystemExit("Use a fresh MCPGATEWAY_HOME_DIR to stage the controlled profile.")
        prepare(LOCAL)
        check_return(LOCAL / "config", LOCAL)
        return
    controlled = args.controlled or (args.action in ("up", "down") and not args.deployment)
    require_home(private=not controlled and args.action != "migrate")
    check_profile_roots()
    if controlled:
        folder = PRIOR_LOCAL if PRIOR_LOCAL.exists() else LOCAL
        if folder == PRIOR_LOCAL and args.action != "drain":
            raise SystemExit("Migrate the previous controlled profile first. See docs/local-https.md.")
        if not args.controlled:
            return (up if args.action == "up" else down)(folder)
        config, tls = args.source or folder / "config", folder
        if args.source:
            if (not config.is_absolute() or ".." in config.parts or
                    any(overlaps(config, path) for path in (ROOT, folder, DEPLOYMENT, SECRETS, TLS))):
                raise SystemExit("Select a separate absolute graph directory outside the checkout.")
        check_mount(config)
    else:
        check_paths()
        folder, config, tls = DEPLOYMENT, CONFIG, TLS
    if maintenance or args.action == "validate":
        if maintenance or controlled:
            project_id(folder)
        if args.action == "drain":
            stop_forward(folder)
            compose(folder, "stop", "-t", "75", "portal")
            return
        check_return(config, tls)
        if args.action == "validate":
            if not controlled:
                deployment_project()
            print("For each backend use only the return selected by its issuer metadata. See docs/interactive.md.", flush=True)
        compose(folder, "run", "--build", "--no-deps", "--rm", "-T", "portal", "--" + args.action,
                *[value for value in (args.expected, args.receipt) if value], graph=config)
    elif args.action == "migrate":
        if CONFIG != DEPLOYMENT / "config" or SECRETS != DEPLOYMENT / "secrets":
            raise SystemExit("Migrate the whole profile before overriding individual directories.")
        if (LEGACY / "project").exists():
            project_id(LEGACY)
        migrate(LEGACY, DEPLOYMENT)
    elif args.action == "down":
        down(DEPLOYMENT)
    elif args.action == "up":
        up(DEPLOYMENT)
    else:
        deployment_project(new=args.action == "new-project")
        if args.action == "prepare":
            private_directory(CLIENT)
            prepare_credentials(SECRETS)
        elif args.action == "save-proxy":
            save(SECRETS / PROXY)
        elif args.action == "save-workload":
            save(CLIENT / WORKLOAD)


if __name__ == "__main__":
    main()
