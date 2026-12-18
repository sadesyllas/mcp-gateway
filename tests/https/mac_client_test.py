#!/usr/bin/env python3
"""Exercise host and trust ownership without changing the Mac."""

import hashlib
from pathlib import Path
import ssl
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import mac_client
from local_https import HOST, certificate, create_project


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

    def test_trust_and_deletion_use_only_this_leaf(self):
        certificate(self.folder, "portal")
        cert = self.folder / "portal.crt"
        digest = hashlib.sha256(ssl.PEM_cert_to_DER_cert(cert.read_text())).hexdigest().upper()
        with patch.object(mac_client, "run") as command:
            command.return_value.stdout = b""
            for install in (True, True, False, False):
                mac_client.trust(self.folder, install)
            changes = [call.args for call in command.call_args_list if call.args[1] in
                       ("add-trusted-cert", "delete-certificate")]
            self.assertEqual(changes, [
                ("security", "add-trusted-cert", "-r", "trustRoot", "-p", "ssl", "-s", HOST, "-k", mac_client.KEYCHAIN, cert),
                ("security", "delete-certificate", "-Z", digest, "-t", mac_client.KEYCHAIN)
            ])
            command.return_value.stdout = digest.encode()
            with self.assertRaises(SystemExit):
                mac_client.trust(self.folder, True)


if __name__ == "__main__":
    unittest.main()
