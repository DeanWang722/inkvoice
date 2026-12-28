"""Linux evdev 快捷键：数据模型、校验、匹配与录入。

按键码与 Linux input-event-codes.h（KEY_*）一致，事件来源为
struct "llHHI" 中 kind == 1（EV_KEY）、code、value（1 按下 / 0 松开 / 2 重复）。
本模块不依赖 evdev 或其它第三方包。
"""

from __future__ import annotations

import json
from dataclasses import dataclass
from typing import Any, Optional

# 常用键码（Linux input-event-codes.h）
KEY_ESC = 1
KEY_1 = 2
KEY_0 = 11
KEY_BACKSPACE = 14
KEY_TAB = 15
KEY_Q = 16
KEY_P = 25
KEY_ENTER = 28
KEY_LEFTCTRL = 29
KEY_A = 30
KEY_L = 38
KEY_LEFTSHIFT = 42
KEY_Z = 44
KEY_M = 50
KEY_RIGHTSHIFT = 54
KEY_LEFTALT = 56
KEY_SPACE = 57
KEY_CAPSLOCK = 58
KEY_F1 = 59
KEY_F9 = 67
KEY_F10 = 68
KEY_NUMLOCK = 69
KEY_SCROLLLOCK = 70
KEY_F11 = 87
KEY_F12 = 88
KEY_RIGHTCTRL = 97
KEY_RIGHTALT = 100
KEY_HOME = 102
KEY_UP = 103
KEY_PAGEUP = 104
KEY_LEFT = 105
KEY_RIGHT = 106
KEY_END = 107
KEY_DOWN = 108
KEY_PAGEDOWN = 109
KEY_INSERT = 110
KEY_DELETE = 111
KEY_PAUSE = 119
KEY_LEFTMETA = 125
KEY_RIGHTMETA = 126
KEY_F13 = 183
KEY_F24 = 194

# 修饰键：区分左右 Ctrl / Shift / Alt / Super（Meta）
MODIFIER_CODES = frozenset({
    KEY_LEFTCTRL, KEY_RIGHTCTRL,
    KEY_LEFTSHIFT, KEY_RIGHTSHIFT,
    KEY_LEFTALT, KEY_RIGHTALT,
    KEY_LEFTMETA, KEY_RIGHTMETA,
})

MODIFIER_LABELS = {
    KEY_LEFTCTRL: "左 Ctrl",
    KEY_RIGHTCTRL: "右 Ctrl",
    KEY_LEFTSHIFT: "左 Shift",
    KEY_RIGHTSHIFT: "右 Shift",
    KEY_LEFTALT: "左 Alt",
    KEY_RIGHTALT: "右 Alt",
    KEY_LEFTMETA: "左 Super",
    KEY_RIGHTMETA: "右 Super",
}

# 标签排序：Ctrl、Alt、Shift、Super；同族左先右后
_MODIFIER_ORDER = {
    KEY_LEFTCTRL: 0, KEY_RIGHTCTRL: 1,
    KEY_LEFTALT: 2, KEY_RIGHTALT: 3,
    KEY_LEFTSHIFT: 4, KEY_RIGHTSHIFT: 5,
    KEY_LEFTMETA: 6, KEY_RIGHTMETA: 7,
}

FUNCTION_CODES = frozenset(
    list(range(KEY_F1, KEY_F10 + 1)) + [KEY_F11, KEY_F12]
    + list(range(KEY_F13, KEY_F24 + 1))
)

LETTER_CODES = frozenset(
    list(range(KEY_Q, KEY_P + 1))
    + list(range(KEY_A, KEY_L + 1))
    + list(range(KEY_Z, KEY_M + 1))
)

DIGIT_CODES = frozenset(range(KEY_1, KEY_0 + 1))

_KEY_NAMES = {
    KEY_ESC: "Esc",
    2: "1", 3: "2", 4: "3", 5: "4", 6: "5",
    7: "6", 8: "7", 9: "8", 10: "9", 11: "0",
    12: "-", 13: "=",
    KEY_BACKSPACE: "退格",
    KEY_TAB: "Tab",
    16: "Q", 17: "W", 18: "E", 19: "R", 20: "T",
    21: "Y", 22: "U", 23: "I", 24: "O", 25: "P",
    26: "[", 27: "]",
    KEY_ENTER: "回车",
    30: "A", 31: "S", 32: "D", 33: "F", 34: "G",
    35: "H", 36: "J", 37: "K", 38: "L",
    39: ";", 40: "'", 41: "`", 43: "\\",
    44: "Z", 45: "X", 46: "C", 47: "V", 48: "B",
    49: "N", 50: "M",
    51: ",", 52: ".", 53: "/",
    55: "小键盘*",
    KEY_SPACE: "空格",
    KEY_CAPSLOCK: "CapsLock",
    59: "F1", 60: "F2", 61: "F3", 62: "F4", 63: "F5",
    64: "F6", 65: "F7", 66: "F8", 67: "F9", 68: "F10",
    KEY_NUMLOCK: "NumLock",
    KEY_SCROLLLOCK: "ScrollLock",
    71: "小键盘7", 72: "小键盘8", 73: "小键盘9", 74: "小键盘-",
    75: "小键盘4", 76: "小键盘5", 77: "小键盘6", 78: "小键盘+",
    79: "小键盘1", 80: "小键盘2", 81: "小键盘3", 82: "小键盘0",
    83: "小键盘.",
    KEY_F11: "F11", KEY_F12: "F12",
    96: "小键盘回车", 98: "小键盘/", 99: "PrtSc",
    KEY_HOME: "Home", KEY_UP: "↑", KEY_PAGEUP: "PgUp",
    KEY_LEFT: "←", KEY_RIGHT: "→", KEY_END: "End",
    KEY_DOWN: "↓", KEY_PAGEDOWN: "PgDn",
    KEY_INSERT: "Insert", KEY_DELETE: "Delete",
    113: "静音", 114: "音量-", 115: "音量+", 116: "电源",
    117: "小键盘=", KEY_PAUSE: "Pause",
    127: "Compose", 139: "菜单", 248: "麦克风静音",
}
for _offset in range(12):
    _KEY_NAMES[KEY_F13 + _offset] = "F%d" % (13 + _offset)


def _is_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def key_name(code: int) -> str:
    """返回按键的中文可读名；未知键回退“键<码>”。"""
    if code in MODIFIER_LABELS:
        return MODIFIER_LABELS[code]
    if code in _KEY_NAMES:
        return _KEY_NAMES[code]
    return "键%d" % code


@dataclass(frozen=True, init=False)
class Hotkey:
    """快捷键：修饰键集合（区分左右）+ 可选主键码。

    单修饰键快捷键（如默认右 Ctrl）表示为 modifiers={97}, key=None；
    也兼容 modifiers 为空、key 为修饰键码的旧式写法。
    """

    modifiers: frozenset[int] = frozenset()
    key: Optional[int] = None

    def __init__(self, modifiers=frozenset(), key=None, *, code=None):
        if code is not None:
            if key is not None and key != code:
                raise ValueError("key 与 code 不一致")
            key = code
        mods = modifiers
        if mods is None:
            mods = ()
        if isinstance(mods, int) and not isinstance(mods, bool):
            mods = (mods,)
        try:
            normalized = frozenset(int(c) for c in mods)
        except (TypeError, ValueError) as exc:
            raise ValueError("无效的修饰键集合") from exc
        if key is not None:
            if not _is_int(key):
                raise ValueError("无效的主键码")
            key = int(key)
        object.__setattr__(self, "modifiers", normalized)
        object.__setattr__(self, "key", key)

    @property
    def code(self) -> Optional[int]:
        """主键码的别名属性。"""
        return self.key

    @property
    def codes(self) -> frozenset[int]:
        """该快捷键需要同时按下的全部键码。"""
        keys = set(self.modifiers)
        if self.key is not None:
            keys.add(self.key)
        return frozenset(keys)

    @classmethod
    def default(cls) -> "Hotkey":
        return cls(frozenset({KEY_RIGHTCTRL}), None)

    def to_json(self) -> dict[str, Any]:
        """返回可嵌入 settings.json 的 JSON 兼容字典。"""
        return {
            "modifiers": sorted(self.modifiers),
            "key": self.key,
        }

    @classmethod
    def from_json(cls, value: Any) -> "Hotkey":
        """从 JSON 兼容值构造；结构不合法时抛 ValueError。

        接受本类实例、dict（modifiers/key，兼容 mods/code 别名）、JSON 字符串、
        旧式整数键码（修饰键码归入 modifiers）。
        """
        if isinstance(value, cls):
            return value
        if isinstance(value, (bytes, bytearray)):
            value = value.decode("utf-8")
        if isinstance(value, str):
            text = value.strip()
            if not text:
                raise ValueError("空快捷键")
            try:
                value = json.loads(text)
            except ValueError:
                try:
                    value = int(text, 10)
                except ValueError:
                    legacy = {
                        "KEY_RIGHTCTRL": KEY_RIGHTCTRL,
                        "rightctrl": KEY_RIGHTCTRL,
                        "右Ctrl": KEY_RIGHTCTRL,
                        "右 Ctrl": KEY_RIGHTCTRL,
                    }
                    if text in legacy:
                        value = legacy[text]
                    else:
                        raise ValueError("无法解析快捷键") from None
        if _is_int(value):
            if value in MODIFIER_CODES:
                return cls(frozenset({int(value)}), None)
            if value > 0:
                return cls(frozenset(), int(value))
            raise ValueError("无效的主键码")
        if isinstance(value, dict):
            mods_raw = value.get("modifiers", value.get("mods", []))
            if mods_raw is None:
                mods_raw = []
            if _is_int(mods_raw):
                mods_raw = [mods_raw]
            if not isinstance(mods_raw, (list, tuple, set, frozenset)):
                raise ValueError("modifiers 必须是按键码列表")
            mods = []
            for code in mods_raw:
                if not _is_int(code) or code <= 0:
                    raise ValueError("无效的修饰键码")
                mods.append(int(code))
            if "key" in value:
                key = value.get("key")
            elif "code" in value:
                key = value.get("code")
            else:
                key = None
            if key is not None:
                if not _is_int(key) or key <= 0:
                    raise ValueError("无效的主键码")
                key = int(key)
            return cls(frozenset(mods), key)
        raise ValueError("无法解析快捷键")


DEFAULT_HOTKEY = Hotkey.default()


def default() -> Hotkey:
    """返回默认快捷键：右 Ctrl。"""
    return Hotkey.default()


def label(hotkey: Hotkey) -> str:
    """中文可读快捷键名，如“右 Ctrl”“左 Alt + F9”。"""
    if not isinstance(hotkey, Hotkey):
        hotkey = Hotkey.from_json(hotkey)
    mods = set(hotkey.modifiers)
    main = hotkey.key
    if main is not None and main in MODIFIER_CODES:
        mods.add(main)
        main = None
    ordered = sorted(mods, key=lambda code: (_MODIFIER_ORDER.get(code, 99), code))
    names = [
        MODIFIER_LABELS.get(code, _KEY_NAMES.get(code, "键%d" % code))
        for code in ordered
    ]
    if main is not None:
        names.append(key_name(main))
    return " + ".join(names) if names else "未设置"


def validate(hotkey: Any) -> Optional[str]:
    """校验快捷键；合法返回 None，不合法返回中文错误原因。"""
    if not isinstance(hotkey, Hotkey):
        try:
            hotkey = Hotkey.from_json(hotkey)
        except Exception:
            return "快捷键格式无效"
    for code in hotkey.modifiers:
        if not _is_int(code) or code <= 0:
            return "修饰键码无效"
        if code not in MODIFIER_CODES:
            return "modifiers 只能包含 Ctrl/Shift/Alt/Super 修饰键"
    mods = set(hotkey.modifiers)
    key = hotkey.key
    if key is not None:
        if not _is_int(key) or key <= 0:
            return "主键码无效"
        if key == KEY_ESC:
            return "Esc 保留用于取消，不能设为快捷键"
        if key in MODIFIER_CODES:
            others = mods - {key}
            if others:
                return "多个修饰键同按不能作为单独快捷键"
            return None
        if not mods:
            if key in LETTER_CODES:
                return "字母键需搭配 Ctrl/Alt/Shift，避免打字误触发"
            if key in DIGIT_CODES:
                return "数字键需搭配 Ctrl/Alt/Shift，避免打字误触发"
            if key == KEY_SPACE:
                return "空格键需搭配 Ctrl/Alt/Shift，避免误触发"
            if key not in FUNCTION_CODES:
                return "该键需搭配 Ctrl/Alt/Shift，或改用 F1–F24"
        return None
    if not mods:
        return "未设置快捷键"
    if len(mods) == 1:
        return None
    return "多个修饰键同按不能作为单独快捷键"


class Matcher:
    """匹配按键事件流：组合键全部按下为 press，任一组合键松开为 release。"""

    def __init__(self, hotkey: Any = None):
        if hotkey is None:
            hotkey = default()
        elif not isinstance(hotkey, Hotkey):
            hotkey = Hotkey.from_json(hotkey)
        self.hotkey = hotkey
        self._required = hotkey.codes
        self._pressed: set[int] = set()
        self._active = False

    @property
    def pressed(self) -> frozenset[int]:
        return frozenset(self._pressed)

    def reset(self) -> None:
        self._pressed.clear()
        self._active = False

    def feed(self, code: int, value: int) -> Optional[str]:
        if value == 2:
            return None
        if code == KEY_ESC and value == 1:
            return "esc"
        if value == 1:
            self._pressed.add(code)
            if (not self._active and self._required
                    and self._required <= self._pressed):
                self._active = True
                return "press"
            return None
        if value == 0:
            self._pressed.discard(code)
            if self._active and code in self._required:
                self._active = False
                return "release"
            return None
        return None


class Capture:
    """快捷键录入状态机：按 Esc 取消；所有键松开时产出 Hotkey 或错误原因。"""

    def __init__(self):
        self._held: set[int] = set()
        self._seen: set[int] = set()

    def reset(self) -> None:
        self._held.clear()
        self._seen.clear()

    def feed(self, code: int, value: int) -> Any:
        if value == 2:
            return None
        if value not in (0, 1):
            return None
        if code == KEY_ESC and value == 1:
            self.reset()
            return "cancelled"
        if value == 1:
            self._held.add(code)
            self._seen.add(code)
            return None
        # value == 0
        self._held.discard(code)
        if self._held or not self._seen:
            return None
        seen = set(self._seen)
        self.reset()
        mods = frozenset(code for code in seen if code in MODIFIER_CODES)
        mains = [code for code in seen if code not in MODIFIER_CODES]
        if len(mains) > 1:
            return "一次只能按一个主键"
        main = mains[0] if mains else None
        hotkey = Hotkey(mods, main)
        reason = validate(hotkey)
        if reason is not None:
            return reason
        return hotkey
