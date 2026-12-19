"""Cloudflare probe checks with synthetic results only."""

from contextlib import redirect_stdout
from io import StringIO
import json
import sys
import unittest

sys.dont_write_bytecode = True
import cloudflare


class CloudflareTest(unittest.TestCase):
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
