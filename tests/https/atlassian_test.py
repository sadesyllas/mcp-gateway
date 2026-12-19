"""Loopback browser handoff and a controlled MCP peer. No real identities or browser required."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import redirect_stdout
from io import StringIO
import http.client
import json
import queue
import sys
import unittest
from urllib.parse import parse_qs, urlencode, urlsplit

sys.dont_write_bytecode = True
import atlassian as probe
import oauth_probe


class AtlassianTest(unittest.TestCase):
    def test_loopback_and_single_read_only_call(self):
        started = queue.Queue()
        with ThreadPoolExecutor() as pool:
            handoff = pool.submit(oauth_probe.authorize, "cli", 0, started.put, 5)
            url = urlsplit(started.get(timeout=5).split()[1])

            def get(path):
                connection = http.client.HTTPConnection(url.netloc, timeout=3)
                try:
                    connection.request("GET", path)
                    response = connection.getresponse()
                    response.read()
                    return response.status, response.headers.get("Location")
                finally:
                    connection.close()

            status, target = get("/start")
            self.assertEqual(status, 302)
            params = parse_qs(urlsplit(target).query)
            self.assertEqual(params["redirect_uri"], ["http://" + url.netloc + "/return"])
            correct = dict(code="controlled-code", state=params["state"][0], iss=oauth_probe.ORIGIN + "/")
            for key in ("state", "iss"):
                wrong = {**correct, key: "foreign"}
                self.assertEqual(400, get("/return?" + urlencode(wrong))[0])
            self.assertEqual(200, get("/return?" + urlencode(correct))[0])
            redemption = handoff.result(timeout=3)
        self.assertEqual("controlled-code", redemption["code"])
        self.assertEqual("S256", params["code_challenge_method"][0])
        sent = []

        def send(path, body, headers):
            if path == "/token":
                self.assertEqual(params["redirect_uri"], parse_qs(body)["redirect_uri"])
                return {"token_type": "Bearer", "access_token": "x" * 43}
            request = json.loads(body)
            sent.append(request["method"])
            if request["method"] == "tools/call":
                self.assertEqual(probe.TOOL, headers["MCP-Name"])
                self.assertEqual({}, request["params"]["arguments"])
                result = {"content": [{"type": "text", "text": "synthetic"}]}
            else:
                result = {"tools": [{"name": probe.TOOL}]}
            return {"jsonrpc": "2.0", "id": request["id"], "result": result}

        output = StringIO()
        with redirect_stdout(output):
            probe.verify(redemption, send)
        for marker in ("synthetic", "controlled-code", "x" * 43, redemption["code_verifier"]):
            self.assertNotIn(marker, output.getvalue())
        self.assertEqual(["tools/list", "tools/call"], sent)

    def test_disallows_ambiguous_callback_and_nonmatching_tool(self):
        with self.assertRaises(ValueError):
            oauth_probe.callback("/return?state=x&state=y&code=z&iss=bad", "x")

        def send(path, body, headers):
            if path == "/token":
                return {"token_type": "Bearer", "access_token": "x" * 43}
            self.assertEqual("tools/list", headers["MCP-Method"])
            return {"jsonrpc": "2.0", "id": 1, "result": {"tools": [{"name": "unapproved"}]}}

        with self.assertRaises(ValueError):
            probe.verify({}, send)


if __name__ == "__main__":
    unittest.main()
