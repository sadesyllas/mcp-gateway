"""Cloudflare probe checks with synthetic results only."""

from contextlib import redirect_stdout
from io import StringIO
import json
import sys
import unittest
from unittest.mock import patch

sys.dont_write_bytecode = True
import cloudflare


class CloudflareTest(unittest.TestCase):
    def test_list_only_checks_use_the_original_session_and_require_actual_removal(self):
        visible = [{"name": t} for t in ("cf__search", "cf__docs", "cf__whoami")]
        for mode, catalogs in (("list", [visible]), ("skip", [[]]), ("expiry", [visible, []]),
                               ("disconnect", [visible, []])):
            requests = []

            def send(path, body, headers):
                requests.append(path)
                if path == "/token":
                    return {"token_type": "Bearer", "access_token": "x" * 43}
                request = json.loads(body)
                self.assertEqual(headers["Authorization"], "Bearer " + "x" * 43)
                self.assertEqual(request["method"], "tools/list")
                return {"jsonrpc": "2.0", "id": request["id"], "result": {"tools": catalogs[len(requests) - 2]}}

            with self.subTest(mode=mode), redirect_stdout(StringIO()), patch("builtins.input") as wait:
                cloudflare.verify({}, send, mode=mode)
                self.assertEqual(requests, ["/token"] + ["/mcp"] * len(catalogs))
                self.assertEqual(wait.call_count, len(catalogs) - 1)
                if mode == "disconnect":
                    self.assertIn("confirm Disconnect everywhere for cloudflare/default", wait.call_args.args[0])
                if catalogs[-1] == []:
                    requests.clear()
                    catalogs[-1] = visible
                    with self.assertRaises(ValueError):
                        cloudflare.verify({}, send, mode=mode)

    def test_ambiguous_call_is_never_repeated(self):
        calls = []

        def send(path, body, headers):
            if path == "/token":
                return {"token_type": "Bearer", "access_token": "x" * 43}
            request = json.loads(body)
            calls.append(request["method"])
            if request["method"] == "tools/call":
                raise TimeoutError()
            return {"jsonrpc": "2.0", "id": request["id"],
                    "result": {"tools": [{"name": t} for t in ("cf__search", "cf__docs", "cf__whoami")]}}

        with redirect_stdout(StringIO()), self.assertRaises(TimeoutError):
            cloudflare.verify({}, send)
        self.assertEqual(calls, ["tools/list", "tools/call"])

    def test_exact_filtered_list_before_call_and_no_result_output(self):
        tools = ["cf__search", "cf__docs", "cf__whoami"]
        for extra in ([], ["cf__execute"], ["cf__unknown"], ["cf__whoami"]):
            calls = []

            def send(path, body, headers):
                if path == "/token":
                    return {"token_type": "Bearer", "access_token": "x" * 43}
                request = json.loads(body)
                if request["method"] == "tools/call":
                    calls.append(request["params"]["name"])
                    self.assertEqual(headers["MCP-Name"], "cf__whoami")
                    self.assertEqual(request["params"]["arguments"], {})
                    result = {"content": [{"type": "text", "text": "seeded-person@example.test"}]}
                else:
                    self.assertEqual(request["method"], "tools/list")
                    result = {"tools": [{"name": t} for t in tools + extra]}
                return {"jsonrpc": "2.0", "id": request["id"], "result": result}

            output = StringIO()
            with redirect_stdout(output):
                if extra:
                    with self.assertRaises(ValueError):
                        cloudflare.verify({}, send)
                    self.assertFalse(calls)
                else:
                    cloudflare.verify({}, send)
                    self.assertEqual(["cf__whoami"], calls)
            self.assertNotIn("seeded-", output.getvalue())
            self.assertNotIn("x" * 43, output.getvalue())


if __name__ == "__main__":
    unittest.main()
