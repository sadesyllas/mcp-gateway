#!/usr/bin/env python3
"""Run the disposable direct stack without deriving its name from the checkout."""

import json
import os
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
DEFAULT = "mcp-gateway"


def project(stacks, selected):
    if selected is not None:
        if not selected.strip():
            raise SystemExit("Set a nonempty COMPOSE_PROJECT_NAME.")
        return selected
    # Only adopt a direct stack from this exact Compose file. A move, a
    # different checkout or more than one project needs an operator choice.
    matches = []
    for stack in stacks:
        name = stack["Name"]
        files = stack["ConfigFiles"]
        if files == str(ROOT / "compose.yaml"):
            matches.append(name)
        elif name in (DEFAULT, "mcp-koskino") or (files.endswith("/compose.yaml") and "," not in files):
            raise SystemExit("Check docker compose ls -a and select COMPOSE_PROJECT_NAME explicitly.")
    if len(matches) > 1:
        raise SystemExit("Multiple projects. Select COMPOSE_PROJECT_NAME explicitly.")
    return matches[0] if matches else DEFAULT


def main():
    env = os.environ.copy()
    for key in ("SEARCH_TOKEN", "POSTGRES_PASSWORD", "PORT"):
        current, previous = "MCPGATEWAY_" + key, "MCPKOSKINO_" + key
        if previous in env:
            if current in env and env[current] != env[previous]:
                raise SystemExit("Conflicting aliases for " + current + ".")
            env[current] = env.pop(previous)
    stacks = json.loads(subprocess.check_output(["docker", "compose", "ls", "-a", "--format", "json"]))
    name = project(stacks, env.get("COMPOSE_PROJECT_NAME"))
    os.chdir(ROOT)
    os.execvpe("docker", ["docker", "compose", "-p", name, "-f", "compose.yaml", *sys.argv[1:]], env)


if __name__ == "__main__":
    main()
