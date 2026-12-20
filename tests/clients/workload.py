"""Real client workload check. Run only inside the disconnected synthetic fixture."""

import asyncio
import json
import os
from pathlib import Path
import ssl
import subprocess
import sys

from httpx2 import AsyncClient
from mcp import ClientSession
from mcp.client.streamable_http import streamable_http_client

URL = "https://east.example.org/mcp"
TOOL = "find__search"
LEAF = "/tmp/local.crt"


def claude():
    def command(*args):
        return subprocess.run(["/tmp/claude", "mcp", *args], capture_output=True, timeout=30, check=True).stdout

    print("Claude Code 2.1.332", flush=True)
    command("add", "--transport", "http", "--header", "Authorization: Bearer ${SYNTHETIC_WORKLOAD}",
            "--", "gateway", URL)
    assert b"Connected" in command("get", "gateway")
    print("Claude connected", flush=True)


def codex():
    print("Codex 0.172.0", flush=True)
    home = Path(os.environ["CODEX_HOME"])
    home.mkdir()
    (home / "config.toml").write_text(
        f'[mcp_servers.gateway]\nurl="{URL}"\nbearer_token_env_var="SYNTHETIC_WORKLOAD"\n')
    process = subprocess.Popen(["/tmp/codex", "app-server"], text=True, stdin=subprocess.PIPE,
                               stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)

    def rpc(number, method, **params):
        request = {"jsonrpc": "2.0", "method": method, "params": params}
        if number is not None:
            request["id"] = number
        print(json.dumps(request), file=process.stdin, flush=True)
        if number is not None:
            for line in process.stdout:
                reply = json.loads(line)
                if reply.get("id") == number:
                    return reply["result"]
            raise RuntimeError("Client stopped")

    try:
        rpc(1, "initialize", clientInfo={"name": "trial", "version": "1"}, capabilities={"experimentalApi": True})
        rpc(None, "initialized")
        status = rpc(2, "mcpServerStatus/list")
        gateway, = [s for s in status["data"] if s["name"] == "gateway"]
        assert list(gateway["tools"]) == [TOOL]
        # An ephemeral thread identifies the tool scope. No model turn is started.
        session = rpc(3, "thread/start", ephemeral=True)
        result = rpc(4, "mcpServer/tool/call", threadId=session["thread"]["id"],
                     server="gateway", tool=TOOL, arguments={})
        assert result["content"] and not result.get("isError")
        print("Codex list and call passed", flush=True)
    finally:
        process.terminate()
        process.wait(timeout=5)


async def python_sdk():
    tls = ssl.create_default_context(cafile=LEAF)
    headers = {"Authorization": "Bearer " + os.environ["SYNTHETIC_WORKLOAD"]}
    for method in ("discover", "initialize"):
        print("Python mcp 2.3.0", method, flush=True)
        async with AsyncClient(headers=headers, verify=tls) as http:
            async with streamable_http_client(URL, http_client=http) as (read, write, *_):
                async with ClientSession(read, write) as session:
                    await getattr(session, method)()
                    assert [tool.name for tool in (await session.list_tools()).tools] == [TOOL]
                    result = await session.call_tool(TOOL, {})
                    assert result.content and not result.is_error
        print("Python list and call passed", flush=True)


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Enable assertions.")
    os.chdir("/tmp")
    os.environ.update(CODEX_HOME="/tmp/codex-home", CLAUDE_CONFIG_DIR="/tmp/claude-home", HOME="/tmp",
                      NODE_EXTRA_CA_CERTS=LEAF, SSL_CERT_FILE=LEAF, CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC="1")
    try:
        claude()
        codex()
        asyncio.run(python_sdk())
    except Exception:
        sys.exit("Isolated workload client verification failed.")
