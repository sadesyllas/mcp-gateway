#!/usr/bin/env python3
"""Exercise host and trust ownership without changing the Mac."""

import hashlib
from pathlib import Path
import ssl
import shutil
import socket
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import mac_client
import local_https
from local_https import CALLBACK, HOST, certificate, create_project


class MacClientTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name)
        create_project(self.folder)
        self.hosts = self.folder / "hosts"
        self.original = b"127.0.0.1 localhost\n::1 localhost\n# example\n"
        self.hosts.write_bytes(self.original)

    def test_only_our_exact_line_can_be_removed(self):
        def without_sudo(*args, **kwargs):
            command = next(i for i, arg in enumerate(args) if arg.startswith("/usr/bin/"))
            return subprocess.run(args[command:], check=True, **kwargs)

        with patch.object(mac_client, "HOSTS", self.hosts), patch.object(mac_client, "run", without_sudo):
            for _ in range(2):
                mac_client.mapping(self.folder, True)
            self.assertEqual(self.hosts.read_bytes().count(HOST.encode()), 1)
            self.assertEqual(self.hosts.read_bytes().count(CALLBACK.encode()), 1)
            with self.hosts.open("ab") as stream:
                stream.write(b"# user change\n")
            for _ in range(2):
                mac_client.mapping(self.folder, False)
            self.assertEqual(self.hosts.read_bytes(), self.original + b"# user change\n")
            preexisting = f"127.0.0.1 alias {HOST}\n"
            self.hosts.write_text(preexisting)
            mac_client.mapping(self.folder, True)
            mac_client.mapping(self.folder, False)
            self.assertEqual(self.hosts.read_text(), preexisting)
            self.hosts.write_text(f"192.0.2.1 {HOST}\n")
            with self.assertRaises(SystemExit):
                mac_client.mapping(self.folder, True)

            conflict = f"192.0.2.1 {CALLBACK}\n"
            self.hosts.write_text(conflict)
            with self.assertRaises(SystemExit):
                mac_client.mapping(self.folder, True)
            self.assertEqual(self.hosts.read_text(), conflict)

    def test_upgrade_preserves_old_leaf_and_trust_until_explicit_teardown(self):
        with patch.object(local_https, "NAMES", (HOST,)):
            self.simulate_keychain()
        marker = self.folder / "trusted"
        marker.write_text(self.digest)
        self.entries.add(self.digest)
        old = self.cert.read_bytes()
        with self.assertRaises(SystemExit):
            mac_client.trust(self.folder, True)
        self.assertEqual(self.cert.read_bytes(), old)
        self.assertTrue(marker.exists())
        mac_client.trust(self.folder, False)
        self.assertEqual(self.entries, {self.other})
        self.assertFalse(marker.exists())

    def test_stale_or_unrelated_bundle_fails_before_launch_or_trust(self):
        self.simulate_keychain()
        graph = self.folder / "config"
        shutil.copytree(local_https.ROOT / "config/examples/local", graph)
        bundle = self.folder / "portal.pfx"
        correct = bundle.read_bytes()
        for names in ((HOST,), (HOST, CALLBACK)):
            with self.subTest(names=names), tempfile.TemporaryDirectory() as temp:
                with patch.object(local_https, "NAMES", names):
                    certificate(Path(temp), "portal")
                bundle.write_bytes((Path(temp) / "portal.pfx").read_bytes())
                before = {p: p.read_bytes() for p in self.folder.rglob("*") if p.is_file()}
                with patch.object(local_https, "compose") as compose:
                    with self.assertRaisesRegex(SystemExit, "same TLS leaf"):
                        local_https.up(self.folder)
                    compose.assert_not_called()
                with self.assertRaisesRegex(SystemExit, "same TLS leaf"):
                    mac_client.trust(self.folder, True)
                self.assertEqual(self.entries, {self.other})
                self.assertEqual(before, {p: p.read_bytes() for p in self.folder.rglob("*") if p.is_file()})
        bundle.write_bytes(correct)
        local_https.check_return(graph, self.folder)

    def test_mismatched_trust_marker_blocks_install_before_any_change(self):
        self.simulate_keychain()
        shutil.copytree(local_https.ROOT / "config/examples/local", self.folder / "config")
        (self.folder / "trusted").write_text(self.other)
        with patch.object(mac_client, "mapping") as mapping, patch.object(local_https, "compose") as compose:
            with self.assertRaisesRegex(SystemExit, "Certificate changed"):
                mac_client.configure(self.folder, True)
            with self.assertRaisesRegex(SystemExit, "Certificate changed"):
                local_https.up(self.folder)
            mapping.assert_not_called()
            compose.assert_not_called()
        self.assertEqual(self.entries, {self.other})

    def test_previous_removal_never_touches_current_or_unmarked_entries(self):
        names = local_https.PREVIOUS_NAMES
        with patch.object(local_https, "NAMES", names):
            self.simulate_keychain()
        marker = self.folder / "trusted"
        marker.write_text("wrong")
        self.entries.add(self.digest)
        identity = (self.folder / "project").read_text()
        retained = self.original + f"127.0.0.1 {HOST} # {identity}\n127.0.0.1 {names[0]} # other\n".encode()
        before = retained + "".join(f"127.0.0.1 {name} # {identity}\n" for name in names).encode()
        self.hosts.write_bytes(before)
        security = mac_client.run

        def simulated(*args, **kwargs):
            if args[0] == "security":
                return security(*args, **kwargs)
            return subprocess.run(args[args.index("/usr/bin/sed"):], check=True, **kwargs)

        with patch.object(mac_client, "HOSTS", self.hosts), patch.object(mac_client, "run", simulated):
            for install in (True, False):
                with self.assertRaises(SystemExit):
                    mac_client.configure(self.folder, install, previous=True)
                self.assertEqual(self.hosts.read_bytes(), before)
            marker.write_text(self.digest)
            for _ in range(2):
                mac_client.configure(self.folder, False, previous=True)
                self.assertEqual(self.entries, {self.other})
                self.assertEqual(self.hosts.read_bytes(), retained)

    def test_failed_ssh_exit_never_unlinks_a_live_listener(self):
        path = self.folder / "tunnel.sock"
        with socket.socket(socket.AF_UNIX) as listener:
            listener.bind(str(path))
            listener.listen()
            with patch.object(local_https, "run", side_effect=subprocess.CalledProcessError(255, "ssh")):
                with self.assertRaises(subprocess.CalledProcessError):
                    local_https.down(self.folder)
            self.assertTrue(path.is_socket())

    def test_control_path_cannot_redirect_cleanup_to_another_project(self):
        other = self.folder / "unrelated.sock"
        with socket.socket(socket.AF_UNIX) as control:
            control.bind(str(other))
        (self.folder / "tunnel.sock").symlink_to(other)
        with self.assertRaises(SystemExit):
            local_https.down(self.folder)
        self.assertTrue(other.is_socket())

    def simulate_keychain(self):
        certificate(self.folder, "portal")
        self.cert = self.folder / "portal.crt"
        self.digest = hashlib.sha256(ssl.PEM_cert_to_DER_cert(self.cert.read_text())).hexdigest().upper()
        self.other = "F" * 64
        self.entries = {self.other}
        self.failure = None

        def security(tool, action, *args, **kwargs):
            self.assertEqual(tool, "security")
            if action == "find-certificate":
                return subprocess.CompletedProcess(args, 0, stdout="\n".join(self.entries).encode())
            if action == "add-trusted-cert":
                self.assertEqual(args, ("-r", "trustRoot", "-p", "ssl", "-k", mac_client.KEYCHAIN, self.cert))
                self.assertNotIn(self.digest, self.entries)
                if self.failure == "before":
                    raise subprocess.CalledProcessError(1, args)
                self.entries.add(self.digest)
                if self.failure == "after":
                    raise KeyboardInterrupt
            elif action == "delete-certificate":
                self.assertEqual(args, ("-Z", self.digest, "-t", mac_client.KEYCHAIN))
                self.entries.remove(self.digest)
            elif action == "verify-cert":
                self.assertIn(self.digest, self.entries)
            else:
                self.fail(action)

        mock = patch.object(mac_client, "run", security)
        mock.start()
        self.addCleanup(mock.stop)

    def test_interrupted_add_can_be_removed_then_reinstalled(self):
        self.simulate_keychain()
        self.failure = "after"
        with self.assertRaises(KeyboardInterrupt):
            mac_client.trust(self.folder, True)
        self.assertIn(self.digest, self.entries)
        self.failure = None
        for install in (False, False, True, True, False):
            mac_client.trust(self.folder, install)
            self.assertEqual(self.entries, {self.other, self.digest} if install else {self.other})

    def test_failed_add_without_certificate_preserves_later_unmanaged_entry(self):
        self.simulate_keychain()
        self.failure = "before"
        with self.assertRaises(subprocess.CalledProcessError):
            mac_client.trust(self.folder, True)
        self.entries.add(self.digest)
        with self.assertRaises(SystemExit):
            mac_client.trust(self.folder, True)
        mac_client.trust(self.folder, False)
        self.assertEqual(self.entries, {self.other, self.digest})

    def test_interrupted_removal_tolerates_already_absent_leaf(self):
        self.simulate_keychain()
        mac_client.trust(self.folder, True)
        self.entries.remove(self.digest)
        mac_client.trust(self.folder, False)
        self.assertFalse((self.folder / "trusted").exists())
        self.assertEqual(self.entries, {self.other})


if __name__ == "__main__":
    unittest.main()
