"""墨流听写本机设置 JSON 存储。

路径：~/.config/inkvoice/settings.json
目录 700、文件 600，原子写（同目录临时文件 + os.replace）。
损坏、缺失或字段非法时回落默认值，不向调用方抛异常。
"""

from __future__ import annotations

import json
import math
import os
import tempfile
from pathlib import Path
from typing import Any

import hotkey

APP_DIR = "inkvoice"
FILE_NAME = "settings.json"
DEFAULT_THEME = "light"
THEMES = ("light", "dark")
# 识别平台全集（主/备1/备2 的取值范围），默认顺序即默认主备顺序。
# 与 usage.PROVIDERS 保持一致。
PROVIDERS = ("siliconflow", "bailian", "deepseek")


def settings_path() -> Path:
    """当前 HOME 下的设置文件路径（每次调用实时解析，便于测试覆盖 HOME）。"""
    return Path.home() / ".config" / APP_DIR / FILE_NAME


def path() -> Path:
    return settings_path()


def _defaults() -> dict[str, Any]:
    return {
        "hotkey": hotkey.default().to_json(),
        "hud_pos": None,
        "theme": DEFAULT_THEME,
        "ink_mode": "auto",
        "provider_order": list(PROVIDERS),
    }


def _normalize_provider_order(value: Any) -> list[str]:
    """主/备1/备2 平台顺序：过滤未知项并按首次出现顺序去重。

    旧配置沿用默认顺序，显式列表损坏时只保留默认主平台。
    """
    if not isinstance(value, (list, tuple)):
        return list(PROVIDERS)
    result: list[str] = []
    for item in value:
        if isinstance(item, str) and item in PROVIDERS and item not in result:
            result.append(item)
    return result or ["siliconflow"]


def _normalize_hud_pos(value: Any) -> Any:
    if value is None:
        return None
    if not isinstance(value, (list, tuple)) or len(value) != 2:
        return None
    result = []
    for item in value:
        if isinstance(item, bool) or not isinstance(item, (int, float)):
            return None
        if isinstance(item, float) and not math.isfinite(item):
            return None
        result.append(item)
    return result


def _normalize_hotkey(value: Any) -> dict[str, Any]:
    try:
        hk = hotkey.Hotkey.from_json(value)
    except Exception:
        return hotkey.default().to_json()
    if hotkey.validate(hk) is not None:
        return hotkey.default().to_json()
    return hk.to_json()


def _normalize(data: Any) -> dict[str, Any]:
    result = _defaults()
    if not isinstance(data, dict):
        return result
    if "hotkey" in data:
        result["hotkey"] = _normalize_hotkey(data.get("hotkey"))
    if "hud_pos" in data:
        result["hud_pos"] = _normalize_hud_pos(data.get("hud_pos"))
    theme = data.get("theme", DEFAULT_THEME)
    result["theme"] = theme if theme in THEMES else DEFAULT_THEME
    if data.get("ink_mode") in ("auto", "light", "dark"):
        result["ink_mode"] = data["ink_mode"]
    if "provider_order" in data:
        result["provider_order"] = _normalize_provider_order(data["provider_order"])
    return result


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


def load() -> dict[str, Any]:
    """读取设置；文件缺失、损坏或字段非法时安全回落默认值。"""
    try:
        target = settings_path()
        with open(target, "r", encoding="utf-8") as stream:
            raw = json.load(stream)
        return _normalize(raw)
    except Exception:
        return _defaults()


def save(data: dict[str, Any]) -> None:
    """规范化并原子写入设置 JSON（目录 700 / 文件 600）。"""
    normalized = _normalize(data)
    _write_json(settings_path(), normalized)


def update(**changes: Any) -> dict[str, Any]:
    """加载、覆盖给定字段、保存并返回更新后的完整设置。"""
    merged = load()
    merged.update(changes)
    normalized = _normalize(merged)
    _write_json(settings_path(), normalized)
    return normalized
