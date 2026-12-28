#!/usr/bin/python3
"""Right Ctrl dictation for the local X11 desktop."""
import ctypes as C
import fcntl
import glob
import os
import re
import struct
import subprocess
import sys
import threading
from concurrent.futures import Future, TimeoutError as ProbeTimeout
import routing
import config
import hotkey
import usage
from ink_hud import InkHud
from linux_ui import Dashboard, position
from telemetry import Interaction, Trace
import time
from contextlib import closing
from pathlib import Path

import gi
gi.require_version("Gtk", "3.0")
gi.require_version("Gdk", "3.0")
gi.require_version("GdkX11", "3.0")
gi.require_version("Secret", "1")
from gi.repository import Gdk, GdkX11, GLib, Gtk, Secret
from audio import Recorder, has_speech
from asr import ASRAPIError, ASRConnectionError, Client

SCHEMA = Secret.Schema.new("org.local.InkVoice", Secret.SchemaFlags.NONE,
                           {"service": Secret.SchemaAttributeType.STRING})
ATTR = {"service": "api.siliconflow.cn"}
OLD = "openwhispr-rctrl-ptt.service"
NEW = "inkvoice.service"
SOURCE_FILE = Path.home() / ".config/inkvoice/source"
DS_ATTR = {"service": "api.deepseek.com"}
BL_ATTR = {"service": "dashscope.aliyuncs.com"}
ZW = "\u00ad\u180e\u200b\u200c\u200d\u2060\ufeff"  # 常见零宽/不可见字符（含 BOM）
QUOTES = {'"': '"', "'": "'", "`": "`", "“": "”", "‘": "’", "「": "」", "『": "』"}
MASKS = "*＊•●○✱✳…"
RECORD_CAP = 300    # 单次录音硬上限(秒): 到点 Recorder 自停, 仅松键后提交
WATCHDOG_MS = 500   # 丢键恢复轮询周期(毫秒), 对齐 Windows 版兜底轮询
KEY_MAX = 0x2FF     # linux input-event-codes.h 的 KEY_MAX
_KEY_STATE_BYTES = KEY_MAX // 8 + 1              # EVIOCGKEY 位图共 96 字节
# EVIOCGKEY(len) = _IOC(_IOC_READ, 'E', 0x18, len): 读 evdev 设备当前按键位图
_EVIOCGKEY = (2 << 30) | (_KEY_STATE_BYTES << 16) | (0x45 << 8) | 0x18


def _peel(text):
    """反复去除两侧空白、零宽符与成对包裹引号。"""
    while True:
        stripped = text.strip().strip(ZW)
        if stripped != text:
            text = stripped
        elif len(text) >= 2 and text[0] in QUOTES and text[-1] == QUOTES[text[0]]:
            text = text[1:-1]
        else:
            return text


def clean_key(value):
    """规范化输入: 去两侧空白/零宽符/成对引号及可选 "Bearer " 前缀。"""
    text = _peel(value)
    if text[:7].lower() == "bearer ":
        text = _peel(text[7:])
    elif text.lower() == "bearer":
        text = ""
    return text


def key_problem(key):
    """本地格式检查: 通过返回 None, 否则返回脱敏的具体拒绝原因。

    Key 不要求 sk- 前缀; 拒绝空值、掩码形式、内部空白、控制/零宽字符与
    非 ASCII 字符（官方接口 HTTP 头与 asr.Client 均要求 ASCII 可打印）。
    """
    if not key:
        return "Key 为空，请粘贴后再试。"
    if any(c in MASKS for c in key) or "..." in key:
        return "这是掩码 Key，请展开或重新复制完整 Key。"
    if any(c.isspace() for c in key):
        return "Key 中间含空白字符，请检查是否复制完整。"
    if any(ord(c) < 32 or ord(c) == 127 or c in ZW for c in key):
        return "Key 含控制或零宽字符，请重新复制粘贴。"
    if not key.isascii():
        return "Key 含非 ASCII 字符，请确认复制的是完整 API Key。"
    return None


def select_source():
    result = subprocess.run([
        "zenity", "--list", "--radiolist", "--title=墨流听写 · 麦克风",
        "--text=选择录音设备。断开时不会自动切换到其他麦克风。",
        "--column=选择", "--column=设备", "--column=说明", "--print-column=2",
        "--width=520", "--height=280", "TRUE", "VibeRemote", "远程麦克风，自动跟随重连",
        "FALSE", "ALC891", "这台电脑的模拟麦克风"
    ], stdout=subprocess.PIPE, text=True)
    choice = result.stdout.strip()
    if result.returncode == 0 and choice in ("ALC891", "VibeRemote"):
        SOURCE_FILE.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
        SOURCE_FILE.write_text(choice)
        notify("已选择 " + choice + "，下次按键时生效。")


def notify(msg):
    subprocess.Popen(["notify-send", "-a", "墨流听写", "-t", "3500", "墨流听写", msg])


def system(*args):
    subprocess.run(["systemctl", "--user", *args], check=True)


def key_state(fd):
    """EVIOCGKEY 读取 evdev 设备当前物理按键位图(bytearray); 失败返回 None。"""
    state = bytearray(_KEY_STATE_BYTES)
    try:
        fcntl.ioctl(fd, _EVIOCGKEY, state, True)
    except OSError:
        return None
    return state


def key_down(state, code):
    """按键位图中 code 是否仍物理按下。"""
    return bool(state[code >> 3] & (1 << (code & 7)))


def _silence_wav(seconds=1, rate=16000):
    """构造不落盘的 N 秒 16kHz 16-bit 单声道静音 WAV 字节。"""
    data = b"\x00\x00" * int(rate * seconds)
    head = struct.pack("<4sI4s4sI2H2I2H4sI", b"RIFF", 36 + len(data), b"WAVE",
                       b"fmt ", 16, 1, 1, rate, rate * 2, 2, 16, b"data", len(data))
    return head + data


def _api_failure(exc):
    """ASRAPIError -> 脱敏失败提示: 只显示 HTTP 状态与数字业务码。

    服务端返回的原文一律不回显; 401 额外提示核对国内站 Key。
    """
    text = str(exc)
    status = re.search(r"HTTP (\d+)", text)
    code = re.search(r'"code"\s*:\s*"?(\d+)"?', text)
    parts = ["HTTP " + status.group(1)] if status else []
    if code:
        parts.append("业务码 " + code.group(1))
    if not parts:
        return "硅基流动返回异常响应，请稍后重试。"
    message = "验证失败：" + "，".join(parts) + "。"
    if status and status.group(1) == "401":
        message += "请核对是否为国内站 siliconflow.cn 的 Key（国际站 Key 不通用）。"
    return message


def activate(value):
    """校验并激活 API Key: 清洗输入 -> 本地检查 -> 静音转写在线验证 -> 密钥环保存 -> 回读确认 -> 切换服务。

    返回 (ok, message); message 一律脱敏, 绝不回显 Key 本身。
    输入不要求 sk- 前缀; 两侧空白/零宽符/成对引号与可选 "Bearer " 前缀
    会被去除, 空/掩码/内部空白/控制字符将被拒绝并给出具体原因。
    在线验证复用 asr.Client 上传 1 秒内存静音 WAV 实测转写, 空文本视为
    成功; 与正常听写同一接口, 可能产生计费。失败只显示 HTTP 状态与数字
    业务码, 401 提示核对国内站 Key。
    """
    key = clean_key(value)
    problem = key_problem(key)
    if problem:
        return False, problem
    try:
        with closing(Client(key, timeout=20)) as client:
            client.transcribe(_silence_wav())  # 转写成功即验证通过; 空文本也算成功
    except ASRAPIError as exc:
        return False, _api_failure(exc)
    except ASRConnectionError:
        return False, "无法连接硅基流动，请检查网络后重试。"
    try:
        stored = Secret.password_store_sync(SCHEMA, ATTR, Secret.COLLECTION_DEFAULT,
                                            "墨流听写 · SiliconFlow", key, None)
    except GLib.Error:
        stored = False
    if not stored:
        return False, "密钥环保存失败，请稍后重试。"
    try:
        confirmed = Secret.password_lookup_sync(SCHEMA, ATTR, None) == key
    except GLib.Error:
        confirmed = False
    if not confirmed:
        return False, "密钥环回读不一致，未切换，请重试。"
    try:
        system("enable", NEW)
        system("restart", NEW)
        system("disable", "--now", OLD)
    except subprocess.CalledProcessError:
        restore()
        return False, "切换服务失败，已恢复 OpenWhispr，可重试。"
    return True, "已启用：按住右 Ctrl 说话，松开输入；Esc 取消。"


def configure():
    """GTK3 设置弹窗: 输入隐藏; 验证前明示可能计费; 失败保留输入并显示脱敏原因, 循环直至成功或取消。"""
    dialog = Gtk.Dialog(title="墨流听写设置", modal=True)
    dialog.set_default_size(480, -1)
    dialog.add_buttons("暂不切换", Gtk.ResponseType.CANCEL,
                       "验证并启用", Gtk.ResponseType.OK)
    dialog.set_default_response(Gtk.ResponseType.OK)
    info = Gtk.Label(label="请输入硅基流动 API Key。验证成功后保存到系统密钥环，"
                           "并接管右 Ctrl 听写。\n\n点击“验证并启用”将上传 1 秒静音录音实测转写，"
                           "与正常听写走同一接口，可能产生计费。\n\n松开后按面板的主备顺序发送录音。"
                           "右键应用图标可恢复 OpenWhispr。")
    info.set_line_wrap(True)
    info.set_xalign(0)
    entry = Gtk.Entry()
    entry.set_visibility(False)
    entry.set_placeholder_text("粘贴完整 API Key（可带引号或 Bearer 前缀）")
    entry.set_width_chars(40)
    entry.set_activates_default(True)
    reason = Gtk.Label()
    reason.set_line_wrap(True)
    reason.set_xalign(0)
    box = dialog.get_content_area()
    box.set_border_width(14)
    box.set_spacing(10)
    box.add(info)
    box.add(entry)
    box.add(reason)
    dialog.show_all()
    entry.grab_focus()
    while dialog.run() == Gtk.ResponseType.OK:
        ok, message = activate(entry.get_text())
        if ok:
            notify(message)
            break
        reason.set_text(message)  # 只显示脱敏原因; 输入框内容保留不清空
        entry.grab_focus()
    dialog.destroy()


def restore():
    system("disable", "--now", NEW)
    system("enable", "--now", OLD)
    notify("已恢复 OpenWhispr 右 Ctrl 快捷键。")


def microphone():
    rows = subprocess.check_output(["pactl", "list", "short", "sources"], timeout=2, text=True)
    names = [line.split("\t")[1] for line in rows.splitlines() if "\t" in line]
    if SOURCE_FILE.exists() and SOURCE_FILE.read_text().strip() == "ALC891":
        sources = [s for s in names if s == "alsa_input.pci-0000_00_1f.3.analog-stereo"]
    else:
        sources = [s for s in names if s.startswith("VibeRemote_Mic") and not s.endswith(".monitor")]
    if len(sources) != 1:
        raise RuntimeError("VibeRemote")
    return sources[0]


def active():
    window = Gdk.Screen.get_default().get_active_window()
    return window.get_xid() if window else None


def unlocked():
    try:
        return subprocess.check_output([
            "gdbus", "call", "--session", "--dest", "org.gnome.ScreenSaver",
            "--object-path", "/org/gnome/ScreenSaver", "--method", "org.gnome.ScreenSaver.GetActive"
        ], timeout=1).strip() == b"(false,)"
    except (OSError, subprocess.SubprocessError):
        return False


def paste(text, target):
    cb = Gtk.Clipboard.get(Gdk.SELECTION_CLIPBOARD)
    old = cb.wait_for_text()
    cb.set_text(text, -1)
    if not target or target != active():
        notify("窗口已切换，文字已复制，请手动粘贴。")
        return "copied"
    x = C.CDLL("libX11.so.6")
    xt = C.CDLL("libXtst.so.6")
    x.XOpenDisplay.restype = C.c_void_p
    display = C.c_void_p(x.XOpenDisplay(None))
    if not display:
        notify("文字已复制，请手动粘贴。")
        return "copied"
    try:
        name = subprocess.run(["xprop", "-id", str(target), "WM_CLASS"],
                              stdout=subprocess.PIPE, text=True).stdout
        state = C.create_string_buffer(32)
        x.XQueryKeymap(display, state)
        if active() != target or any(state.raw):
            notify("检测到按键或窗口切换，请手动粘贴。")
            return "copied"
        terminal = any(s in name.lower() for s in ("terminal", "终端", "konsole", "kitty"))
        keys = [0xffe3] + ([0xffe1] if terminal else []) + [ord("v")]
        for down, order in ((1, keys), (0, reversed(keys))):
            for key in order:
                xt.XTestFakeKeyEvent(display, x.XKeysymToKeycode(display, key), down, 0)
        x.XSync(display, 0)
    finally:
        x.XCloseDisplay(display)
    if old is not None:
        def restore_text():
            if cb.wait_for_text() == text:
                cb.set_text(old, -1)
            return False
        GLib.timeout_add(1200, restore_text)


def provider_keys(sf, order):
    keys = {"siliconflow": sf}
    for name, attr in (("bailian", BL_ATTR), ("deepseek", DS_ATTR)):
        if name in order:
            try:
                keys[name] = Secret.password_lookup_sync(SCHEMA, attr, None)
            except GLib.Error:
                keys[name] = None
    return keys


def transcribe_ordered(log, keys, order, wav, limited, sent):
    enabled = tuple(name for name in order if keys.get(name))
    if not enabled:
        log.summary["error"] = "http"
        raise ValueError("No configured provider in selection")
    if limited and enabled[0] == "siliconflow" and len(enabled) > 1:
        enabled = enabled[1:]

    def dispatched(provider):
        if log.cancelled:
            raise InterruptedError("cancelled")
        log.trace.event("route", provider=provider, status="started")
        usage.record(provider, keys[provider], (len(wav) - 44) / 32000)

    def request(sf, ds, audio, _limited):
        return routing.transcribe(sf, ds, audio, False, order=enabled,
                                  bailian_key=keys.get("bailian"), on_send=dispatched)

    return log.transcribe(request, keys.get("siliconflow"), keys.get("deepseek"),
                          wav, limited, sent, primary=enabled[0])


class Dictation:
    def __init__(self, key):
        self.key = key
        self.inputs = {}
        self.current = None
        self.busy = False
        self.generation = 0
        settings = config.load()
        self.shortcut = hotkey.Hotkey.from_json(settings["hotkey"])
        self.matchers = {}
        self.capturing = False
        self.hud = InkHud(lambda: self.rec.level, position)
        self.hud.set_theme(settings["theme"])
        self.hud.set_theme(settings.get("ink_mode", "auto"))
        self.scan()
        GLib.timeout_add_seconds(3, self.scan)
        GLib.timeout_add(WATCHDOG_MS, self.watchdog)

    def scan(self):
        paths = {os.path.realpath(p) for p in glob.glob("/dev/input/by-*/*event-kbd")}
        for path in paths - set(self.inputs.values()):
            try:
                fd = os.open(path, os.O_RDONLY | os.O_NONBLOCK)
            except OSError:
                continue
            self.inputs[fd] = path
            GLib.io_add_watch(fd, GLib.PRIORITY_DEFAULT, GLib.IO_IN | GLib.IO_HUP | GLib.IO_ERR, self.event)
        return True

    def event(self, fd, condition):
        try:
            data = os.read(fd, struct.calcsize("llHHI") * 32)
        except BlockingIOError:
            return True
        except OSError:
            data = b""
        if not data:
            if self.current == fd:
                self.cancel()
            self.inputs.pop(fd)
            self.matchers.pop(fd, None)
            os.close(fd)
            return False
        for _, _, kind, code, value in struct.iter_unpack("llHHI", data):
            if kind != 1 or self.capturing:
                continue
            if fd not in self.matchers:
                self.matchers[fd] = hotkey.Matcher(self.shortcut)
            action = self.matchers[fd].feed(code, value)
            if action == "esc" and (self.busy or self.current is not None):
                self.cancel()
            elif action == "press" and not self.busy and self.current is None:
                self.begin(fd)
            elif action == "release" and self.current == fd:
                self.finish()
        return True

    def watchdog(self):
        """500ms 轮询兜底(对齐 Windows 版 OnPollTick): 漏收松键时按设备
        物理键位收尾会话并复位匹配器, 避免录音悬死或下次按下被当作
        自动重复吞掉(推送键“假死”)。
        """
        try:
            for fd, matcher in list(self.matchers.items()):
                held = matcher.pressed & matcher.hotkey.codes
                if not held:
                    continue
                state = key_state(fd)
                if state is None or all(key_down(state, code) for code in held):
                    continue
                matcher.reset()
                if self.current == fd:
                    self.finish()
        except Exception:
            pass
        return True

    def begin(self, fd):
        if not unlocked():
            return
        previous = getattr(self, "log", None)
        self.log = Interaction()
        self.target = active()
        self.generation += 1
        try:
            os.environ["PULSE_SOURCE"] = microphone()
            self.rec = Recorder(max_seconds=RECORD_CAP)
        except Exception:
            self.log.finish("failure", "microphone")
            notify("麦克风不可用，请检查连接或右键墨流听写设置选择麦克风。")
            return
        self.current = fd
        self.start = time.monotonic()
        self.check = Future()
        delay = self.log.delay(previous, .22)
        self.order = tuple(config.load()["provider_order"])
        self.check_timer = threading.Timer(delay, self.check_limit, args=(self.check, self.log, self.order))
        self.check_timer.daemon = True
        self.check_timer.start()
        self.hud.recording()
        # 300 秒硬上限由 Recorder 自停并保住已录数据; 本计时器晚 1 秒只作
        # 提醒, 会话不取消, 直到松键才提交。
        self.timer = GLib.timeout_add_seconds(RECORD_CAP + 1, self.expire)

    def check_limit(self, check, log, order):
        keys = provider_keys(self.key, order)
        try:
            enabled = [name for name in order if keys.get(name)]
            probe = len(enabled) > 1 and enabled[0] == "siliconflow"
            limited = probe and log.probe(routing.probe, self.key, _silence_wav(seconds=.25))
            if not probe:
                log.trace.event("probe", status="skipped")
        except Exception:
            log.trace.event("probe", status="failure")
            limited = False
        check.set_result((keys, limited))

    def expire(self):
        """录音到 300 秒硬上限(对齐 Windows 版): Recorder 已自动停采并保
        住已录数据, 会话不取消, 等松键后才提交; 此处仅提示用户。"""
        self.timer = None
        if self.current is None:
            return False
        if self.rec.timed_out:
            notify("已达五分钟录音上限，已停止录音，松开按键后提交。")
        elif not self.rec.is_recording:
            notify("录音已停止，松开按键后将提交已录部分。")
        return False

    def cancel(self):
        self.generation += 1
        if self.busy:
            # Esc 丢弃等待识别的本条: 立即隐藏浮窗并开放重录(对齐 Windows
            # 版 _pending 丢弃); 在途请求不中止不重发, generation 已递增,
            # 旧回调收尾时只记 cancelled, 不再触碰新会话的浮窗、状态或日志。
            self.log.cancelled = True
            self.busy = False
            self.hud.cancel()
            return
        if self.current is not None:
            self.log.finish("cancelled")
            self.check_timer.cancel()
            if self.timer:
                GLib.source_remove(self.timer)
                self.timer = None
            self.rec.cancel()
            self.current = None
        self.hud.hide()

    def finish(self):
        stop = time.monotonic()
        self.log.released(stop, self.start)
        if stop - self.start < 0.22:
            self.cancel()
            return
        if self.timer:
            GLib.source_remove(self.timer)
            self.timer = None
        # 会话快照: 旧收尾线程(含 Esc 丢弃后仍在途的回调)只触碰自己的录音
        # 器/日志/探测 Future/平台顺序/目标窗口, 与后续新会话彻底隔离。
        session = (self.rec, self.log, self.check, self.order, self.target)
        self.current = None
        self.busy = True
        self.hud.transcribing()
        threading.Thread(target=self.convert, args=(stop, self.generation, session), daemon=True).start()

    def convert(self, stop, generation, session):
        rec, log, check, order, target = session
        text = ""
        silent = False
        try:
            wav = rec.stop()
            sent = time.monotonic()
            if generation == self.generation and len(wav) > 44 and unlocked():
                if not has_speech(wav):
                    # 本地静音拦截(对齐 Windows 版 Microphone.HasSpeech 门):
                    # 整段静音/弱噪/单击不上传识别、不计 API 用量, 只散墨淡出。
                    silent = True
                    log.finish("silence")
                    print("silence_filtered", flush=True)
                else:
                    try:
                        keys, limited = check.result(timeout=.45)
                    except ProbeTimeout:
                        log.trace.event("route", status="timeout", wait_ms=round((time.monotonic()-sent)*1000))
                        keys = provider_keys(self.key, order)
                        limited = False
                    if generation == self.generation and unlocked():
                        text, provider = transcribe_ordered(log, keys, order, wav, limited, sent)
                        text = text.strip()
                        print("provider", provider, flush=True)
            print(f"audio_ms={(sent-stop)*1000:.0f} api_ms={(time.monotonic()-sent)*1000:.0f}", flush=True)
        except Exception as exc:
            log.summary.setdefault("error", "record")
            print("dictation_error", type(exc).__name__, flush=True)
        if silent:
            GLib.idle_add(self.quiet, generation)
        else:
            GLib.idle_add(self.done, generation, text, stop, session)

    def quiet(self, generation):
        """静音拦截收尾: 只散墨淡出(无文字无提示); 非本代际则不动新会话。"""
        if generation == self.generation and self.busy:
            self.busy = False
            self.hud.success()
        return False

    def done(self, generation, text, stop, session):
        log, target = session[1], session[4]
        if generation != self.generation:
            # Esc 丢弃后的旧回调: 只收自己的日志, 不碰新会话的浮窗与状态。
            log.finish("cancelled")
            return False
        self.busy = False
        if not unlocked():
            self.hud.cancel()
            log.finish("cancelled")
            return False
        if text:
            if log.deliver(paste, text, target) == "failure":
                self.hud.cancel()
                notify("自动输入失败，请检查剪贴板。")
            else:
                self.hud.success()
            print(f"release_to_paste_ms={(time.monotonic()-stop)*1000:.0f}", flush=True)
        else:
            self.hud.cancel()
            log.finish("failure", log.summary.get("error", "empty"))
            notify("未获得转写结果，请检查麦克风、网络或账户余额。")
        return False


if __name__ == "__main__":
    if "--dashboard" in sys.argv:
        Dashboard.open_running()
    elif "--bailian" in sys.argv:
        from native_ds import configure_bailian
        configure_bailian(sys.modules[__name__])
    elif "--deepseek" in sys.argv or "--export" in sys.argv:
        from native_ds import configure_backup
        configure_backup(sys.modules[__name__], "--export" in sys.argv)
    elif "--setup" in sys.argv:
        configure()
    elif "--microphone" in sys.argv:
        select_source()
    elif "--restore" in sys.argv:
        restore()
    else:
        key = Secret.password_lookup_sync(SCHEMA, ATTR, None)
        if not key and not any(provider_keys(None, usage.PROVIDERS).values()):
            sys.exit("请先运行墨流听写设置")
        app = Dictation(key)
        if not app.inputs:
            sys.exit("无法访问键盘")
        dashboard = Dashboard(app)
        subprocess.run(["systemd-notify", "--ready"], check=True)
        Trace().event("service", status="ready")
        Gtk.main()
