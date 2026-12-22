"""Render locally and check cross-resource contracts. No Kubernetes API calls."""

import json
from pathlib import Path
import subprocess
import sys


def render(directory):
    rendered = subprocess.check_output(["kubectl", "kustomize", directory])
    return json.loads(subprocess.check_output(
        ["ruby", "-ryaml", "-rjson", "-e", "puts JSON.dump(YAML.load_stream(STDIN.read))"], input=rendered))


def validate():
    resources = render(".") + render("deploy/openshift/ingress")

    def only(kind):
        result, = [item for item in resources if item["kind"] == kind]
        return result

    assert len(resources) == 9
    deployment = only("Deployment")
    template = deployment["spec"]["template"]
    spec = template["spec"]
    assert deployment["spec"]["strategy"]["type"] == "Recreate" and deployment["spec"]["replicas"] == 0
    assert spec["terminationGracePeriodSeconds"] >= 75 and spec["automountServiceAccountToken"] is False
    assert spec["securityContext"]["runAsNonRoot"] and "runAsUser" not in spec["securityContext"]
    container, = spec["containers"]
    assert container["securityContext"]["readOnlyRootFilesystem"]
    assert "runAsUser" not in container["securityContext"]
    port, = container["ports"]
    assert port == {"name": "http", "containerPort": 8080}
    for key, path in [("startupProbe", "live"), ("livenessProbe", "live"), ("readinessProbe", "ready")]:
        assert container[key]["httpGet"] == {"path": "/health/" + path, "port": "http"}
    service = only("Service")
    assert service["spec"]["selector"] == template["metadata"]["labels"]
    assert service["spec"]["ports"] == [{"name": "http", "port": 8080, "targetPort": "http"}]
    policy = only("NetworkPolicy")["spec"]
    assert policy["podSelector"]["matchLabels"] == service["spec"]["selector"]
    ingress, = policy["ingress"]
    assert ingress["ports"] == [{"port": 8080, "protocol": "TCP"}]
    peer, = ingress["from"]
    assert peer["namespaceSelector"]["matchLabels"]["kubernetes.io/metadata.name"] == "openshift-ingress"
    assert peer["podSelector"]["matchLabels"]

    graph = only("ConfigMap")
    assert graph["immutable"] and graph["metadata"]["name"].startswith("mcpgateway-graph-")
    defaults = json.loads(graph["data"]["defaults.json"])
    assert "trustedProxies" not in defaults
    portal = json.loads(graph["data"]["cloudflare-mcp.json"])
    routes = [item for item in resources if item["kind"] == "Route"]
    assert {"https://" + route["spec"]["host"] for route in routes} == {portal["origin"], defaults["callbackOrigin"]}
    for route in routes:
        assert route["apiVersion"] == "route.openshift.io/v1"
        assert route["spec"]["tls"] == {"termination": "edge", "insecureEdgeTerminationPolicy": "None"}
        assert route["spec"]["to"] == {"kind": "Service", "name": service["metadata"]["name"]}
        assert route["spec"]["port"]["targetPort"] == "http"
        assert route["metadata"]["annotations"]["haproxy.router.openshift.io/set-forwarded-headers"] == "replace"
    store = only("SecretStore")
    external = only("ExternalSecret")
    assert external["apiVersion"] == store["apiVersion"] == "external-secrets.io/v1"
    auth = store["spec"]["provider"]["vault"]["auth"]["kubernetes"]["serviceAccountRef"]
    assert auth == {"name": only("ServiceAccount")["metadata"]["name"], "audiences": ["vault"]}
    secret = external["spec"]
    assert secret["target"]["immutable"] and secret["refreshPolicy"] == "CreatedOnce"
    assert secret["secretStoreRef"] == {"name": store["metadata"]["name"], "kind": "SecretStore"}
    expected = {"oauth_database": "database", "entra_proxy_secret": "proxy",
                "oauth_signing.pfx": "signing", "oauth_encryption.pfx": "encryption"}
    assert json.loads(graph["data"]["entra-local.json"])["proxy"]["clientSecretFile"] == "entra_proxy_secret"
    assert {entry["secretKey"]: entry["remoteRef"]["property"] for entry in secret["data"]} == expected
    for entry in secret["data"]:
        ref = entry["remoteRef"]
        assert ref["key"] == "mcpgateway/portal" and ref["version"] == "1"
        assert (ref.get("decodingStrategy") == "Base64") == entry["secretKey"].endswith(".pfx")
    paths = {e["name"]: e["value"] for e in container["env"]}
    assert paths.pop("TrustedProxies__0") == "192.0.2.10"
    assert {m["name"]: m["mountPath"] for m in container["volumeMounts"] if m.get("readOnly")} == {
        "graph": paths["ConfigDirectory"], "credentials": paths["SecretDirectory"]}
    volumes = {v["name"]: v["projected"] for v in spec["volumes"] if "projected" in v}
    projected = {}
    for name, kind, source, files in [
        ("graph", "configMap", graph["metadata"]["name"], {
            "defaults.json": "defaults.json", "local.json": "policies/local.json",
            "entra-local.json": "entra/local.json", "cli.json": "clients/cli.json",
            "cloudflare-mcp.json": "portals/cloudflare-mcp.json", "cloudflare.json": "backends/cloudflare.json"}),
        ("credentials", "secret", secret["target"]["name"], {key: key for key in expected})
    ]:
        volume = volumes[name]
        assert volume["defaultMode"] == 0o440
        projection, = volume["sources"]
        assert projection[kind]["name"] == source and not projection[kind].get("optional")
        assert {file["key"]: file["path"] for file in projection[kind]["items"]} == files
        if name == "graph":
            assert set(files) == set(graph["data"])
            projected = {path: graph["data"][key] for key, path in files.items()}

    for action, count in [("--validate", 0), ("--cleanup-preview", 1), ("--cleanup-apply", 2)]:
        args = [action] + ["A" * 64] * count
        job = json.loads(subprocess.check_output([sys.executable, "scripts/maintenance_job.py", *args],
                                                 input=json.dumps(deployment).encode()))
        task = job["spec"]["template"]["spec"]
        assert task["restartPolicy"] == "Never" and job["spec"]["backoffLimit"] == 0
        worker, = task["containers"]
        assert worker["args"] == args and task["volumes"] == spec["volumes"]
        for field in ("volumeMounts", "env", "image", "securityContext"):
            assert worker[field] == container[field]
    for state, args in [({"replicas": 1}, ["--validate"]), ({}, ["--cleanup-apply", "A" * 64]),
                        ({}, ["--cleanup-preview", "not-a-fingerprint"])]:
        deployment["status"] = state
        rejected = subprocess.run([sys.executable, "scripts/maintenance_job.py", *args],
                                  input=json.dumps(deployment).encode(), capture_output=True)
        assert rejected.returncode and not rejected.stdout
    print("Both Kustomizations, Vault projections, ingress and maintenance Jobs passed offline contract checks.")
    return paths, projected


if __name__ == "__main__":
    if not __debug__:
        sys.exit("Enable assertions.")
    validate()
