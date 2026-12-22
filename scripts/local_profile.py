"""Private deployment paths, one-time upgrade and terminal-only secret entry."""

import getpass
from itertools import combinations
import json
import os
from pathlib import Path
import shutil
import tempfile
import unicodedata
import warnings

ROOT = Path(__file__).resolve().parents[1]
PROXY = "entra_proxy_secret"
WORKLOAD = "entra_test_workload_secret"


def setting(name, default=None):
    keys = [prefix + name + "_DIR" for prefix in ("MCPGATEWAY_", "MCPKOSKINO_")]
    values = {os.environ[key] for key in keys if key in os.environ}
    if not values:
        return default
    if len(values) != 1 or not next(iter(values)).strip():
        raise SystemExit("Set one nonempty path for " + keys[0] + ".")
    return Path(values.pop())


# Select the installation as a unit. Falling back per file would mix private
# credentials, TLS/trust markers and project IDs from different installations.
CURRENT = Path.home() / ".mcpgateway"
PREVIOUS = Path.home() / ".mcpkoskino"
HOME = setting("HOME")
AMBIGUOUS = HOME is None and os.path.lexists(PREVIOUS) and os.path.lexists(CURRENT)
if HOME is None:
    HOME = PREVIOUS if os.path.lexists(PREVIOUS) else CURRENT
if not HOME.is_absolute() or ".." in HOME.parts or HOME.is_symlink():
    raise SystemExit("Use an absolute installation directory without symlinks.")
PORTAL = "cloudflare-mcp"
PRIOR_PORTAL = "atlassian-mcp"
LOCAL = HOME / PORTAL
PRIOR_LOCAL = HOME / PRIOR_PORTAL
LEGACY = HOME / "atlassian-mcp-live"
DEPLOYMENT = setting("LOCAL", HOME / "environments/local")
CONFIG = setting("CONFIG", DEPLOYMENT / "config")
SECRETS = setting("SECRET", DEPLOYMENT / "secrets")
CLIENT = DEPLOYMENT / "client-secrets"
TLS = setting("TLS", PRIOR_LOCAL if os.path.lexists(PRIOR_LOCAL) else LOCAL)


def require_home(private=False):
    if AMBIGUOUS and not (private and setting("LOCAL") and setting("TLS")):
        raise SystemExit("Multiple installations. Select one with MCPGATEWAY_HOME_DIR.")


def ancestry(path):
    """Compare filesystem objects even when a Mac path has a different spelling."""
    identities = []
    resolved = path.resolve()
    for part in (*reversed(resolved.parents), resolved):
        try:
            info = part.stat()
            identities.append((info.st_dev, info.st_ino))
        except FileNotFoundError:
            # Treat uncreated components as potential case/Unicode aliases
            # below their nearest existing ancestor, including on first setup.
            identities.append((identities[-1], unicodedata.normalize("NFD", part.name.casefold())))
    return identities


def overlaps(a, b):
    left, right = ancestry(a), ancestry(b)
    return left[-1] in right or right[-1] in left


def controlled_profiles():
    # Explicit private paths can select the new installation even when the
    # fallback HOME points at the old one. Include both candidates in that case.
    profiles = {LOCAL, PRIOR_LOCAL, TLS}
    for root in (CURRENT, PREVIOUS):
        if AMBIGUOUS or any(overlaps(root, path) for path in (DEPLOYMENT, CONFIG, SECRETS)):
            profiles.update((root / PORTAL, root / PRIOR_PORTAL))
    return profiles


def check_profile_roots():
    # Private paths may select a single installation without a HOME override.
    # In that case HOME is only a placeholder for defaults that are not in use.
    sources = (DEPLOYMENT, CONFIG, SECRETS, TLS)
    selected = {root for root in (CURRENT, PREVIOUS) if any(overlaps(root, path) for path in sources)}
    if len(selected) > 1:
        raise SystemExit("Do not mix directories from both installations.")
    if not AMBIGUOUS:
        selected.add(HOME)
    for root in selected:
        folders = (root / PORTAL, root / PRIOR_PORTAL)
        if all(os.path.lexists(path) for path in folders):
            raise SystemExit("Both controlled profiles exist. Resolve the conflict before continuing.")
        if any(path.is_symlink() or overlaps(path, ROOT) for path in folders):
            raise SystemExit("Local files must be outside the checkout.")
    for home in {HOME, CURRENT, PREVIOUS}:
        if any(overlaps(home / name, path) for name in (PORTAL, PRIOR_PORTAL)
               for path in (DEPLOYMENT, CONFIG, SECRETS)):
            raise SystemExit("Controlled and private profiles must be separate.")


def check_paths():
    # A config bind exposes the whole directory. It must never include secrets
    # or the synthetic fixture, even through an overridden ancestor directory.
    for path in (DEPLOYMENT, CONFIG, SECRETS, CLIENT, TLS):
        if not path.is_absolute() or ".." in path.parts or path.is_symlink() or overlaps(path, ROOT):
            raise SystemExit("Use absolute local paths outside the checkout without symlinks.")
    if any(overlaps(path, home / "atlassian-mcp-live") for home in {HOME, CURRENT, PREVIOUS}
           for path in (DEPLOYMENT, CONFIG, SECRETS)):
        raise SystemExit("Keep private paths separate from the legacy profile.")
    if any(overlaps(a, b) for a, b in combinations((CONFIG, SECRETS, CLIENT, TLS), 2)):
        raise SystemExit("Use separate directories for configuration, secrets, client files and TLS.")
    for path in (DEPLOYMENT / "project", DEPLOYMENT / "ssh.config", TLS / "portal.pfx"):
        check_file(path)
    check_mount(CONFIG)
    check_mount(SECRETS)


def check_file(path):
    # A hard link can expose a client credential through a different directory.
    if path.is_symlink() or (path.exists() and not (path.is_file() and path.stat().st_nlink == 1)):
        raise SystemExit("Use separate regular files for local Compose inputs.")


def check_mount(folder):
    """Reject client assets from any profile before handing paths to Compose."""
    reserved = {CLIENT.name, WORKLOAD}
    if folder.is_symlink() or any(name.casefold() in reserved for name in folder.resolve().parts):
        raise SystemExit("Keep client-only files outside Compose mounts.")
    if not folder.exists():
        return

    # iterdir propagates scan failures. A partial traversal cannot prove that
    # a directory bind excludes every nested environment's private files.
    pending = [folder]
    while pending:
        for path in pending.pop().iterdir():
            if path.name.casefold() in reserved:
                raise SystemExit("Keep client-only files outside Compose mounts.")
            if not path.is_symlink() and path.is_dir():
                pending.append(path)
            else:
                check_file(path)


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
    if path.suffix == ".json" and path.parent.name in ("entra", "auth", "backends"):
        document = json.loads(data, object_pairs_hook=unique_object)
        if path.parent.name == "entra":
            auth = document.get("proxy", {})
        elif path.parent.name == "backends":
            auth = document.get("auth", {})
        else:
            auth = document
        if not isinstance(auth, dict):
            return data
        changed = False
        references = [(auth, "clientSecretFile")]
        references.extend((header, "secretFile") for header in auth.get("headers", []))
        for item, key in references:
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
    for directory in (source / "secrets", source / "client-secrets"):
        if directory.exists() and not directory.is_dir():
            raise SystemExit("Expected credential directories. Resolve the conflict before retrying.")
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
