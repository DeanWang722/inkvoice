"""Portable credentials: encrypted transport, native OS credential store at rest."""
import base64
import http.client
import json
import os
from contextlib import closing
from pathlib import Path

from cryptography.fernet import Fernet
from cryptography.hazmat.primitives.kdf.scrypt import Scrypt

SERVICE = "InkVoice.Portable"
PAYLOAD = Path(__file__).resolve().with_name("keys.enc")


def _box(password, salt):
    kdf = Scrypt(salt=salt, length=32, n=2**15, r=8, p=1)
    return Fernet(base64.urlsafe_b64encode(kdf.derive(password.encode())))


def seal(sf, ds, password):
    if not sf or len(password) < 16:
        raise ValueError("missing credentials")
    salt = os.urandom(16)
    return salt + _box(password, salt).encrypt(json.dumps([sf, ds]).encode())


def unseal(blob, password):
    sf, ds = json.loads(_box(password.strip(), blob[:16]).decrypt(blob[16:]))
    if not isinstance(sf, str) or not sf or (ds is not None and not isinstance(ds, str)):
        raise ValueError("invalid credentials")
    return sf, ds or None


def _backend():
    import keyring
    backend = keyring.get_keyring()
    if type(backend).__module__ == "keyring.backends.chainer":
        backend = backend.backends[0]
    if type(backend).__module__ not in {
        "keyring.backends.Windows", "keyring.backends.macOS", "keyring.backends.SecretService",
        "keyring.backends.kwallet", "keyring.backends.libsecret",
    }:
        raise RuntimeError("No supported OS credential store")
    return backend


def load_keys():
    raw = _backend().get_password(SERVICE, "speech")
    if not raw:
        return None, None
    sf, ds = json.loads(raw)
    return sf, ds or None


def save_keys(sf, ds):
    if not sf or sf == ds:
        raise ValueError("invalid keys")
    _backend().set_password(SERVICE, "speech", json.dumps([sf, ds or None]))
    if load_keys() != (sf, ds or None):
        raise RuntimeError("keyring verification failed")


def validate_ds(key):
    if not key or not key.isascii() or not key.isprintable() or " " in key or "*" in key:
        return "请填写完整的 DeepSeek API Key。"
    try:
        with closing(http.client.HTTPSConnection("api.deepseek.com", timeout=8)) as c:
            c.request("GET", "/user/balance", headers={"Authorization": "Bearer " + key})
            response = c.getresponse()
            if response.status != 200:
                return f"DeepSeek 验证失败（HTTP {response.status}）。"
            if json.loads(response.read()).get("is_available") is not True:
                return "DeepSeek 账户当前没有可用余额。"
    except (OSError, http.client.HTTPException, ValueError, AttributeError):
        return "无法确认 DeepSeek 账户，请检查网络。"
    return None
