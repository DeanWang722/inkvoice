import pathlib
import tempfile
import unittest
import zipfile
from unittest.mock import Mock, patch
from cryptography.fernet import InvalidToken

import native_ds
import vault


class Migration(unittest.TestCase):
    def test_encrypted_export(self):
        password = "fake-test-passphrase-only"
        with tempfile.TemporaryDirectory() as temp:
            root = pathlib.Path(temp)
            for f in native_ds.FILES:
                (root / f).write_text("test")
            (root / ".env").write_text("excluded")
            target = root / "bundle.zip"
            native_ds.pack(root, target, "sf-secret-test", "ds-secret-test", password)
            with zipfile.ZipFile(target) as z:
                self.assertFalse(any(".env" in f for f in z.namelist()))
                raw = z.read("InkVoice/keys.enc")
                for word in [password, "sf-secret-test", "ds-secret-test"]:
                    self.assertNotIn(word.encode(), raw)
                self.assertRaises(InvalidToken, vault.unseal, raw, "incorrect")
                self.assertRaises(InvalidToken, vault.unseal, raw[:-3], password)
                self.assertEqual(vault.unseal(raw, password), ("sf-secret-test", "ds-secret-test"))

    def test_os_store(self):
        backend = Mock()
        backend.get_password.return_value = '["sf", "ds"]'
        with patch.object(vault, "_backend", return_value=backend):
            vault.save_keys("sf", "ds")
            self.assertEqual(vault.load_keys(), ("sf", "ds"))
            self.assertRaises(ValueError, vault.save_keys, "sf", "sf")

    def test_validation(self):
        with patch.object(vault.http.client, "HTTPSConnection") as cls:
            reply = cls.return_value.getresponse.return_value
            reply.status = 401
            self.assertIn("401", vault.validate_ds("test"))
            reply.status = 200
            reply.read.return_value = b'{"is_available":true}'
            self.assertIsNone(vault.validate_ds("test"))
            self.assertEqual(cls.call_args.args, ("api.deepseek.com",))
            reply.read.return_value = b'{"is_available":false}'
            self.assertTrue(vault.validate_ds("test"))


if __name__ == "__main__":
    unittest.main()
