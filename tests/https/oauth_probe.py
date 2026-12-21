#!/usr/bin/env python3
"""Shared in-memory public client for supervised read-only portal checks."""

import argparse
import hashlib
import http.client
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import re
import secrets
import ssl
import sys
import time
from urllib.parse import parse_qs, urlencode, urlsplit

sys.dont_write_bytecode = True
from smoke import HOST, ORIGIN, encode
from local_https import CONFIG, TLS, check_paths, check_profile_roots, check_return, require_home

VERSION = "2026-07-28"
RESOURCE = ORIGIN + "/mcp"
PORT = 38081


def require(condition):
    if not condition:
        raise ValueError("Check failed.")


def callback(path, state):
    require(path.startswith("/return?") and "#" not in path)
    values = parse_qs(urlsplit(path).query, strict_parsing=True, keep_blank_values=True, max_num_fields=3)
    require(set(values) == {"code", "iss", "state"} and values["iss"] == [ORIGIN + "/"])
    require(values["state"] == [state] and len(values["code"]) == 1 and values["code"][0])
    return values["code"][0]


def authorize(client, port=PORT, ready=print, timeout=600):
    """Serve one browser start link and collect its corresponding loopback redirect."""
    state = secrets.token_urlsafe(32)
    verifier = secrets.token_urlsafe(32)
    code = None
    started = False

    class Redirect(BaseHTTPRequestHandler):
        timeout = 3

        def log_message(self, *_):
            pass  # The request line may contain the authorization code.

        def do_GET(self):
            nonlocal code, started
            self.close_connection = True
            if self.headers.get_all("Host") != [authority]:
                self.send_error(400)
                return
            if self.path == "/start" and not started:
                started = True
                self.send_response(302)
                self.send_header("Location", ORIGIN + "/authorize?" + urlencode(parameters))
            elif started and self.path.startswith("/return?"):
                try:
                    code = callback(self.path, state)
                except ValueError:
                    self.send_error(400)
                    return
                self.send_response(200)
            else:
                self.send_error(404)
                return
            self.send_header("Cache-Control", "no-store")
            self.send_header("Referrer-Policy", "no-referrer")
            self.send_header("Content-Type", "text/plain")
            self.end_headers()
            if code:
                self.wfile.write(b"Return to the verification terminal.")

    with HTTPServer(("127.0.0.1", port), Redirect) as server:
        server.handle_error = lambda *_: None  # Do not log exceptions or request data.
        authority = "127.0.0.1:" + str(server.server_port)
        redirect = "http://" + authority + "/return"
        shared = dict(client_id=client, redirect_uri=redirect, resource=RESOURCE)
        parameters = dict(shared, state=state, response_type="code", scope="mcp.access",
                          code_challenge_method="S256", code_challenge=encode(hashlib.sha256(verifier.encode()).digest()))
        deadline = time.monotonic() + timeout
        ready("Open http://" + authority + "/start in the trusted local browser.")
        while code is None and time.monotonic() < deadline:
            server.timeout = 1
            server.handle_request()
        require(code)
        return dict(shared, code=code, code_verifier=verifier, grant_type="authorization_code")


def post(path, body, headers):
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    tls.load_verify_locations(cafile=str(TLS / "portal.crt"))
    connection = http.client.HTTPSConnection(HOST, context=tls, timeout=35)
    try:
        connection.request("POST", path, body=body, headers=headers)
        response = connection.getresponse()
        require(response.status == 200)
        data = response.read(4_194_305)
        require(len(data) <= 4_194_304)
        if response.headers.get_content_type() == "text/event-stream":
            data, = [line[5:] for line in data.splitlines() if line.startswith(b"data:")]
        return json.loads(data)
    finally:
        connection.close()


def check(redemption, tools, call, send, *, before_empty_relist=None):
    """Verify one authorized catalog and optionally its removal using the same portal session."""
    reply = send("/token", urlencode(redemption), {"Content-Type": "application/x-www-form-urlencoded"})
    token = reply["access_token"]
    require(reply["token_type"] == "Bearer" and re.fullmatch(r"[a-zA-Z0-9_-]{43}", token))

    def rpc(method, number, **params):
        headers = {"Authorization": "Bearer " + token, "Content-Type": "application/json",
                   "Accept": "application/json, text/event-stream", "MCP-Protocol-Version": VERSION, "MCP-Method": method}
        if "name" in params:
            headers["MCP-Name"] = params["name"]
        params["_meta"] = {"io.modelcontextprotocol/protocolVersion": VERSION,
                           "io.modelcontextprotocol/clientCapabilities": {}}
        body = json.dumps(dict(jsonrpc="2.0", id=number, method=method, params=params))
        message = send("/mcp", body, headers)
        require(message["jsonrpc"] == "2.0" and message["id"] == number and "error" not in message)
        return message["result"]

    def catalog(number, expected):
        listing = rpc("tools/list", number)
        require(isinstance(listing["tools"], list) and not listing.get("nextCursor"))
        require(sorted(tool["name"] for tool in listing["tools"]) == sorted(expected))
        print("Verified the exact read-only portal list." if expected else "Verified an empty portal list.", flush=True)

    catalog(1, tools)
    if call is not None:
        require(call in tools)
        result = rpc("tools/call", 2, name=call, arguments={})
        require(not result.get("isError") and result.get("resultType") != "input_required" and result["content"])
        print("Read-only call succeeded. Confirm the selected account privately.", flush=True)
    if before_empty_relist:
        before_empty_relist()
        catalog(3, ())


def run(verify, description, *, checks=None):
    parser = argparse.ArgumentParser(description=description)
    parser.add_argument("--client-id", choices=("cli", "python"), default="cli")
    if checks:
        parser.add_argument("--check", choices=checks, default="call")
    args = parser.parse_args()
    # Fail before prompting for login if the selected trial is stale or ambiguous.
    require_home(private=True)
    check_profile_roots()
    check_paths()
    check_return(CONFIG, TLS)
    try:
        redemption = authorize(args.client_id, ready=lambda message: print(message, flush=True))
        verify(redemption, **({"mode": args.check} if checks else {}))
    except (Exception, KeyboardInterrupt):
        sys.exit("Verification incomplete. Check the approved redirects, login, consent and portal health.")
