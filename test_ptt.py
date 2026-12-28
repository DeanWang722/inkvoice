"""Run in the user's X11 session. No microphone, real API key or paste required."""
import math
import os
import struct
import subprocess
import threading
import time
import unittest
from unittest.mock import patch, Mock

import main
from asr import Client, ASRAPIError, ASRConnectionError, ASRTimeoutError


def _voiced_wav(seconds=1.0, rate=16000):
    """1 秒有声 WAV(16 kHz/16-bit/单声道, 32044 B): 220 Hz 载波乘 3 Hz 起伏
    包络, 能量稳过本地语音门 audio.has_speech; 头部与 main._silence_wav 同构。
    取代旧的纯零 bytes(32044) 模拟录音——零字节会被静音门拦截, 永不上送。"""
    frames = b"".join(
        struct.pack("<h", int(9000 * (0.65 + 0.35 * math.sin(2 * math.pi * 3 * i / rate))
                              * math.sin(2 * math.pi * 220 * i / rate)))
        for i in range(int(rate * seconds)))
    head = struct.pack("<4sI4s4sI2H2I2H4sI", b"RIFF", 36 + len(frames), b"WAVE",
                       b"fmt ", 16, 1, 1, rate, rate * 2, 2, 16, b"data", len(frames))
    return head + frames


def _pump(until, seconds=2.0):
    """驱动默认 GLib 主上下文直到条件成立(转写线程的空闲回调在此派发)。"""
    deadline = time.monotonic() + seconds
    while not until() and time.monotonic() < deadline:
        main.GLib.MainContext.default().iteration(False)


class PTTTest(unittest.TestCase):
    def test_transcribe(self):
        c = Client("sk-unit")
        with patch.object(c, "_new_conn") as new:
            conn = new.return_value
            conn.getresponse.return_value = Mock(status=200, will_close=False)
            conn.getresponse.return_value.read.return_value = b'{"text":"ok"}'
            c.warmup()
            conn.request.assert_not_called()
            self.assertEqual(c.transcribe(b"RIFF"), "ok")
            self.assertIn(b"FunAudioLLM/SenseVoiceSmall", conn.request.call_args.kwargs["body"])
            self.assertEqual(new.call_count, 1)
            conn.request.side_effect = TimeoutError()
            with self.assertRaises(ASRConnectionError):
                c.transcribe(b"RIFF")
            self.assertEqual(conn.request.call_count, 2)

    def test_focus_change(self):
        with patch.object(main.Gtk.Clipboard, "get") as get, \
                patch.object(main, "active", return_value=2), patch.object(main, "notify"), \
                patch.object(main.C, "CDLL") as library:
            main.paste("测试", 1)
            library.assert_not_called()
            get.return_value.set_text.assert_called_once_with("测试", -1)

    def test_paste_keys(self):
        with patch.object(main.Gtk.Clipboard, "get") as get, \
                patch.object(main, "active", return_value=42), \
                patch.object(main.C, "CDLL") as lib, patch.object(subprocess, "run") as run:
            get.return_value.wait_for_text.return_value = None
            lib.return_value.XOpenDisplay.return_value = 1
            run.return_value.stdout = "editor"
            main.paste("测试", 42)
            events = lib.return_value.XTestFakeKeyEvent.call_args_list
            self.assertEqual([e.args[2] for e in events], [1, 1, 0, 0])

    @patch.object(main, "SOURCE_FILE")
    def test_source(self, source):
        source.exists.return_value = False
        with patch.object(subprocess, "check_output", return_value="1\thdmi.monitor\n"):
            self.assertRaises(RuntimeError, main.microphone)
        with patch.object(subprocess, "check_output", return_value="2\tVibeRemote_Mic_test\n"):
            self.assertEqual(main.microphone(), "VibeRemote_Mic_test")
        local = "alsa_input.pci-0000_00_1f.3.analog-stereo"
        with patch.object(subprocess, "check_output", return_value="3\t" + local):
            self.assertRaises(RuntimeError, main.microphone)
            source.exists.return_value = True
            source.read_text.return_value = "ALC891"
            self.assertEqual(main.microphone(), local)

    def test_silence_wav(self):
        wav = main._silence_wav()
        self.assertEqual(wav[:4], b"RIFF")
        self.assertEqual(wav[8:12], b"WAVE")
        self.assertEqual(wav[12:16], b"fmt ")
        self.assertEqual(wav[36:40], b"data")
        self.assertEqual(struct.unpack("<I", wav[4:8])[0], len(wav) - 8)
        self.assertEqual(struct.unpack("<I", wav[40:44])[0], len(wav) - 44)
        fmt = struct.unpack("<2H2I2H", wav[20:36])
        self.assertEqual(fmt, (1, 1, 16000, 32000, 2, 16))
        self.assertEqual(len(wav), 44 + 16000 * 2)  # 整 1 秒 16kHz 16-bit 单声道
        self.assertEqual(wav[44:], b"\x00\x00" * 16000)  # 数据段纯静音

    def test_activate_rejects(self):
        cases = {  # 输入 -> 拒绝原因必须包含的说明词
            "": "空",
            "   ": "空",
            "Bearer ": "空",
            "  \"\"  ": "空",
            "my\tkey": "空白",
            "sk-sp ace": "空白",
            "key\x00abc": "控制",
            "sk\u200bmid": "零宽",
            "sk-***": "掩码",
            "••••••": "掩码",
            "sk-abc…def": "掩码",
            "sk-密钥": "ASCII",
        }
        with patch.object(main, "system") as system, \
                patch.object(main.Secret, "password_store_sync", return_value=True) as store, \
                patch.object(main, "Client") as client:
            for bad, word in cases.items():
                ok, message = main.activate(bad)
                self.assertFalse(ok, repr(bad))
                self.assertIn(word, message)
                if bad.strip():  # 全空白输入是任何串的子串, 无法做回显断言
                    self.assertNotIn(bad, message)
            client.assert_not_called()
            store.assert_not_called()
            system.assert_not_called()

    def test_activate_cleans_input(self):
        with patch.object(main, "system"), \
                patch.object(main.Secret, "password_store_sync", return_value=True) as store, \
                patch.object(main.Secret, "password_lookup_sync", return_value="my-key-123") as lookup, \
                patch.object(main, "Client") as client:
            raws = [
                "my-key-123",  # 无 sk- 前缀
                "  my-key-123  ",
                "Bearer my-key-123",
                '"my-key-123"',
                "'my-key-123'",
                "\u201cmy-key-123\u201d",
                " \u200b\" Bearer my-key-123 \"\ufeff ",
            ]
            for raw in raws:
                ok, message = main.activate(raw)
                self.assertTrue(ok, repr(raw))
                client.assert_called_with("my-key-123", timeout=20)  # 清洗后的 Key 进 Client
                self.assertEqual(store.call_args.args[4], "my-key-123")
                self.assertNotIn("my-key-123", message)
            # 每次验证上传的都是同一份 1 秒静音 WAV
            client.return_value.transcribe.assert_called_with(main._silence_wav())
            client.return_value.close.assert_called()
            store.assert_called_with(main.SCHEMA, main.ATTR, main.Secret.COLLECTION_DEFAULT,
                                     "墨流听写 · SiliconFlow", "my-key-123", None)
            lookup.assert_called_with(main.SCHEMA, main.ATTR, None)

    def test_activate_switch(self):
        with patch.object(main, "system") as system, patch.object(main, "restore") as restore, \
                patch.object(main.Secret, "password_store_sync", return_value=True) as store, \
                patch.object(main.Secret, "password_lookup_sync", return_value="sk-test") as lookup, \
                patch.object(main, "Client") as client:
            api = client.return_value
            api.transcribe.side_effect = ASRAPIError(
                'HTTP 401: {"code": 20012, "message": "Invalid authorization code"}')
            ok, message = main.activate("sk-test")
            self.assertFalse(ok)
            self.assertIn("HTTP 401", message)
            self.assertIn("业务码 20012", message)
            self.assertIn("国内站", message)  # 401 提示核对国内站
            self.assertNotIn("sk-test", message)
            self.assertNotIn("Invalid", message)  # 只显示 HTTP 与业务码, 不回显服务端原文
            store.assert_not_called()
            system.assert_not_called()
            api.transcribe.side_effect = ASRAPIError(
                'HTTP 403: {"code": 40301, "message": "account balance insufficient"}')
            ok, message = main.activate("sk-test")
            self.assertFalse(ok)
            self.assertIn("HTTP 403", message)
            self.assertIn("业务码 40301", message)
            self.assertNotIn("balance", message)
            store.assert_not_called()
            api.transcribe.side_effect = ASRAPIError("invalid JSON response: <html>500</html>")
            ok, message = main.activate("sk-test")
            self.assertFalse(ok)
            self.assertNotIn("JSON", message)
            self.assertNotIn("<html>", message)
            api.transcribe.side_effect = ASRConnectionError("request send failed")
            ok, message = main.activate("sk-test")
            self.assertFalse(ok)
            self.assertIn("网络", message)
            store.assert_not_called()
            api.transcribe.side_effect = ASRTimeoutError("response header timeout: x")
            ok, message = main.activate("sk-test")
            self.assertFalse(ok)
            self.assertIn("网络", message)
            store.assert_not_called()
            api.transcribe.side_effect = None
            api.transcribe.return_value = ""  # 空文本算验证成功
            store.return_value = False
            ok, message = main.activate("sk-test")
            self.assertFalse(ok)
            self.assertIn("密钥环", message)
            system.assert_not_called()
            store.return_value = True
            lookup.return_value = None
            ok, message = main.activate("sk-test")
            self.assertFalse(ok)
            self.assertIn("回读", message)
            system.assert_not_called()
            lookup.return_value = "sk-test"
            ok, message = main.activate(" Bearer sk-test ")
            self.assertTrue(ok)
            client.assert_called_with("sk-test", timeout=20)
            api.close.assert_called()
            store.assert_called_with(main.SCHEMA, main.ATTR, main.Secret.COLLECTION_DEFAULT,
                                     "墨流听写 · SiliconFlow", "sk-test", None)
            lookup.assert_called_with(main.SCHEMA, main.ATTR, None)
            self.assertEqual([c.args for c in system.call_args_list],
                             [("enable", main.NEW), ("restart", main.NEW),
                              ("disable", "--now", main.OLD)])
            system.side_effect = subprocess.CalledProcessError(1, "systemctl")
            ok, message = main.activate("sk-test")
            self.assertFalse(ok)
            restore.assert_called_once_with()

    def test_configure_failure_keeps_input(self):
        with patch.object(main.Gtk, "Dialog") as dialog_cls, \
                patch.object(main.Gtk, "Entry"), patch.object(main.Gtk, "Label"), \
                patch.object(main, "activate") as activate, \
                patch.object(main, "notify") as notify:
            dialog = dialog_cls.return_value
            entry = main.Gtk.Entry.return_value
            entry.get_text.return_value = '"my-key-123"'
            reason = main.Gtk.Label.return_value
            activate.return_value = (False, "验证失败：HTTP 401，业务码 20012。")
            dialog.run.side_effect = [main.Gtk.ResponseType.OK,
                                      main.Gtk.ResponseType.CANCEL]
            main.configure()
            activate.assert_called_once_with('"my-key-123"')
            entry.set_text.assert_not_called()
            reason.set_text.assert_called_once_with(activate.return_value[1])
            info = main.Gtk.Label.call_args_list[0].kwargs["label"]
            self.assertIn("静音", info)
            self.assertIn("计费", info)  # UI 明示验证可能计费
            placeholder = entry.set_placeholder_text.call_args.args[0]
            self.assertNotIn("sk", placeholder.lower())
            notify.assert_not_called()
            dialog.destroy.assert_called_once()

    def test_configure_retry_then_success(self):
        with patch.object(main.Gtk, "Dialog") as dialog_cls, \
                patch.object(main.Gtk, "Entry"), patch.object(main.Gtk, "Label"), \
                patch.object(main, "activate") as activate, \
                patch.object(main, "notify") as notify:
            dialog = dialog_cls.return_value
            entry = main.Gtk.Entry.return_value
            entry.get_text.return_value = "sk-test"
            reason = main.Gtk.Label.return_value
            failure = (False, "无法连接硅基流动，请检查网络后重试。")
            success = (True, "已启用：按住右 Ctrl 说话，松开输入；Esc 取消。")
            activate.side_effect = [failure, success]
            dialog.run.side_effect = [main.Gtk.ResponseType.OK,
                                      main.Gtk.ResponseType.OK,
                                      main.Gtk.ResponseType.CANCEL]
            main.configure()
            self.assertEqual(activate.call_count, 2)
            self.assertEqual(dialog.run.call_count, 2)
            reason.set_text.assert_called_once_with(failure[1])
            notify.assert_called_once_with(success[1])
            entry.set_text.assert_not_called()
            dialog.destroy.assert_called_once()

    def test_configured_keyboard(self):
        settings = {"theme": "dark", "hotkey": main.hotkey.Hotkey(key=67).to_json()}
        with patch.object(main.config, "load", return_value=settings), \
                patch.object(main.Dictation, "scan"), patch.object(main, "InkHud"):
            d = main.Dictation("dummy")
        events = [(97, 1), (97, 0), (67, 1), (67, 2)]
        data = b"".join(struct.pack("llHHI", 0, 0, 1, c, v) for c, v in events)
        with patch.object(d, "begin") as begin, patch.object(os, "read", return_value=data):
            d.capturing = True
            d.event(10, 1)
            begin.assert_not_called()
            d.capturing = False
            d.event(10, 1)
            begin.assert_called_once_with(10)

    def test_dashboard_swaps_and_disables_backups(self):
        panel = main.Dashboard.__new__(main.Dashboard)
        panel.slots = [Mock(), Mock(), Mock()]
        panel.sync_slots(["siliconflow", "bailian", "deepseek"])
        with patch.object(main.config, "update", side_effect=lambda **kw: kw):
            panel.slots[0].get_active_id.return_value = "bailian"
            panel.change_provider(panel.slots[0])
            self.assertEqual(panel.order, ["bailian", "siliconflow", "deepseek"])
            panel.slots[1].get_active_id.return_value = "off"
            panel.change_provider(panel.slots[1])
            self.assertEqual(panel.order, ["bailian", "off", "off"])

    def test_ordered_dispatch(self):
        keys = {"bailian": "test-bl", "siliconflow": "test-sf", "deepseek": None}
        with patch("telemetry.Trace"), patch.object(main.usage, "record") as count, \
                patch.object(main.routing, "transcribe") as client:
            def respond(sf, ds, wav, limited, *, order, bailian_key, on_send):
                self.assertEqual(order, ("bailian", "siliconflow"))
                self.assertEqual(bailian_key, keys["bailian"])
                self.assertFalse(limited)
                on_send(order[0])
                return "ok", order[0]
            client.side_effect = respond
            log = main.Interaction()
            log.deadline = 0
            now = time.monotonic()
            log.released(now, now - 1)
            self.assertEqual(main.transcribe_ordered(log, keys, tuple(keys), _voiced_wav(),
                                                      False, now), ("ok", "bailian"))
            count.assert_called_once_with("bailian", "test-bl", 1.0)
            self.assertEqual(log.summary["provider"], "bailian")
            log.cancelled = True
            with self.assertRaises(InterruptedError):
                main.transcribe_ordered(log, keys, tuple(keys), _voiced_wav(), False, now)
            client.assert_called_once()

    def test_keyboard(self):
        with patch("telemetry.Trace") as log, patch.object(main.Dictation, "scan"), \
                patch.object(main, "Recorder") as recorder, \
                patch.object(main.routing, "transcribe") as client, \
                patch.object(main.routing, "probe", return_value=True) as probe, \
                patch.object(main.Secret, "password_lookup_sync",
                             side_effect=lambda _, attr, __: "test-ds" if attr == main.DS_ATTR else None), \
                patch.object(main, "paste") as paste, \
                patch.object(main, "unlocked", return_value=True), \
                patch.object(main, "microphone", return_value="dummy"), \
                patch.object(main, "InkHud") as hud, patch.object(main.usage, "record") as count, \
                patch.object(main.config, "load", return_value=main.config._defaults()), patch.dict(os.environ):
            def respond(sf, ds, wav, limited, *, order, bailian_key, on_send):
                on_send(order[0])
                return "测试文本", order[0]
            client.side_effect = respond
            d = main.Dictation("dummy")
            r, w = os.pipe()
            self.addCleanup(os.close, r)
            self.addCleanup(os.close, w)
            def key(code, state):
                os.write(w, struct.pack("llHHI", 0, 0, 1, code, state))
                d.event(r, 1)
            key(97, 1)
            self.assertEqual(d.check_timer.interval, 0)
            d.check.result(timeout=1)
            key(1, 1)
            key(97, 0)
            recorder.return_value.cancel.assert_called_once()
            client.assert_not_called()
            recorder.return_value.stop.return_value = _voiced_wav()
            key(97, 1)
            key(97, 2)
            d.start -= 1
            key(97, 0)
            deadline = time.monotonic() + 2
            while d.busy and time.monotonic() < deadline:
                main.GLib.MainContext.default().iteration(False)
            paste.assert_called_once_with("测试文本", d.target)
            self.assertEqual(probe.call_count, 2)
            client.assert_called_once()
            self.assertEqual(client.call_args.args, ("dummy", "test-ds", _voiced_wav(), False))
            self.assertEqual(client.call_args.kwargs["order"], ("deepseek",))
            count.assert_called_once_with("deepseek", "test-ds", 1.0)
            hud.return_value.success.assert_called_once()
            endings = [c.kwargs["status"] for c in log.return_value.event.call_args_list
                       if c.args == ("end",)]
            self.assertEqual(endings, ["cancelled", "success"])

    def test_esc_rerecord_discards_old_callback(self):
        """识别等待中按 Esc: 立即开放重录; 在途旧请求不中止, 迟到的旧回调
        只记 cancelled, 绝不粘贴, 新录音照常上屏。"""
        with patch("telemetry.Trace") as log, patch.object(main.Dictation, "scan"), \
                patch.object(main, "Recorder") as recorder, \
                patch.object(main.routing, "transcribe") as client, \
                patch.object(main.routing, "probe", return_value=True), \
                patch.object(main.Secret, "password_lookup_sync",
                             side_effect=lambda _, attr, __: "test-ds" if attr == main.DS_ATTR else None), \
                patch.object(main, "paste") as paste, patch.object(main, "notify"), \
                patch.object(main, "unlocked", return_value=True), \
                patch.object(main, "microphone", return_value="dummy"), \
                patch.object(main, "InkHud") as hud, patch.object(main.usage, "record") as count, \
                patch.object(main.config, "load", return_value=main.config._defaults()), patch.dict(os.environ):
            entered, gate = threading.Event(), threading.Event()

            def respond(sf, ds, wav, limited, *, order, bailian_key, on_send):
                if not gate.is_set():
                    entered.set()              # 旧请求已在途, 挂起模拟识别慢
                    gate.wait(timeout=5)
                    return "旧文本", order[0]  # Esc 后迟到的旧结果
                on_send(order[0])
                return "新文本", order[0]

            client.side_effect = respond
            d = main.Dictation("dummy")
            r, w = os.pipe()
            self.addCleanup(os.close, r)
            self.addCleanup(os.close, w)

            def key(code, state):
                os.write(w, struct.pack("llHHI", 0, 0, 1, code, state))
                d.event(r, 1)

            recorder.return_value.stop.return_value = _voiced_wav()
            key(97, 1)
            d.check.result(timeout=1)
            d.start -= 1
            key(97, 0)                         # 松键 -> busy, 识别挂起
            self.assertTrue(entered.wait(timeout=2))
            key(1, 1)                          # Esc: 立即隐藏浮窗并开放重录
            self.assertFalse(d.busy)
            key(97, 1)                         # 立刻重录
            self.assertEqual(d.current, r)
            d.check.result(timeout=2)
            gate.set()                         # 放行迟到的旧回调
            _pump(lambda: any(c.args == ("end",) and c.kwargs.get("status") == "cancelled"
                              for c in log.return_value.event.call_args_list))
            paste.assert_not_called()          # 旧回调不粘贴
            hud.return_value.cancel.assert_called_once()
            d.start -= 1
            key(97, 0)                         # 新录音松键提交
            _pump(lambda: not d.busy)
            paste.assert_called_once_with("新文本", d.target)
            self.assertEqual(client.call_count, 2)  # 在途请求不中止不重发
            count.assert_called_once_with("deepseek", "test-ds", 1.0)
            hud.return_value.success.assert_called_once()
            endings = [c.kwargs["status"] for c in log.return_value.event.call_args_list
                       if c.args == ("end",)]
            self.assertEqual(endings, ["cancelled", "success"])

    def test_silence_not_uploaded(self):
        """整段静音不上送: 本地语音门拦截, 不联网不计用量不粘贴, 浮窗只
        安静淡出, 日志记 silence。"""
        with patch("telemetry.Trace") as log, patch.object(main.Dictation, "scan"), \
                patch.object(main, "Recorder") as recorder, \
                patch.object(main.routing, "transcribe") as client, \
                patch.object(main.routing, "probe", return_value=True), \
                patch.object(main.Secret, "password_lookup_sync",
                             side_effect=lambda _, attr, __: "test-ds" if attr == main.DS_ATTR else None), \
                patch.object(main, "paste") as paste, patch.object(main, "notify") as note, \
                patch.object(main, "unlocked", return_value=True), \
                patch.object(main, "microphone", return_value="dummy"), \
                patch.object(main, "InkHud") as hud, patch.object(main.usage, "record") as count, \
                patch.object(main.config, "load", return_value=main.config._defaults()), patch.dict(os.environ):
            d = main.Dictation("dummy")
            r, w = os.pipe()
            self.addCleanup(os.close, r)
            self.addCleanup(os.close, w)

            def key(code, state):
                os.write(w, struct.pack("llHHI", 0, 0, 1, code, state))
                d.event(r, 1)

            recorder.return_value.stop.return_value = main._silence_wav()  # 整 1 秒静音
            key(97, 1)
            self.assertEqual(d.check_timer.interval, 0)
            d.check.result(timeout=1)
            d.start -= 1
            key(97, 0)
            _pump(lambda: not d.busy)
            client.assert_not_called()         # 静音不上送
            count.assert_not_called()          # 不计 API 用量
            paste.assert_not_called()
            note.assert_not_called()
            recorder.return_value.cancel.assert_not_called()  # 正常收尾, 非取消
            hud.return_value.success.assert_called_once()     # 只散墨淡出
            hud.return_value.cancel.assert_not_called()
            endings = [c.kwargs["status"] for c in log.return_value.event.call_args_list
                       if c.args == ("end",)]
            self.assertEqual(endings, ["silence"])

    def test_cap_expire_submits_on_release(self):
        """300 秒硬上限: Recorder(max_seconds=300) 到点自停保数据, 301 秒
        计时只提醒不取消, 直到松键才提交。"""
        real_timeout = main.GLib.timeout_add_seconds
        scheduled = []
        with patch("telemetry.Trace") as log, patch.object(main.Dictation, "scan"), \
                patch.object(main, "Recorder") as recorder, \
                patch.object(main.routing, "transcribe") as client, \
                patch.object(main.routing, "probe", return_value=True), \
                patch.object(main.Secret, "password_lookup_sync",
                             side_effect=lambda _, attr, __: "test-ds" if attr == main.DS_ATTR else None), \
                patch.object(main, "paste") as paste, patch.object(main, "notify") as note, \
                patch.object(main, "unlocked", return_value=True), \
                patch.object(main, "microphone", return_value="dummy"), \
                patch.object(main, "InkHud") as hud, patch.object(main.usage, "record") as count, \
                patch.object(main.GLib, "timeout_add_seconds",
                             side_effect=lambda s, fn: scheduled.append(s) or real_timeout(s, fn)), \
                patch.object(main.config, "load", return_value=main.config._defaults()), patch.dict(os.environ):
            def respond(sf, ds, wav, limited, *, order, bailian_key, on_send):
                on_send(order[0])
                return "测试文本", order[0]

            client.side_effect = respond
            d = main.Dictation("dummy")
            r, w = os.pipe()
            self.addCleanup(os.close, r)
            self.addCleanup(os.close, w)

            def key(code, state):
                os.write(w, struct.pack("llHHI", 0, 0, 1, code, state))
                d.event(r, 1)

            recorder.return_value.stop.return_value = _voiced_wav()
            key(97, 1)
            recorder.assert_called_with(max_seconds=main.RECORD_CAP)  # 300 秒硬上限
            self.assertEqual(main.RECORD_CAP, 300)
            self.assertIn(main.RECORD_CAP + 1, scheduled)             # 301 秒才提醒
            d.check.result(timeout=1)
            recorder.return_value.timed_out = True                    # Recorder 到点自停
            d.expire()
            note.assert_called_once_with("已达五分钟录音上限，已停止录音，松开按键后提交。")
            self.assertEqual(d.current, r)        # 会话不取消
            recorder.return_value.cancel.assert_not_called()
            client.assert_not_called()            # 未松键不提交
            d.start -= main.RECORD_CAP + 1
            key(97, 0)                            # 松键才提交
            _pump(lambda: not d.busy)
            client.assert_called_once()
            self.assertEqual(client.call_args.args, ("dummy", "test-ds", _voiced_wav(), False))
            paste.assert_called_once_with("测试文本", d.target)
            count.assert_called_once_with("deepseek", "test-ds", 1.0)
            endings = [c.kwargs["status"] for c in log.return_value.event.call_args_list
                       if c.args == ("end",)]
            self.assertEqual(endings, ["success"])

    def test_watchdog_lost_key_recovery(self):
        """漏收松键(丢键)时 watchdog 读 EVIOCGKEY 位图兜底收尾; 键仍按住
        或位图读不到(None)则继续等, 不误收尾不崩溃。"""
        held = bytearray(96)
        held[97 >> 3] |= 1 << (97 & 7)            # 右 Ctrl 物理按下的位图
        self.assertEqual(main._KEY_STATE_BYTES, 96)
        self.assertTrue(main.key_down(held, 97))
        self.assertFalse(main.key_down(bytes(96), 97))
        plain, w0 = os.pipe()
        self.addCleanup(os.close, plain)
        self.addCleanup(os.close, w0)
        self.assertIsNone(main.key_state(plain))  # 非 evdev fd: ioctl 失败 -> None
        with patch("telemetry.Trace") as log, patch.object(main.Dictation, "scan"), \
                patch.object(main, "Recorder") as recorder, \
                patch.object(main.routing, "transcribe") as client, \
                patch.object(main.routing, "probe", return_value=True), \
                patch.object(main.Secret, "password_lookup_sync",
                             side_effect=lambda _, attr, __: "test-ds" if attr == main.DS_ATTR else None), \
                patch.object(main, "paste") as paste, patch.object(main, "notify"), \
                patch.object(main, "unlocked", return_value=True), \
                patch.object(main, "microphone", return_value="dummy"), \
                patch.object(main, "InkHud") as hud, patch.object(main.usage, "record") as count, \
                patch.object(main, "key_state") as ks, \
                patch.object(main.config, "load", return_value=main.config._defaults()), patch.dict(os.environ):
            def respond(sf, ds, wav, limited, *, order, bailian_key, on_send):
                on_send(order[0])
                return "测试文本", order[0]

            client.side_effect = respond
            d = main.Dictation("dummy")
            r, w = os.pipe()
            self.addCleanup(os.close, r)
            self.addCleanup(os.close, w)

            def key(code, state):
                os.write(w, struct.pack("llHHI", 0, 0, 1, code, state))
                d.event(r, 1)

            recorder.return_value.stop.return_value = _voiced_wav()
            ks.return_value = bytes(96)           # 物理上右 Ctrl 已抬起(丢键)
            key(97, 1)
            d.check.result(timeout=1)
            d.start -= 1
            self.assertTrue(d.watchdog())         # 兜底: 等价收到松键
            self.assertIsNone(d.current)
            _pump(lambda: not d.busy)
            paste.assert_called_once_with("测试文本", d.target)
            client.assert_called_once()
            ks.assert_called_once_with(r)
            count.assert_called_once_with("deepseek", "test-ds", 1.0)
            hud.return_value.success.assert_called_once()
            ks.return_value = bytes(held)         # 位图仍按住: 不收尾
            key(97, 1)
            self.assertEqual(d.current, r)
            self.assertTrue(d.watchdog())
            self.assertEqual(d.current, r)
            key(1, 1)                             # Esc 清场
            key(97, 0)
            ks.return_value = None                # 位图读不到: 不收尾不崩溃
            key(97, 1)
            self.assertEqual(d.current, r)
            self.assertTrue(d.watchdog())
            self.assertEqual(d.current, r)
            key(1, 1)
            key(97, 0)
            self.assertEqual(ks.call_count, 3)
            self.assertTrue(all(c.args == (r,) for c in ks.call_args_list))
            endings = [c.kwargs["status"] for c in log.return_value.event.call_args_list
                       if c.args == ("end",)]
            self.assertEqual(endings, ["success", "cancelled", "cancelled"])


if __name__ == "__main__":
    unittest.main()
