#!/usr/bin/env python3
"""Exercise the synthetic portal by its canonical URL without changing Mac trust or DNS."""

import base64
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import socket
import ssl
import subprocess
import sys
import tempfile
import time
from urllib.parse import parse_qs, urlencode, urlsplit

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
from local_https import (CALLBACK, HOST, LOCAL, OPENSSL, PORTAL, PREVIOUS_NAMES, PRIOR_PORTAL, ROOT,
                         check_mount, check_profile_roots, check_return, compose, down, prepare,
                         require_home, run, up)

ORIGIN = "https://" + HOST
SHARED = "https://" + CALLBACK
TENANT = "11111111-1111-4111-8111-111111111111"
AUTHORITY = "https://login.microsoftonline.com/" + TENANT
API = "55555555-5555-4555-8555-555555555555"
CLIENT = "44444444-4444-4444-8444-444444444444"


def encode(value):
    return base64.urlsafe_b64encode(value).rstrip(b"=")


def access_token(folder):
    header = {"alg": "RS256", "typ": "JWT", "kid": "fixture"}
    claims = {"iss": AUTHORITY + "/v2.0", "tid": TENANT, "ver": "2.0", "aud": API, "azp": CLIENT,
              "oid": "99999999-9999-4999-8999-999999999999", "scp": "mcp.access", "exp": int(time.time()) + 60}
    message = b".".join(encode(json.dumps(part).encode()) for part in [header, claims])
    signature = run(OPENSSL, "dgst", "-sha256", "-sign", folder / "provider.key",
                    input=message, stdout=subprocess.PIPE).stdout
    return (message + b"." + encode(signature)).decode()


def check(folder):
    # A custom socket changes the physical destination only. The HTTPS client still
    # sends the canonical Host, verifies SNI/hostname and trusts only this TLS leaf.
    tls = ssl.create_default_context(cafile=str(folder / "portal.crt"))

    def request(path, status=200, headers=None, body=None, host=HOST):
        client = http.client.HTTPSConnection(host, context=tls, timeout=10)
        with socket.create_connection(("127.0.0.1", 18443), timeout=10) as raw:
            with tls.wrap_socket(raw, server_hostname=host) as client.sock:
                client.request("GET" if body is None else "POST", path, body=body, headers=headers or {})
                response = client.getresponse()
                data = response.read()
                assert response.status == status, (path.split("?")[0], response.status)
                return response.headers, data

    bindings = run("lsof", "-nP", "-iTCP:18443", "-sTCP:LISTEN", "-Fn", stdout=subprocess.PIPE).stdout
    assert [line for line in bindings.splitlines() if line.startswith(b"n")] == [b"n127.0.0.1:18443"]
    containers = compose(folder, "ps", "-q", stdout=subprocess.PIPE, text=True).stdout.split()
    assert len(containers) == 2
    for container in containers:
        published = run("docker", "--context", "colima", "port", container, stdout=subprocess.PIPE)
        assert not published.stdout
    assert request("/health/ready")[1] == b"MCPGateway ready"
    resource = ORIGIN + "/mcp"
    metadata = "/.well-known/oauth-protected-resource"
    challenge = request("/mcp", 401, {"Origin": ORIGIN}, b"")[0]["WWW-Authenticate"]
    assert challenge == f'Bearer resource_metadata="{ORIGIN}{metadata}/mcp", scope="mcp.access"'
    forged = {"X-Forwarded-Host": HOST, "X-Forwarded-Proto": "https"}
    request(metadata, 404, {"Host": "invalid.example.org", **forged})
    request(metadata, 403, {"Origin": "https://invalid.example.org", **forged})
    for previous in PREVIOUS_NAMES:
        request(metadata, 404, {"Host": previous})
        request(metadata, 403, {"Origin": "https://" + previous})
    for path in (metadata, metadata + "/mcp"):
        data = json.loads(request(path, headers={"X-Forwarded-Host": "invalid.example.org",
                                                 "X-Forwarded-Proto": "http"})[1])
        assert data["resource"] == resource and data["authorization_servers"] == [ORIGIN + "/"]
        assert data["scopes_supported"] == ["mcp.access"]
    for path in ("/signin-backend?state=bad", "/backend/setup?handoff=bad", "/backend/challenge?handoff=bad"):
        request(path, 404)
        headers, _ = request(path, 400, host=CALLBACK)
        assert headers["Cache-Control"] == "no-store" and headers["Referrer-Policy"] == "no-referrer"
    issuer = json.loads(request("/.well-known/oauth-authorization-server")[1])
    assert issuer["issuer"] == ORIGIN + "/"
    assert issuer["authorization_endpoint"] == ORIGIN + "/authorize"
    assert issuer["token_endpoint"] == ORIGIN + "/token"
    for path in ("/mcp", "/authorize", "/connections", metadata):
        request(path, 404, forged, host=CALLBACK)
    request("/signin-entra", 404, {"X-Forwarded-Host": CALLBACK})
    request("/signin-entra", 403, {"Origin": ORIGIN}, host=CALLBACK)
    request("/signin-entra", 400, host=CALLBACK)
    state = secrets.token_urlsafe(32)
    challenge = encode(hashlib.sha256(secrets.token_bytes(32)).digest()).decode()
    params = {"client_id": "cli", "response_type": "code", "redirect_uri": "http://127.0.0.1:38081/return",
              "resource": resource, "scope": "mcp.access", "state": state,
              "code_challenge": challenge, "code_challenge_method": "S256"}
    markers = [state, challenge]
    for path in ("/authorize?" + urlencode(params), "/connections"):
        headers, _ = request(path, 302)
        portal_cookie = headers["Set-Cookie"].split(";")[0]
        auth_cookie = None
        for host, stage in [(CALLBACK, "setup"), (HOST, "confirm"), (CALLBACK, "challenge")]:
            endpoint = urlsplit(headers["Location"])
            assert endpoint._replace(query="").geturl() == f"https://{host}/entra/{stage}"
            assert headers["Cache-Control"] == "no-store" and headers["Referrer-Policy"] == "no-referrer"
            assert set(parse_qs(endpoint.query)) == {"handoff"}
            markers.append(parse_qs(endpoint.query)["handoff"][0])
            route = endpoint.path + "?" + endpoint.query
            cookie = portal_cookie if host == HOST else auth_cookie
            headers, _ = request(route, 302, {"Cookie": cookie} if cookie else {}, host=host)
            if stage == "setup":
                auth_cookie = headers["Set-Cookie"].split(";")[0]
            request(route, 400, {"Cookie": cookie} if cookie else {}, host=host)
        endpoint = urlsplit(headers["Location"])
        assert endpoint._replace(query="").geturl() == AUTHORITY + "/oauth2/v2.0/authorize"
        query = parse_qs(endpoint.query)
        assert query["client_id"] == [CLIENT]
        assert query["redirect_uri"] == [SHARED + "/signin-entra"]
        assert query["scope"] == ["openid profile api://" + API + "/mcp.access"]
        markers.extend([query["state"][0], query["nonce"][0], query["code_challenge"][0]])
    token = access_token(folder)
    body = {"jsonrpc": "2.0", "id": 13, "method": "tools/list", "params": {}}
    _, data = request("/mcp", headers={"Authorization": "Bearer " + token, "Content-Type": "application/json",
                                      "Accept": "application/json, text/event-stream", "MCP-Protocol-Version": "2025-11-25"},
                      body=json.dumps(body))
    assert b'"tools":[]' in data
    markers.extend([token, (folder / "proxy_secret").read_text(), (folder / "postgres_password").read_text(),
                    (folder / "provider.key").read_text().splitlines()[1]])
    logs = compose(folder, "logs", "--no-color", stdout=subprocess.PIPE).stdout
    assert all(value.encode() not in logs for value in markers)
    scan = subprocess.run(["git", "grep", "-F", "-l", "-f", "-", "--"], cwd=ROOT,
                          input="\n".join(markers).encode(), stdout=subprocess.PIPE)
    assert scan.returncode == 1
    print("Validated loopback HTTPS, routing, discovery, sign-in redirects, empty catalog and credential isolation.")


def leave_stale_socket(folder):
    with socket.socket(socket.AF_UNIX) as control:
        control.bind(str(folder / "tunnel.sock"))


def retained(folder):
    """Exercise a controlled cutover using the existing volume, project and keys."""
    root = folder.parent
    env = dict(os.environ, MCPGATEWAY_HOME_DIR=str(root))

    def local(action, *args):
        return run(ROOT / "scripts/local_https.py", action, "--controlled", *args,
                   env=env, capture_output=True, text=True).stdout

    def field(output, name):
        return re.search(r"^" + name + " ([A-F0-9]{64})$", output, re.M)[1]

    def database():
        result = compose(folder, "exec", "-T", "postgres", "psql", "-XAt", "-U", "postgres",
                         "-c", 'SELECT "Id" FROM "DataProtectionKeys" ORDER BY 1', capture_output=True)
        assert result.stdout.strip()
        return result.stdout

    local("drain")
    keys = database()
    graph = folder / "config"
    source = root / "intended"
    shutil.copytree(graph, source)
    current = graph / "portals" / (PORTAL + ".json")
    old = current.with_name(PRIOR_PORTAL + ".json")
    current.rename(old)
    old.write_text(old.read_text().replace(HOST, PREVIOUS_NAMES[0]).replace(PORTAL, PRIOR_PORTAL))
    defaults = graph / "defaults.json"
    defaults.write_text(defaults.read_text().replace(CALLBACK, PREVIOUS_NAMES[1]))

    # Simulate the prior graph on this primary with the standalone host.
    def host(*args):
        return compose(folder, "run", "--no-deps", "--rm", "-T", "portal", *args,
                       capture_output=True, text=True).stdout

    previous = field(host("--validate"), "Graph")
    plan = host("--cleanup-preview", previous)
    host("--cleanup-apply", previous, field(plan, "Receipt"))
    expected = field(local("validate", "--source", source), "Graph")
    assert previous != expected
    try:
        local("cleanup-preview", "--expected", expected)
    except subprocess.CalledProcessError:
        pass
    else:
        raise AssertionError("Previous deployment must fail local validation.")
    graph.rename(root / "previous")
    shutil.copytree(source, graph)
    preview = local("cleanup-preview", "--expected", expected)
    receipt = field(preview, "Receipt")
    local("cleanup-apply", "--expected", expected, "--receipt", receipt)
    after = local("cleanup-preview", "--expected", expected)
    assert field(after, "Receipt") != receipt
    assert keys == database()


def smoke():
    hosts = Path("/etc/hosts").read_bytes()
    with tempfile.TemporaryDirectory(dir=Path.home()) as private:
        folder = Path(private) / PORTAL
        prepare(folder)
        # Exercise the stored ID format and marker retained on a renamed installation.
        project = folder / "project"
        project.write_text(project.read_text().replace("mcpgateway-", "mcpkoskino-"))
        original = project.read_bytes()
        marker = hashlib.sha256(ssl.PEM_cert_to_DER_cert((folder / "portal.crt").read_text())).hexdigest().upper()
        (folder / "trusted").write_text(marker)
        for cycle in range(2):
            if cycle:
                leave_stale_socket(folder)
            try:
                up(folder)
                check(folder)
                if cycle == 0:
                    def volume():
                        database = compose(folder, "ps", "-q", "postgres", stdout=subprocess.PIPE,
                                           text=True).stdout.strip()
                        return run("docker", "--context", "colima", "inspect", "-f",
                                   '{{range .Mounts}}{{if eq .Type "volume"}}{{.Name}}{{end}}{{end}}',
                                   database, stdout=subprocess.PIPE).stdout.strip()
                    before = volume()
                    retained(folder)
                    up(folder)
                    assert before and before == volume()
                    assert project.read_bytes() == original
                    assert (folder / "trusted").read_text() == marker
                    check(folder)
            finally:
                down(folder)
            assert not (folder / "tunnel.sock").exists()
            assert not compose(folder, "ps", "-aq", stdout=subprocess.PIPE).stdout
            assert Path("/etc/hosts").read_bytes() == hosts
        leave_stale_socket(folder)
        down(folder)
        assert not (folder / "tunnel.sock").exists()


if __name__ == "__main__":
    if not __debug__:
        raise SystemExit("Assertions must be enabled.")
    os.umask(0o077)
    if sys.argv[1:] == ["--running"]:
        require_home()
        check_profile_roots()
        check_mount(LOCAL / "config")
        check_return(LOCAL / "config", LOCAL)
        check(LOCAL)
    elif not sys.argv[1:]:
        smoke()
    else:
        raise SystemExit("Usage: tests/https/smoke.py [--running]")
