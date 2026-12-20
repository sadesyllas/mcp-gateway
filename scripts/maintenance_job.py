#!/usr/bin/env python3
"""Read the drained Deployment as JSON. Emit one non-retrying maintenance Job."""

import json
import re
import sys


def job(deployment, args):
    if (deployment["kind"] != "Deployment" or deployment["metadata"]["name"] != "mcpgateway"
            or deployment["spec"].get("replicas") != 0
            or deployment.get("status", {}).get("replicas", 0) != 0):
        sys.exit("Select the stopped mcpgateway Deployment and verify all writers have drained.")
    arity = {"--validate": 1, "--cleanup-preview": 2, "--cleanup-apply": 3}
    if not args or len(args) != arity.get(args[0]) or any(not re.fullmatch("[0-9A-Fa-f]{64}", s) for s in args[1:]):
        sys.exit("Expected --validate, --cleanup-preview GRAPH or --cleanup-apply GRAPH RECEIPT.")
    spec = deployment["spec"]["template"]["spec"]
    container, = spec["containers"]
    for field in ("startupProbe", "readinessProbe", "livenessProbe", "ports"):
        container.pop(field, None)
    container["args"] = args
    spec["restartPolicy"] = "Never"
    # Never match the Service selector, even for validation.
    return {"apiVersion": "batch/v1", "kind": "Job",
            "metadata": {"generateName": "mcpgateway-maintenance-"},
            "spec": {"backoffLimit": 0, "template": {"spec": spec}}}


if __name__ == "__main__":
    json.dump(job(json.load(sys.stdin), sys.argv[1:]), sys.stdout)
