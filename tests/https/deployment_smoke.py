#!/usr/bin/env python3
"""Exercise the ordinary image on Colima without using the private deployment."""

import json
import os
from pathlib import Path
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import time

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
from local_https import HOST, ROOT, prepare, project_id
from local_profile import PROXY, WORKLOAD
from profile_test import SCRIPT, snapshot

DOCKER = ("docker", "--context", "colima")


def run(*args, expected=0, **kwargs):
    result = subprocess.run(args, capture_output=True, **kwargs)
    assert all(value not in result.stdout + result.stderr for value in markers), "Secret in command output"
    if result.returncode != expected:
        raise AssertionError((args, result.stderr[-1000:]))
    return result.stdout.strip()


def projected(root, config, credentials):
    # Read the operator example itself. Simulate kubelet's ..data symlink and
    # per-entry links so .NET must follow projected directories and files.
    external, deployment = json.loads(run("ruby", "-ryaml", "-rjson", "-e",
        "puts JSON.dump(YAML.load_stream(STDIN.read))", input=(ROOT / "docs/openshift-mounts.yaml").read_bytes()))
    pod = deployment["spec"]["template"]["spec"]
    container, = pod["containers"]
    paths = {e["name"]: e["value"] for e in container["env"]}
    graph = paths["ConfigDirectory"]
    keys = paths["SecretDirectory"]
    assert {item["name"]: item["mountPath"] for item in container["volumeMounts"] if item["readOnly"]} == {
        "graph": graph, "credentials": keys}
    spec = external["spec"]
    assert spec["secretStoreRef"] == {"name": "portal-vault", "kind": "SecretStore"}
    names = {item["secretKey"] for item in spec["data"]}
    assert names == {PROXY, "oauth_database", "oauth_signing.pfx", "oauth_encryption.pfx"}
    for item in spec["data"]:
        assert (item["remoteRef"].get("decodingStrategy") == "Base64") == item["secretKey"].endswith(".pfx")
    files = {("entra-" if f.parent.name == "entra" else "") + f.name: f for f in config.rglob("*.json")}
    files["empty"] = config / "backends/.gitkeep"
    for volume in pod["volumes"]:
        mount = root / volume["name"]
        data = mount / "..revision"
        data.mkdir(parents=True)
        source, = volume["projected"]["sources"]
        if "configMap" in source:
            projection = source["configMap"]
            assert projection["name"] == "mcpgateway-graph-v1"
            inputs = files
        else:
            projection = source["secret"]
            assert projection["name"] == spec["target"]["name"]
            inputs = {key: credentials / key for key in names}
        assert set(inputs) == {i["key"] for i in projection["items"]}
        for item in projection["items"]:
            destination = data / item["path"]
            destination.parent.mkdir(exist_ok=True)
            shutil.copyfile(inputs[item["key"]], destination)
        (mount / "..data").symlink_to(data.name)
        for entry in data.iterdir():
            (mount / entry.name).symlink_to(Path("..data") / entry.name)
    return graph, keys


def ready(container, valid):
    url = "http://127.0.0.1:8080/health/"
    for _ in range(100):
        if subprocess.run([*DOCKER, "exec", container, "wget", "-qO-", url + "live"],
                          capture_output=True).stdout == b"MCPGateway live":
            break
        time.sleep(0.2)
    else:
        raise AssertionError("Container never became live")
    probe = run(*DOCKER, "exec", container, "sh", "-c", "wget -SO- " + url + "ready 2>&1 || true")
    assert (b"200 OK" in probe and b"MCPGateway ready" in probe) if valid else b"503" in probe, probe


def path_checks(root, image, network, graph, keys):
    def exercise(config_path="/app/config", secret_path="/run/secrets", env=(), options=(), missing=None):
        # These projected replicas share the direct TLS primary. Use the same
        # ingress binding as validation and offline publication in compose.https.
        args = [*DOCKER, "run", "--user", f"{os.getuid()}:0", "--network", network,
                "-e", "TrustedProxies=[]", "-v", f"{root}/graph:{config_path}:ro", "-v", f"{root}/credentials:{secret_path}:ro", *env]
        validate = [*args, "--rm", image, "--validate", *options]
        if missing:
            missing.rename(missing.with_suffix(".missing"))
        run(*validate, expected=1 if missing else 0)
        container = run(*args, "-d", image, *options).decode()
        try:
            ready(container, not missing)
            if missing:
                missing.with_suffix(".missing").rename(missing)
                run(*validate)
                ready(container, False)
                run(*DOCKER, "restart", container)
                ready(container, True)
            run(*DOCKER, "logs", container)
        finally:
            run(*DOCKER, "rm", "-f", container)

    config_env = ["-e", "ConfigDirectory=" + graph]
    secret_env = ["-e", "SecretDirectory=" + keys]
    exercise()
    exercise(config_path=graph, env=config_env)
    exercise(secret_path=keys, env=secret_env)
    exercise(graph, keys, ["-e", "ConfigDirectory=/missing", "-e", "SecretDirectory=/missing"],
             ["--ConfigDirectory", graph, "--SecretDirectory", keys])
    for name in ("graph/defaults.json", "credentials/" + PROXY, "credentials/oauth_encryption.pfx"):
        exercise(graph, keys, config_env + secret_env, missing=root / name)


def rejected_overrides(root, env, graph, client):
    # A graph that would otherwise validate must be rejected before the
    # first Docker call. Use a tripwire so even a regression never binds it.
    other = root / "other-environments" / "first"
    shutil.copytree(graph, other)
    foreign = other / "client-secrets"
    foreign.mkdir()
    marker = secrets.token_hex(32).encode()
    markers.append(marker)
    (foreign / WORKLOAD).write_bytes(marker)
    probe = root / "docker"
    called = root / "invoked"
    probe.write_text('#!/bin/sh\ntouch "$(dirname "$0")/invoked"\nexit 2\n')
    probe.chmod(0o700)
    for path in (other.parent, other, foreign, client.parent.with_name("CLIENT-SECRETS")):
        invalid = dict(env, MCPGATEWAY_CONFIG_DIR=str(path), PATH=str(root) + os.pathsep + env["PATH"])
        for args in (["validate"], ["up", "--deployment"]):
            run(SCRIPT, *args, env=invalid, expected=1)
            assert not called.exists()
    assert (foreign / WORKLOAD).read_bytes() == marker


def smoke(root):
    fixture, deployment = root / "controlled", root / "normal"
    prepare(fixture)
    controlled = snapshot(fixture)
    graph, credentials = root / "inputs", root / "files"
    shutil.copytree(fixture / "config", graph)
    portal = graph / "portals/cloudflare-mcp.json"
    registration = graph / "entra/local.json"
    registration.write_text(registration.read_text().replace("proxy_secret", PROXY))
    env = dict(os.environ, MCPGATEWAY_LOCAL_DIR=str(deployment), MCPGATEWAY_TLS_DIR=str(fixture),
               MCPGATEWAY_CONFIG_DIR=str(graph), MCPGATEWAY_SECRET_DIR=str(credentials))

    def local(*args):
        return run(SCRIPT, *args, env=env)

    local("prepare")
    proxy, workload = (secrets.token_hex(32).encode() for _ in range(2))
    markers.extend([proxy, workload, (credentials / "postgres_password").read_bytes()])
    (credentials / PROXY).write_bytes(proxy)
    # Simulate an existing profile and alternate old and current path settings.
    project_path = deployment / "project"
    project_path.write_text(project_path.read_text().replace("mcpgateway-", "mcpkoskino-"))
    project = project_id(deployment)
    assert project != project_id(fixture)
    client = deployment / "client-secrets" / WORKLOAD
    profile_paths = projected(root, graph, credentials)
    intended = root / "empty-catalog"
    shutil.copytree(graph, intended)
    # Keep the projected empty profile. Exercise a backend with the same four
    # portal secrets and no additional service in the ordinary private profile.
    shutil.copyfile(ROOT / "config/examples/backends/issues.json", graph / "backends/issues.json")
    definition = json.loads(portal.read_text())
    definition["backends"] = [{"name":"issues"}]
    portal.write_text(json.dumps(definition))
    try:
        local("validate")
        legacy = {key.replace("MCPGATEWAY_", "MCPKOSKINO_"): value for key, value in env.items()}
        run(SCRIPT, "up", "--deployment", env=legacy)

        def sql(statement):
            return run(*DOCKER, "exec", project + "-postgres-1", "psql", "-U", "postgres",
                       "-v", "ON_ERROR_STOP=1", "-Atc", statement)

        def volume():
            return run(*DOCKER, "inspect", "-f",
                       '{{range .Mounts}}{{if eq .Type "volume"}}{{.Name}}{{end}}{{end}}',
                       project + "-postgres-1")

        sql("CREATE TABLE rename_probe AS SELECT 42 AS value")
        original = volume()
        backup = root / "saved-project"
        project_path.rename(backup)
        try:
            for settings in (legacy, env):
                run(SCRIPT, "prepare", env=settings, expected=1)
                assert not project_path.exists()
        finally:
            backup.rename(project_path)
        local("up", "--deployment")
        assert original and original == volume()
        assert sql("SELECT value FROM rename_probe") == b"42"
        assert not client.exists()
        client.write_bytes(workload)
        rejected_overrides(root, env, graph, client)
        local("validate")
        assert run("curl", "-q", "--noproxy", "*", "--cacert", fixture / "portal.crt", "--connect-to",
                   f"{HOST}:443:127.0.0.1:18443", "-fsS", f"https://{HOST}/health/ready") == b"MCPGateway ready"
        expected = {"portal": {"/app/config": graph, "/run/secrets/portal.pfx": fixture / "portal.pfx",
                               **{"/run/secrets/" + name: credentials / name for name in (
                                   PROXY, "oauth_database", "oauth_signing.pfx", "oauth_encryption.pfx")}},
                    "postgres": {"/run/secrets/postgres_password": credentials / "postgres_password"}}
        assert set(run(*DOCKER, "ps", "--filter", "label=com.docker.compose.project=" + project,
                       "--format", '{{.Label "com.docker.compose.service"}}').decode().splitlines()) == set(expected)
        for service, sources in expected.items():
            name = project + "-" + service + "-1"
            info, = json.loads(run(*DOCKER, "inspect", name))
            assert not run(*DOCKER, "port", name)
            assert all(WORKLOAD not in value for value in info["Config"]["Env"])
            if service == "portal":
                assert "TrustedProxies=[]" in info["Config"]["Env"]
            mounts = [m for m in info["Mounts"] if m["Type"] == "bind"]
            assert {m["Destination"]: Path(m["Source"]) for m in mounts} == sources
            assert not any(m["RW"] for m in mounts)
            run(*DOCKER, "logs", name)
        assert run(*DOCKER, "exec", project + "-postgres-1", "psql", "-U", "postgres", "-Atc",
                   "SELECT count(*) FROM backend_auth.named_grants, backend_auth.logins") == b"0"
        # The projected ConfigMap describes the original empty catalog. Publish
        # that graph offline before starting projected replicas on this primary.
        intended_env = dict(env, MCPGATEWAY_CONFIG_DIR=str(intended))
        validation = run(SCRIPT, "validate", env=intended_env)
        expected_graph = re.search(rb"^Graph ([A-F0-9]{64})$", validation, re.M)[1].decode()
        local("drain", "--deployment")
        maintenance = ["--deployment", "--expected", expected_graph]
        preview = run(SCRIPT, "cleanup-preview", *maintenance, env=intended_env)
        receipt = re.search(rb"^Receipt ([A-F0-9]{64})$", preview, re.M)[1].decode()
        run(SCRIPT, "cleanup-apply", *maintenance, "--receipt", receipt, env=intended_env)
        assert sql("SELECT pending IS NULL AND accepted IS NOT NULL FROM backend_auth.deployment") == b"t"
        path_checks(root, project + "-portal", project + "_default", *profile_paths)
    finally:
        local("down", "--deployment")
    assert not (deployment / "tunnel.sock").exists()
    assert not run(*DOCKER, "ps", "-aq", "--filter", "label=com.docker.compose.project=" + project)
    assert snapshot(fixture) == controlled
    assert client.read_bytes() == workload
    run("git", "grep", "-lF", "-f", "-", "--", cwd=ROOT, input=b"\n".join(markers), expected=1)
    print("Normal HTTPS, isolated mounts, projected paths, validation, readiness, restart and teardown passed.")


if __name__ == "__main__":
    if not __debug__:
        raise SystemExit("Assertions must be enabled.")
    os.umask(0o077)
    markers = []
    with tempfile.TemporaryDirectory(dir=Path.home()) as private:
        smoke(Path(private))
