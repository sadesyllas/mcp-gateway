"""Run the private-environment CLI with an isolated home and a terminal."""

import json
import os
from pathlib import Path
import pty
import secrets
import select
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "scripts/local_https.py"
sys.dont_write_bytecode = True
sys.path.insert(0, str(SCRIPT.parent))
from local_https import certificate


def snapshot(folder):
    return {path.relative_to(folder): path.read_bytes() if path.is_file() else None
            for path in folder.rglob("*")}


def enter_secret(action, env, value):
    master, slave = pty.openpty()
    try:
        # Without a controlling terminal getpass must disable echo on stdin.
        with subprocess.Popen([SCRIPT, action], stdin=slave, stdout=slave, stderr=slave,
                              env=env, start_new_session=True) as process:
            try:
                output = b""
                while b"(hidden): " not in output:
                    if not select.select([master], [], [], 5)[0]:
                        raise AssertionError("Hidden prompt unavailable")
                    output += os.read(master, 4096)
                os.write(master, value + b"\n")
                assert process.wait(timeout=10) == 0
                while select.select([master], [], [], 0)[0]:
                    output += os.read(master, 4096)
                assert value not in output
            finally:
                if process.poll() is None:
                    process.kill()
    finally:
        os.close(master)
        os.close(slave)


class ProfileTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        base = Path(temp.name) / ".mcpgateway"
        self.env = {k: v for k, v in os.environ.items() if not k.startswith(("MCPGATEWAY_", "MCPKOSKINO_"))}
        self.env["HOME"] = temp.name
        self.old = base / "atlassian-mcp-live"
        self.new = base / "environments/local"
        self.backup = self.new.with_name("local.config-before-migration")
        shutil.copytree(ROOT / "config/examples/local", self.old / "config")

    def cli(self, action, success=True):
        result = subprocess.run([SCRIPT, action], env=self.env, capture_output=True)
        self.assertEqual(result.returncode == 0, success, result.stderr)
        return result.stdout + result.stderr

    def test_maintenance_keeps_existing_project_and_database(self):
        graph, receipt = "A" * 64, "B" * 64

        def invoke(*args):
            return subprocess.run([SCRIPT, *args], env=self.env, capture_output=True)

        self.assertNotEqual(0, invoke("drain", "--deployment").returncode)
        self.assertFalse((self.new / "project").exists())
        self.cli("migrate")
        self.cli("prepare")
        tls = self.new.parent.parent / "cloudflare-mcp"
        tls.mkdir(exist_ok=True)
        certificate(tls, "portal")
        docker = self.new / "docker"
        docker.write_text('#!/bin/sh\necho "$@"\n')
        docker.chmod(0o700)
        self.env["PATH"] = str(self.new) + os.pathsep + self.env["PATH"]
        before = snapshot(self.new)
        self.assertNotEqual(0, invoke("cleanup-preview", "--expected", graph).returncode)
        self.assertNotEqual(0, invoke("cleanup-apply", "--deployment", "--expected", graph).returncode)
        for args, expected in [
            (["drain"], "stop -t 75 portal"),
            (["cleanup-preview", "--expected", graph], "portal --cleanup-preview " + graph),
            (["cleanup-apply", "--expected", graph, "--receipt", receipt], f"portal --cleanup-apply {graph} {receipt}"),
        ]:
            result = invoke(*args, "--deployment")
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertIn(b"-p " + before[Path("project")], result.stdout)
            self.assertTrue(result.stdout.decode().strip().endswith(expected))
            self.assertNotIn(b"--volumes", result.stdout)
        self.assertEqual(before, snapshot(self.new))

    def test_controlled_cutover_preserves_projects_and_fails_closed_on_partial_moves(self):
        self.cli("migrate")
        self.cli("prepare")
        private = snapshot(self.new)
        home = self.old.parent
        original = home / "atlassian-mcp"
        target = home / "cloudflare-mcp"
        invoked = self.docker_probe()
        self.cli("stage")
        staged = snapshot(target)
        self.cli("stage", False)
        target.rename(original)
        self.cli("up", False)
        self.cli("stage", False)
        self.assertFalse(target.exists())
        self.assertFalse(invoked.exists())
        subprocess.run([SCRIPT, "drain", "--controlled"], env=self.env, check=True)
        self.assertIn(staged[Path("project")], invoked.read_bytes())
        invoked.unlink()
        target.mkdir()
        for action in ("stage", "up", "down", "validate"):
            self.assertIn(b"Both controlled profiles", self.cli(action, False))
        for script, args in (("smoke", ["--running"]), ("cloudflare", []), ("atlassian", [])):
            result = subprocess.run([sys.executable, ROOT / "tests/https" / (script + ".py"), *args],
                                    env=self.env, capture_output=True, timeout=5)
            self.assertIn(b"Both controlled profiles", result.stderr)
            self.assertNotIn(b"/start", result.stdout)
        self.assertEqual(staged, snapshot(original))
        self.assertEqual(private, snapshot(self.new))
        self.assertFalse(invoked.exists())
        target.rmdir()
        original.rename(target)
        portal = target / "config/portals/cloudflare-mcp.json"
        current = json.loads(portal.read_text())
        for field, value in (("id", "other"), ("origin", "https://other.example.org"),
                             ("hosts", ["unrelated.test"]), ("hosts", current["hosts"] + ["auth.mcpkoskino.test"])):
            portal.write_text(json.dumps({**current, field: value}))
            self.cli("up", False)
            self.assertFalse(invoked.exists())
        portal.write_bytes(staged[portal.relative_to(target)])
        duplicate = portal.with_name("atlassian-mcp.json")
        shutil.copyfile(portal, duplicate)
        self.cli("up", False)
        duplicate.unlink()
        self.assertFalse(invoked.exists())
        self.assertEqual(staged, snapshot(target))
        self.assertEqual(private, snapshot(self.new))
        source = home / "isolated"
        shutil.copytree(target / "config", source)
        for args in (["validate", "--source", str(source)], ["cleanup-preview", "--expected", "A"*64]):
            subprocess.run([SCRIPT, *args, "--controlled"], env=self.env, check=True)
            self.assertIn(staged[Path("project")], invoked.read_bytes())
            self.assertIn(b"controlled.yaml", invoked.read_bytes())
        self.assertEqual(staged, snapshot(target))
        self.assertEqual(private, snapshot(self.new))

    def test_existing_installation_preserves_both_projects_and_credentials(self):
        old_home = self.old.parent.with_name(".mcpkoskino")
        self.old.parent.rename(old_home)
        self.cli("migrate")
        self.cli("prepare")
        deployment = old_home / "environments/local"
        fixture = old_home / "atlassian-mcp"
        fixture.mkdir()
        (fixture / "trusted").write_text("fingerprint")
        (fixture / "project").write_text("mcpkoskino-local-1111111111111111")
        (deployment / "project").write_text("mcpkoskino-local-2222222222222222")
        (deployment / "secrets/entra_proxy_secret").write_bytes(secrets.token_bytes(32))
        (deployment / "client-secrets/entra_test_workload_secret").write_bytes(secrets.token_bytes(32))
        expected = snapshot(old_home)
        self.assertEqual(self.cli("home").decode().strip(), str(old_home))
        self.cli("prepare")
        for key, path in (("LOCAL", deployment), ("CONFIG", deployment / "config"),
                          ("SECRET", deployment / "secrets"), ("TLS", fixture)):
            self.env["MCPKOSKINO_" + key + "_DIR"] = str(path)
        self.cli("prepare")
        self.env["MCPGATEWAY_CONFIG_DIR"] = str(deployment / "config")
        self.cli("prepare")
        self.assertEqual(snapshot(old_home), expected)
        self.assertFalse(self.old.parent.exists())
        for conflict in ("", str(old_home / "other")):
            self.env["MCPGATEWAY_CONFIG_DIR"] = conflict
            self.cli("prepare", False)
            self.cli("down", False)
            self.assertEqual(snapshot(old_home), expected)

    def test_ambiguous_homes_require_selection_before_changes(self):
        self.cli("migrate")
        current = self.old.parent
        previous = current.with_name(".mcpkoskino")
        shutil.copytree(current, previous)
        homes = current.parent
        before = snapshot(homes)
        for action in ("home", "migrate", "prepare", "up", "down"):
            self.assertIn(b"MCPGATEWAY_HOME_DIR", self.cli(action, False))
        self.assertEqual(snapshot(homes), before)
        self.env["MCPGATEWAY_HOME_DIR"] = str(current)
        self.env["MCPKOSKINO_SECRET_DIR"] = str(previous / "other")
        self.cli("prepare", False)
        self.assertEqual(snapshot(homes), before)
        del self.env["MCPKOSKINO_SECRET_DIR"]
        self.cli("prepare")
        self.assertRegex((self.new / "project").read_text(), r"^mcpgateway-local-[0-9a-f]{16}$")
        self.assertFalse((previous / "environments/local/project").exists())
        del self.env["MCPGATEWAY_HOME_DIR"]
        self.env.update(MCPGATEWAY_LOCAL_DIR=str(self.new), MCPGATEWAY_TLS_DIR=str(current / "cloudflare-mcp"))
        self.cli("prepare")
        before = snapshot(homes)
        self.cli("up", False)
        self.assertEqual(snapshot(homes), before)

    def test_lost_project_id_does_not_create_another_database(self):
        self.cli("migrate")
        self.cli("prepare")
        project = self.new / "project"
        for value in (None, "invalid"):
            if value is None:
                project.unlink()
            else:
                project.write_text(value)
            before = snapshot(self.new)
            self.cli("prepare", False)
            self.assertEqual(snapshot(self.new), before)

    def docker_probe(self):
        root = Path(self.env["HOME"])
        probe = root / "docker"
        probe.write_text('#!/bin/sh\nprintf "%s\\n" "$@" > "$(dirname "$0")/invoked"\nexit 0\n')
        probe.chmod(0o700)
        self.env["PATH"] = str(root) + os.pathsep + self.env["PATH"]
        return root / "invoked"

    def test_missing_project_stops_before_writes_with_overridden_mounts(self):
        previous = self.old.parent.with_name(".mcpkoskino")
        self.old.parent.rename(previous)
        self.cli("migrate")
        deployment = previous / "environments/local"
        credentials = deployment / "server-files"
        fixture = previous / "atlassian-mcp"
        fixture.mkdir()
        certificate(fixture, "portal")
        called = self.docker_probe()
        self.env["MCPKOSKINO_SECRET_DIR"] = str(credentials)
        self.cli("prepare")
        del self.env["MCPKOSKINO_SECRET_DIR"]
        project = deployment / "project"
        project.unlink()
        for prefix in ("MCPGATEWAY_", "MCPKOSKINO_"):
            self.env[prefix + "SECRET_DIR"] = str(credentials)
            for args in (["prepare"], ["validate"], ["up", "--deployment"]):
                with self.subTest(prefix=prefix, args=args):
                    before = snapshot(previous)
                    result = subprocess.run([SCRIPT, *args], env=self.env, capture_output=True)
                    self.assertIn(b"Restore the original project ID", result.stderr)
                    self.assertFalse(called.exists())
                    self.assertEqual(snapshot(previous), before)
            del self.env[prefix + "SECRET_DIR"]

        # An intentional fresh trial shares the mount without mutating its credentials.
        trial = previous / "trial"
        shutil.copytree(deployment / "config", trial / "config")
        self.env.update(MCPGATEWAY_LOCAL_DIR=str(trial), MCPGATEWAY_SECRET_DIR=str(credentials))
        original = snapshot(credentials)
        self.cli("validate", False)
        self.assertFalse(called.exists())
        self.cli("new-project")
        identity = (trial / "project").read_text()
        self.cli("new-project", False)
        self.cli("validate")
        self.assertIn(identity, called.read_text().splitlines())
        self.assertEqual(snapshot(credentials), original)
        self.assertFalse(project.exists())

    def test_controlled_folder_conflicts_follow_the_selected_private_paths(self):
        self.cli("migrate")
        self.cli("prepare")
        current = self.old.parent
        previous = current.with_name(".mcpkoskino")
        (current / "cloudflare-mcp").mkdir()
        certificate(current / "cloudflare-mcp", "portal")
        shutil.copytree(current, previous)
        called = self.docker_probe()
        for selected, other in ((current, previous), (previous, current)):
            for prefix in ("MCPGATEWAY_", "MCPKOSKINO_"):
                for explicit in (False, True):
                    env = self.env.copy()
                    env[prefix + "LOCAL_DIR"] = str(selected / "environments/local")
                    env[prefix + "TLS_DIR"] = str(selected / "cloudflare-mcp")
                    if explicit:
                        env[prefix + "HOME_DIR"] = str(selected)
                    for conflict in (selected, other):
                        folder = conflict / "atlassian-mcp"
                        folder.mkdir()
                        before = snapshot(current), snapshot(previous)
                        for args in (["validate"], ["drain", "--deployment"]):
                            with self.subTest(root=selected.name, prefix=prefix, explicit=explicit,
                                              conflict=conflict.name, args=args):
                                called.unlink(missing_ok=True)
                                result = subprocess.run([SCRIPT, *args], env=env, capture_output=True)
                                if conflict == selected:
                                    self.assertIn(b"Both controlled profiles", result.stderr)
                                    self.assertFalse(called.exists())
                                else:
                                    self.assertEqual(0, result.returncode, result.stderr)
                                    self.assertTrue(called.exists())
                                self.assertEqual(before, (snapshot(current), snapshot(previous)))
                        folder.rmdir()

    def test_explicit_private_paths_check_the_selected_controlled_project(self):
        self.cli("migrate")
        self.cli("prepare")
        current = self.old.parent
        previous = current.with_name(".mcpkoskino")
        previous.mkdir()
        fixture = current / "cloudflare-mcp"
        fixture.mkdir()
        certificate(fixture, "portal")
        private = (self.new / "project").read_text()
        called = self.docker_probe()
        for prefix in ("MCPGATEWAY_", "MCPKOSKINO_"):
            for explicit in (False, True):
                with self.subTest(prefix=prefix, explicit=explicit):
                    self.env[prefix + "LOCAL_DIR"] = str(self.new)
                    self.env[prefix + "TLS_DIR"] = str(fixture)
                    if explicit:
                        self.env[prefix + "HOME_DIR"] = str(current)
                    (fixture / "project").write_text(private)
                    # A collision must be reported before either tunnel is inspected for shutdown.
                    for folder in (fixture, self.new):
                        (folder / "tunnel.sock").write_text("untouched")
                    before = snapshot(current)
                    for args in (["down", "--deployment"], ["prepare"], ["validate"], ["up", "--deployment"]):
                        result = subprocess.run([SCRIPT, *args], env=self.env, capture_output=True)
                        self.assertIn(b"project IDs must differ", result.stderr)
                        self.assertFalse(called.exists())
                        self.assertEqual(snapshot(current), before)
                    (self.new / "tunnel.sock").unlink()
                    (fixture / "project").write_text("mcpkoskino-local-abcdef0123456789")
                    subprocess.run([SCRIPT, "down", "--deployment"], env=self.env, check=True)
                    self.assertIn(private, called.read_text().splitlines())
                    called.unlink()
                    for key in ("LOCAL_DIR", "TLS_DIR", "HOME_DIR"):
                        self.env.pop(prefix + key, None)

    def test_direct_project_provenance(self):
        from compose import project
        original = {"Name": "mcp-koskino", "ConfigFiles": str(ROOT / "compose.yaml")}
        other = {"Name": "mcp-gateway", "ConfigFiles": "/elsewhere/compose.yaml"}
        self.assertEqual(project([], None), "mcp-gateway")
        self.assertEqual(project([original], None), "mcp-koskino")
        with self.assertRaises(SystemExit):
            project([other], None)
        with self.assertRaises(SystemExit):
            project([original, dict(original, Name="second")], None)
        self.assertEqual(project([original, other], "selected"), "selected")
        for root in (ROOT, Path("/moved")):
            base = str(root / "compose.yaml")
            for override in ("compose.override.yaml", "custom.yml"):
                multi = {"Name": "previous", "ConfigFiles": f"{base},{root / override}"}
                with self.assertRaises(SystemExit):
                    project([multi], None)
                self.assertEqual(project([multi], "previous"), "previous")
            for override in ("compose.deployment.yaml", "tests/https/controlled.yaml"):
                https = {"Name": "mcpgateway-local-1111111111111111",
                         "ConfigFiles": f"{base},{root / 'compose.https.yaml'},{root / override}"}
                self.assertEqual(project([https, original], None), "mcp-koskino")
                self.assertEqual(project([https], None), "mcp-gateway")

    def test_mac_aliases_block_private_writes_and_controlled_access(self):
        self.cli("migrate")
        client = self.new / "client-secrets"
        (client / "entra_test_workload_secret").write_bytes(secrets.token_bytes(32))
        original = snapshot(self.new)

        def alias(path):
            other = path.with_name(path.name.swapcase())
            return other if other.exists() and other.samefile(path) else path

        self.env["MCPGATEWAY_CONFIG_DIR"] = str(alias(client))
        self.cli("prepare", False)
        del self.env["MCPGATEWAY_CONFIG_DIR"]
        checkout = Path(self.env["HOME"]) / "Checkout"
        shutil.copytree(SCRIPT.parent, checkout / "scripts")
        self.env["MCPGATEWAY_SECRET_DIR"] = str(alias(checkout) / "not-created/secrets")
        copy = checkout / "scripts/local_https.py"
        for action in ("prepare", "save-proxy", "save-workload"):
            result = subprocess.run([copy, action], env=self.env, capture_output=True,
                                    start_new_session=True, stdin=subprocess.DEVNULL)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn(b"outside the checkout", result.stderr)
        self.assertFalse((checkout / "not-created").exists())
        self.assertEqual(snapshot(self.new), original)
        del self.env["MCPGATEWAY_SECRET_DIR"]
        controlled = self.old.with_name("cloudflare-mcp")
        for path in (controlled.with_name("CLOUDFLARE-MCP") / "private", controlled):
            self.env["MCPGATEWAY_LOCAL_DIR"] = str(path)
            self.cli("down", False)
        controlled.mkdir()
        self.env["MCPGATEWAY_LOCAL_DIR"] = str(alias(controlled))
        self.cli("down", False)
        self.assertEqual(snapshot(controlled), {})

    def test_another_environment_cannot_supply_a_client_mount(self):
        self.cli("migrate")
        client = self.new / "client-secrets"
        marker = secrets.token_hex(32).encode()
        (client / "entra_test_workload_secret").write_bytes(marker)
        second = self.old.parent / "separate"
        self.env["MCPGATEWAY_LOCAL_DIR"] = str(second)
        (client / "subdirectory").mkdir()
        misplaced = self.old.parent / "another-graph"
        misplaced.mkdir()
        (misplaced / "ENTRA_TEST_WORKLOAD_SECRET").write_bytes(marker)
        for override in (self.new.parent, self.new, client, client / "subdirectory", misplaced):
            with self.subTest(override=override):
                self.env["MCPGATEWAY_CONFIG_DIR"] = str(override)
                result = self.cli("prepare", False)
                self.assertIn(b"client-only", result)
                self.assertNotIn(marker, result)
                self.assertFalse(second.exists())
        self.env["MCPGATEWAY_CONFIG_DIR"] = str(self.new / "config")
        self.cli("prepare")
        self.assertTrue((second / "secrets/oauth_database").exists())

    def test_old_graph_is_preserved_until_callback_origin_is_selected(self):
        defaults = self.old / "config/defaults.json"
        value = json.loads(defaults.read_text())
        del value["callbackOrigin"]
        defaults.write_text(json.dumps(value))
        self.cli("migrate")
        self.cli("prepare")
        before = snapshot(self.new)
        self.assertIn(b"callbackOrigin", self.cli("validate", False))
        self.assertEqual(snapshot(self.new), before)
        self.assertEqual(json.loads((self.new / "config/defaults.json").read_text()), value)

    def test_mismatched_deployment_bundle_stops_before_creating_a_project(self):
        self.cli("migrate")
        tls = self.new.parent.parent / "cloudflare-mcp"
        tls.mkdir()
        # Generate two unrelated dual-name leaves without using any private profile.
        certificate(tls, "portal")
        with tempfile.TemporaryDirectory() as other:
            certificate(Path(other), "portal")
            shutil.copyfile(Path(other) / "portal.pfx", tls / "portal.pfx")
        (self.new / "project").unlink(missing_ok=True)
        for args in (["validate"], ["up", "--deployment"]):
            before = snapshot(tls.parent)
            result = subprocess.run([SCRIPT, *args], env=self.env, capture_output=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn(b"same TLS leaf", result.stderr)
            self.assertEqual(snapshot(tls.parent), before)

    def test_move_restore_and_retry(self):
        config = self.old / "config"
        portal = config / "portals/cloudflare-mcp.json"
        second = json.loads(portal.read_text())
        second.update(id="other", hosts=["other.example.org"], origin="https://other.example.org",
                      backends=["issues"])
        (config / "portals/other.json").write_text(json.dumps(second))
        shutil.copy(ROOT / "config/examples/backends/issues.json", config / "backends")
        (self.old / "secrets").mkdir()
        (self.old / "client-secrets").mkdir()
        (self.old / "secrets/proxy_secret").write_bytes(secrets.token_bytes(25))
        (self.old / "client-secrets/entra_test_workload_secret").write_bytes(secrets.token_bytes(25))
        (self.old / "unrelated").write_text("unchanged")
        original = snapshot(self.old)
        expected = original.copy()
        expected[Path("secrets/entra_proxy_secret")] = expected.pop(Path("secrets/proxy_secret"))
        for _ in range(2):
            self.cli("migrate")
            self.assertFalse(self.old.exists())
            self.cli("migrate")
            actual = snapshot(self.new)
            for name in ("other", "cloudflare-mcp"):
                path = Path("config/portals") / (name + ".json")
                graph = json.loads(original[path])
                graph["oauth"]["clientSecret"] = "entra_proxy_secret"
                self.assertEqual(json.loads(actual[path]), graph)
                actual[path] = original[path]
            self.assertEqual(actual, expected)
            self.new.rename(self.old)
            config.rename(self.old / "config-after")
            self.backup.rename(config)
            (self.old / "secrets/entra_proxy_secret").rename(self.old / "secrets/proxy_secret")
            shutil.rmtree(self.old / "config-after")
            self.assertEqual(snapshot(self.old), original)

    def test_conflicts_and_links_preserve_both_sides(self):
        self.new.mkdir(parents=True)
        (self.new / "existing").write_text("unchanged")
        before = snapshot(self.new)
        self.cli("migrate", False)
        self.assertEqual(snapshot(self.new), before)
        self.new.rename(self.backup)
        self.cli("migrate", False)
        self.backup.rename(self.old / "unrelated")
        (self.old / "secrets").mkdir()
        old = self.old / "secrets/proxy_secret"
        new = self.old / "secrets/entra_proxy_secret"
        old.write_text("first")
        new.write_text("second")
        before = snapshot(self.old)
        self.cli("migrate", False)
        self.assertEqual(snapshot(self.old), before)
        new.unlink()
        new.symlink_to(old)
        self.cli("migrate", False)
        self.assertTrue(new.is_symlink())
        self.assertFalse(self.new.exists())

    def test_empty_backends_and_partial_setup(self):
        self.cli("migrate")
        self.assertTrue((self.new / "config/backends").is_dir())
        self.assertEqual(json.loads((self.new / "config/portals/cloudflare-mcp.json").read_text())["backends"], [])
        self.cli("prepare")
        files = self.new / "secrets"
        self.assertEqual(set(snapshot(files)), set(map(Path, (
            "postgres_password", "oauth_database", "oauth_encryption.pfx", "oauth_signing.pfx"))))
        prepared = snapshot(self.new)
        (files / "oauth_database").unlink()
        self.cli("prepare")
        self.assertEqual(snapshot(self.new), prepared)
        for action, path in [("save-proxy", files / "entra_proxy_secret"),
                             ("save-workload", self.new / "client-secrets/entra_test_workload_secret")]:
            value = (secrets.token_hex(16) + "$! ' \\").encode()
            enter_secret(action, self.env, value)
            self.assertNotIn(value, self.cli(action, False))
            self.assertEqual(path.read_bytes(), value)
        saved = snapshot(self.new)
        self.cli("prepare")
        self.assertEqual(snapshot(self.new), saved)
        for path in (self.new, *self.new.rglob("*")):
            self.assertEqual(stat.S_IMODE(path.stat().st_mode), 0o700 if path.is_dir() else 0o600)
        alias = self.new / "config/unexpected"
        os.link(self.new / "client-secrets/entra_test_workload_secret", alias)
        self.cli("prepare", False)
        alias.unlink()
        self.env["MCPGATEWAY_CONFIG_DIR"] = str(self.new)
        self.cli("prepare", False)
        self.env["MCPGATEWAY_CONFIG_DIR"] = str(self.new / "client-secrets")
        self.cli("prepare", False)


if __name__ == "__main__":
    unittest.main()
