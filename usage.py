"""本机今日 API 用量统计（按本地自然日重置，按平台与密钥摘要分桶）。

路径：~/.local/share/inkvoice/usage.json
目录 700、文件 600，原子写。只保存密钥 SHA-256 十六进制摘要前 12 位，
绝不保存密钥明文、音频或识别文本。所有入口线程安全且对损坏文件安全回落。
"""

from __future__ import annotations

import hashlib
import json
import math
import os
import tempfile
import threading
from datetime import date
from pathlib import Path
from typing import Any

APP_DIR = "inkvoice"
FILE_NAME = "usage.json"
# 今日用量统计的平台全集与展示顺序；与 config.PROVIDERS 保持一致。
# 旧版文件只含 siliconflow/deepseek 时按白名单自然兼容；bailian 有记录后才出现。
PROVIDERS = ("siliconflow", "bailian", "deepseek")

_LOCK = threading.RLock()


def usage_path() -> Path:
    """当前 HOME 下的用量文件路径（每次调用实时解析）。"""
    return Path.home() / ".local" / "share" / APP_DIR / FILE_NAME


def path() -> Path:
    return usage_path()


def _today_key() -> str:
    return date.today().isoformat()


def _is_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _is_digest(value: Any) -> bool:
    return (isinstance(value, str) and len(value) == 12
            and all(ch in "0123456789abcdef" for ch in value))


def _new_state(day: str | None = None) -> dict[str, Any]:
    return {
        "version": 1,
        "date": _today_key() if day is None else day,
        "buckets": {},
        "last": {},
    }


def _load_state(target: Path) -> dict[str, Any]:
    day = _today_key()
    fresh = _new_state(day)
    try:
        with open(target, "r", encoding="utf-8") as stream:
            raw = json.load(stream)
    except Exception:
        return fresh
    if not isinstance(raw, dict) or raw.get("date") != day:
        return fresh
    buckets: dict[str, dict[str, dict[str, int]]] = {}
    raw_buckets = raw.get("buckets")
    if isinstance(raw_buckets, dict):
        for provider in PROVIDERS:
            provider_raw = raw_buckets.get(provider)
            if not isinstance(provider_raw, dict):
                continue
            provider_buckets: dict[str, dict[str, int]] = {}
            for digest, bucket in provider_raw.items():
                if not _is_digest(digest) or not isinstance(bucket, dict):
                    continue
                requests = bucket.get("requests", 0)
                seconds = bucket.get("seconds", 0)
                if not _is_int(requests) or requests < 0:
                    continue
                if not _is_int(seconds) or seconds < 0:
                    continue
                provider_buckets[digest] = {
                    "requests": requests,
                    "seconds": seconds,
                }
            if provider_buckets:
                buckets[provider] = provider_buckets
    last: dict[str, str] = {}
    raw_last = raw.get("last")
    if isinstance(raw_last, dict):
        for provider in PROVIDERS:
            digest = raw_last.get(provider)
            if isinstance(digest, str) and digest in buckets.get(provider, {}):
                last[provider] = digest
    return {
        "version": 1,
        "date": day,
        "buckets": buckets,
        "last": last,
    }


def _write_json(target: Path, data: dict[str, Any]) -> None:
    parent = target.parent
    parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    try:
        os.chmod(parent, 0o700)
    except OSError:
        pass
    payload = (json.dumps(data, ensure_ascii=False, indent=2, sort_keys=True)
               + "\n").encode("utf-8")
    fd, temporary = tempfile.mkstemp(
        prefix="." + target.name + ".", suffix=".tmp", dir=str(parent)
    )
    try:
        os.fchmod(fd, 0o600)
        with os.fdopen(fd, "wb") as stream:
            fd = -1
            stream.write(payload)
            stream.flush()
            os.fsync(stream.fileno())
        os.chmod(temporary, 0o600)
        os.replace(temporary, str(target))
        try:
            os.chmod(target, 0o600)
        except OSError:
            pass
    except BaseException:
        if fd >= 0:
            try:
                os.close(fd)
            except OSError:
                pass
        try:
            os.unlink(temporary)
        except OSError:
            pass
        raise


def _ceil_seconds(value: Any) -> int:
    try:
        seconds = float(value)
    except (TypeError, ValueError, OverflowError):
        return 0
    if not math.isfinite(seconds) or seconds <= 0:
        return 0
    return int(math.ceil(seconds))


def _digest(key: str) -> str:
    return hashlib.sha256(key.encode("utf-8")).hexdigest()[:12]


def record(provider: str, key: str, audio_seconds: float) -> None:
    """记录一次实际派发：请求数 +1，音频秒数向上取整后累加。"""
    if provider not in PROVIDERS:
        return
    if not isinstance(key, str) or not key:
        return
    seconds = _ceil_seconds(audio_seconds)
    digest = _digest(key)
    with _LOCK:
        try:
            target = usage_path()
            state = _load_state(target)
            provider_buckets = state["buckets"].setdefault(provider, {})
            bucket = provider_buckets.setdefault(
                digest, {"requests": 0, "seconds": 0}
            )
            bucket["requests"] += 1
            bucket["seconds"] += seconds
            state["last"][provider] = digest
            try:
                _write_json(target, state)
            except Exception:
                pass
        except Exception:
            pass


def today() -> dict[str, dict[str, Any]]:
    """返回今日各平台最近使用密钥的用量（无记录时返回空字典）。"""
    with _LOCK:
        try:
            state = _load_state(usage_path())
            result: dict[str, dict[str, Any]] = {}
            for provider in PROVIDERS:
                digest = state["last"].get(provider)
                if not digest:
                    continue
                bucket = state["buckets"].get(provider, {}).get(digest)
                if bucket is None:
                    continue
                result[provider] = {
                    "requests": bucket["requests"],
                    "seconds": bucket["seconds"],
                    "key": digest,
                }
            return result
        except Exception:
            return {}
