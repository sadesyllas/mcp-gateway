"""Disposable Docker volumes and in-network HTTPS check. Never mount private files here."""

import http.client
import json
import os
from pathlib import Path
import secrets
import shutil
import socket
import ssl
import subprocess
import sys
import tempfile
from urllib.parse import urlencode, urlsplit

PORTAL = "cloudflare-mcp.mcpgateway.test"
CALLBACK = "auth.mcpgateway.test"
FILES = Path("/files")


def write(path, value):
    path.write_text(value)
    path.chmod(0o440)


def certificate(name, days):
    with tempfile.TemporaryDirectory() as work:
        options = ["openssl", "req", "-newkey", "rsa:2048", "-nodes", "-x509", "-days", str(days),
                   "-keyout", "private", "-out", "cert", "-subj", "/CN=" + name]
        if name == "portal":
            options.extend(["-addext", f"subjectAltName=DNS:{PORTAL},DNS:{CALLBACK}",
                            "-addext", "basicConstraints=critical,CA:FALSE"])
        subprocess.run(options, cwd=work, stderr=subprocess.DEVNULL, check=True)
        if name == "portal":
            shutil.copyfile(Path(work, "cert"), "/certificate/portal.crt")
        destination = FILES / (name + ".pfx")
        subprocess.run(["openssl", "pkcs12", "-export", "-out", destination, "-inkey", "private",
                        "-in", "cert", "-passout", "pass:"], cwd=work, check=True)
        destination.chmod(0o440)


def credentials(rotate=False):
    for name in ("oauth_signing", "oauth_encryption"):
        if rotate:
            (FILES / (name + ".pfx")).rename(FILES / (name + "_previous.pfx"))
        certificate(name, 60 if rotate else 30)
    write(FILES / "entra_proxy_secret", secrets.token_hex(32))


def prepare():
    password = Path("/database/password")
    if password.exists():
        if not (FILES / ".complete").exists():
            sys.exit("Incomplete disposable fixture. Recreate this project with fresh volumes.")
        return
    write(password, secrets.token_hex(32))
    writer = Path("/database/writer")
    write(writer, secrets.token_hex(32))
    # PostgreSQL runs as the image's postgres user during initialization.
    os.chown(writer, 70, 0)  # postgres:18-alpine
    write(FILES / "oauth_database",
          "Host=postgres;Database=gateway;Username=gateway_a;Password=" + writer.read_text())
    certificate("portal", 30)
    credentials()
    shutil.copytree("/source", "/graph", dirs_exist_ok=True)
    for folder, source in [("policies", "local/policies/local.json"), ("backends", "cloudflare/cloudflare.json")]:
        directory = Path("/graph", folder)
        directory.mkdir()
        shutil.copyfile(Path("/examples", source), directory / Path(source).name)
    for entry in Path("/graph").rglob("*"):
        entry.chmod(0o750 if entry.is_dir() else 0o440)
    for directory in (Path("/graph"), FILES):
        directory.chmod(0o750)
    (FILES / ".complete").touch()


def probe():
    tls = ssl.create_default_context(cafile="/certificate/portal.crt")

    def get(host, path, status):
        connection = http.client.HTTPSConnection(host, context=tls, timeout=10)
        with socket.create_connection(("portal", 8443), timeout=10) as raw:
            with tls.wrap_socket(raw, server_hostname=host) as connection.sock:
                connection.request("GET", path)
                result = connection.getresponse()
                data = result.read()
                assert result.status == status, (host, path.split("?")[0], result.status)
                return result.headers, data

    origin = "https://" + PORTAL
    resource = origin + "/mcp"
    assert get(PORTAL, "/health/ready", 200)[1] == b"MCPGateway ready"
    assert json.loads(get(PORTAL, "/.well-known/oauth-protected-resource/mcp", 200)[1])["resource"] == resource
    assert json.loads(get(PORTAL, "/.well-known/oauth-authorization-server", 200)[1])["issuer"] == origin + "/"
    get(CALLBACK, "/mcp", 404)
    get(PORTAL, "/signin-entra", 404)
    for path in ("/signin-entra", "/signin-backend"):
        get(CALLBACK, path, 400)
    query = urlencode(dict(client_id="cli", response_type="code", redirect_uri="http://127.0.0.1:38081/return",
                           resource=resource, scope="mcp.access", state=secrets.token_urlsafe(),
                           code_challenge=secrets.token_urlsafe(32), code_challenge_method="S256"))
    setup = urlsplit(get(PORTAL, "/authorize?" + query, 302)[0]["Location"])
    assert setup._replace(query="").geturl() == "https://" + CALLBACK + "/entra/setup"
    confirm = urlsplit(get(CALLBACK, setup.path + "?" + setup.query, 302)[0]["Location"])
    assert confirm._replace(query="").geturl() == origin + "/entra/confirm"
    print("Both TLS names, discovery, client redirect acceptance and pre-provider handoff passed.")


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Enable assertions for this fixture.")
    os.umask(0o027)
    {"prepare": prepare, "probe": probe, "rotate": lambda: credentials(True)}[sys.argv[1]]()
