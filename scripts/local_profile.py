"""Private deployment paths, one-time upgrade and terminal-only secret entry."""

import getpass
import json
import os
from pathlib import Path
import shutil
import tempfile
import warnings

ROOT = Path(__file__).resolve().parents[1]
HOME = Path.home() / ".mcpkoskino"
LOCAL = HOME / "atlassian-mcp"  # Existing synthetic fixture and Mac trust owner.
LEGACY = HOME / "atlassian-mcp-live"
PROXY = "entra_proxy_secret"
WORKLOAD = "entra_test_workload_secret"


def setting(name, default):
    return Path(os.environ.get("MCPKOSKINO_" + name + "_DIR", str(default)))


DEPLOYMENT = setting("LOCAL", HOME / "environments/local")
CONFIG = setting("CONFIG", DEPLOYMENT / "config")
SECRETS = setting("SECRET", DEPLOYMENT / "secrets")
CLIENT = DEPLOYMENT / "client-secrets"
TLS = setting("TLS", LOCAL)


def overlaps(a, b):
    a, b = a.resolve(), b.resolve()
    return a.is_relative_to(b) or b.is_relative_to(a)


def check_paths():
    # A config bind exposes the whole directory. It must never include secrets
    # or the synthetic fixture, even through an overridden ancestor directory.
    for path in (DEPLOYMENT, CONFIG, SECRETS, CLIENT, TLS):
        if not path.is_absolute() or path.is_symlink() or overlaps(path, ROOT):
            raise SystemExit("Use absolute local paths outside the checkout without symlinks.")
    if any(overlaps(path, LOCAL) or overlaps(path, LEGACY) for path in (DEPLOYMENT, CONFIG, SECRETS)):
        raise SystemExit("Keep private paths separate from controlled and legacy profiles.")
    if any(overlaps(path, other) for path in (CONFIG, SECRETS, CLIENT)
           for other in (CONFIG, SECRETS, CLIENT, TLS) if path is not other):
        raise SystemExit("Use separate directories for configuration, secrets, client files and TLS.")
    if DEPLOYMENT.resolve() in (CONFIG.resolve(), SECRETS.resolve()):
        raise SystemExit("Do not mount the entire deployment.")
    for path in (DEPLOYMENT / "project", DEPLOYMENT / "ssh.config", TLS / "portal.pfx"):
        if path.is_symlink():
            raise SystemExit("Unexpected symlink in local profile.")
    if SECRETS.is_dir() and any(p.is_symlink() for p in SECRETS.iterdir()):
        raise SystemExit("Use regular files for local Compose secrets.")


def private_directory(path):
    path.mkdir(mode=0o700, parents=True, exist_ok=True)
    path.chmod(0o700)


def install(source, target):
    """Publish a complete file exclusively, including on concurrent retries."""
    try:
        os.link(source, target)
    except FileExistsError:
        raise SystemExit("Destination already exists. Preserve it before retrying.")


def save(target):
    if target.exists() or target.is_symlink():
        raise SystemExit("Secret already exists. Move it aside privately before rotating.")
    with warnings.catch_warnings():
        # getpass normally falls back to echoing input when it cannot disable echo.
        warnings.simplefilter("error", getpass.GetPassWarning)
        try:
            value = getpass.getpass("Enter " + target.name + " (hidden): ")
        except (getpass.GetPassWarning, EOFError):
            raise SystemExit("Use an interactive terminal with echo control.")
    if not value.strip() or len(value) > 8192 or not (value.isascii() and value.isprintable()):
        raise SystemExit("Expected a nonempty printable ASCII secret.")
    private_directory(target.parent)
    with tempfile.NamedTemporaryFile(dir=target.parent) as temp:
        temp.write(value.encode())
        temp.flush()
        install(temp.name, target)


def unique_object(items):
    result = dict(items)
    if len(result) != len(items):
        raise SystemExit("Resolve duplicate JSON keys before migration.")
    return result


def upgraded(path):
    """Only update fields that name the renamed credential."""
    data = path.read_bytes()
    if path.suffix == ".json" and path.parent.name in ("portals", "backends"):
        document = json.loads(data, object_pairs_hook=unique_object)
        auth = document.get("oauth" if path.parent.name == "portals" else "auth", {})
        changed = False
        for item, key in [(auth, "clientSecret"), *((h, "secret") for h in auth.get("headers", []))]:
            if item.get(key) == "proxy_secret":
                item[key] = PROXY
                changed = True
        if changed:
            return (json.dumps(document, indent=2) + "\n").encode()
    return data


def migrate(source, target):
    """Move a stopped profile on one filesystem. Preserve a graph-only rollback copy."""
    backup = target.with_name(target.name + ".config-before-migration")
    if not source.exists() and not source.is_symlink() and (target / "config").is_dir():
        print("Already using the environment directory.")
        return
    if (source.is_symlink() or not (source / "config").is_dir() or target.exists() or
            target.is_symlink() or backup.exists() or backup.is_symlink()):
        raise SystemExit("Missing legacy profile or conflicting environment or backup. See recovery instructions.")
    old = Path("secrets/proxy_secret")
    new = Path("secrets") / PROXY
    if (source / old).exists() and (source / new).exists():
        raise SystemExit("Both proxy filenames exist. Resolve the conflict privately.")
    inventory = {}
    for path in source.rglob("*"):
        if path.is_symlink() or not (path.is_dir() or (path.is_file() and path.stat().st_nlink == 1)):
            raise SystemExit("Stop the project and resolve links or special files before migrating.")
        relative = path.relative_to(source)
        inventory[new if relative == old else relative] = path.is_dir()
    target.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    graph = source / "config"
    with tempfile.TemporaryDirectory(dir=target.parent) as temp:
        staged = Path(temp) / "config"
        shutil.copytree(graph, staged)
        for path in staged.rglob("*"):
            path.chmod(0o700 if path.is_dir() else 0o600)
            if path.is_file():
                updated = upgraded(path)
                if updated != path.read_bytes():
                    path.write_bytes(updated)
        # Until the final move the original graph is either in place or in
        # backup. Never copy credentials or merge into an existing deployment.
        graph.chmod(0o700)
        graph.rename(backup)
        staged.rename(graph)
        if (source / old).exists():
            (source / old).rename(source / new)
        for directory in (source, graph, source / "secrets", source / "client-secrets"):
            private_directory(directory)
        for directory in (source / "secrets", source / "client-secrets"):
            for path in directory.rglob("*"):
                path.chmod(0o700 if path.is_dir() else 0o600)
        source.rename(target)
    if any(not ((target / name).is_dir() if directory else (target / name).is_file())
           for name, directory in inventory.items()) or any(
            upgraded(path) != (target / "config" / path.relative_to(backup)).read_bytes()
            for path in backup.rglob("*") if path.is_file()):
        raise SystemExit("Migration verification failed. Preserve the environment and backup for recovery.")
    print("Verified migrated configuration and file presence.")
