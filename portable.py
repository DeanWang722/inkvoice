#!/usr/bin/env python3
"""便携版按住说话听写: 全局右 Ctrl + 内存录音 + 自动粘贴。

与 ``main.py`` 的 GNOME/X11 专用版并列; 本文件面向 native_ds.py 打包的
导出 ZIP, 在 Windows / macOS / Linux(X11) 上由 setup.py 首启引导后经
runpy 以 ``__main__`` 调起, 也可在已保存密钥的机器上直接运行:

    Tkinter      状态 HUD 与提示弹窗(标准库)
    pynput       全局右 Ctrl 按住/松开与 Esc, 以及粘贴键合成
    sounddevice  系统默认麦克风 16 kHz/mono/s16le 采集, 全程内存, 零落盘
    pyperclip    剪贴板写入与回读

与同目录模块的契约
------------------
    sf, ds = vault.load_keys()        # (硅基流动 Key, DeepSeek Key 或 None)
    limited = routing.probe(sf, wav)  # 探测硅基流动是否限流; 真值原样作 limited
    text, platform = routing.transcribe(sf, ds, wav, limited)
    # 凭据未配置(或本机凭据管理器不可用)时提示先运行 setup.py, 见 main()。

行为要点
--------
- 按住右 Ctrl 即以系统默认麦克风开始录音, 松开提交整段; 不足 220 ms 丢弃;
  录音中 Esc 取消本次; 提交后 Esc 仅丢弃返回结果; 119 s 上限自动丢弃。
- 配置备用后，每条用 0.25 秒合成静音探测一次，限流或响应慢时启用 DeepSeek。
- 转写完成后写入剪贴板并合成 Ctrl+V(macOS 为 Cmd+V)自动粘贴; 松开右 Ctrl
  之后如检测到其他按键, 只复制不粘贴并提示手动操作; 约 1.2 s 后尽力恢复
  原剪贴板纯文本。
- 指标仅输出到 stdout: ``audio_ms`` / ``api_ms`` / ``platform`` /
  ``release_to_paste_ms``; 不打印密钥、音频或转写正文。

风险与限制
----------
- 全局键监听: macOS 需在系统设置授予“辅助功能/输入监控”权限; Linux 需
  X11 会话(Wayland 下 pynput 无法全局监听, 启动时会弹窗说明); Windows
  无需额外配置。
- 右 Ctrl: Windows 与 Linux X11 可区分左右; 个别 macOS 环境左右 Ctrl 同
  报为同一键, pynput 无法区分时将无法触发。
- 与 main.py 不同, 本版不检测屏锁与焦点窗口, 自动粘贴总是作用于提交
  时的焦点窗口; 请勿在密码框或敏感窗口使用。
- 剪贴板经系统剪贴板服务, 历史管理器可能保留文字; 仅尽力恢复纯文本。
- 音频按主机字节序解释(现实目标均为小端); 录音内存约 32 KB/s。
"""

from __future__ import annotations

import io
import queue
import sys
import threading
import time
import wave
from telemetry import Interaction, Trace
from collections.abc import Callable

try:
    import tkinter as tk
    from tkinter import messagebox
except ImportError as _tk_exc:  # 极简发行版可能缺 python3-tk
    tk = None
    messagebox = None
    _TK_IMPORT_ERROR: ImportError | None = _tk_exc
else:
    _TK_IMPORT_ERROR = None

try:
    import pyperclip
    import routing
    import sounddevice as sd
    import vault
    from pynput import keyboard
except ImportError as _dep_exc:
    _DEP_IMPORT_ERROR: ImportError | None = _dep_exc
else:
    _DEP_IMPORT_ERROR = None

__all__ = ["Dictation", "Recorder", "main"]

_RATE = 16000
_CHANNELS = 1
_FRAME_BYTES = _CHANNELS * 2              # s16le
_BLOCK = 512                              # 每块 32 ms
_SILENCE_PEAK = 800                       # 静音幅度阈值(满幅 32768)
_SILENCE_FRAMES = int(0.8 * _RATE)        # 持续静音判定 ≈ 0.8 s
_PROBE_BYTES = int(1.0 * _RATE) * _FRAME_BYTES  # 探测片段 ≈ 1 s
_MAX_SECONDS = 119.0                      # 录音上限, 到点丢弃
_MIN_SECONDS = 0.22                       # 短按丢弃
_PASTE_SETTLE = 0.06                      # 复制到合成粘贴的间隙(s)
_CLIPBOARD_RESTORE_MS = 1200               # 尽力恢复原剪贴板
_MESSAGE_MS = 3500                        # 提示消息自动收起
_POLL_MS = 20                             # 主线程任务泵粒度
_HUD_Y = 72                               # 状态条顶部位置(px)
_LISTENER_WAIT = 5.0                      # 全局监听就绪等待上限(s)


def _make_wav(frames: bytes) -> bytes:
    """PCM(s16le/16k/mono) → 完整 WAV 字节, 全程内存。"""
    odd = len(frames) % _FRAME_BYTES
    if odd:  # 防御性截齐整帧
        frames = frames[:-odd]
    bio = io.BytesIO()
    with wave.open(bio, "wb") as writer:
        writer.setnchannels(_CHANNELS)
        writer.setsampwidth(_FRAME_BYTES)
        writer.setframerate(_RATE)
        writer.writeframes(frames)
    return bio.getvalue()


def _peak(samples: memoryview) -> int:
    """整块 int16 样本的最大绝对幅度。"""
    if not len(samples):
        return 0
    return max(max(samples), -min(samples), 0)


class Recorder:
    """sounddevice 内存录音器: 构造即录, stop() 收 WAV, cancel() 丢弃。

    设备为系统默认输入; 单条 PortAudio 回调线程独占 PCM 缓冲, stop()/
    cancel() 只停流并取回结果, 内部互斥, 可安全并发。录音期间每次出现持续
    ``_SILENCE_FRAMES`` 的短静音, 在回调线程调用一次 ``on_pause(尾部 PCM
    字节)``; 重新检测到语音后武装位复位, 下次静音再次触发(每次静音一次)。
    """

    def __init__(self, on_pause: Callable[[bytes], None] | None = None,
                 max_seconds: float = _MAX_SECONDS) -> None:
        if max_seconds <= 0:
            raise ValueError("max_seconds 必须为正数")
        self._on_pause = on_pause
        self._max_frames = int(max_seconds * _RATE)
        self._lock = threading.Lock()      # 保护 _buf 与静音计数
        self._api_lock = threading.Lock()   # 串行化 stop()/cancel()
        self._buf = bytearray()
        self._quiet = 0                    # 连续静音帧数
        self._armed = True                 # 静音探测武装位
        self._capped = False               # 达到 max_seconds 后弃录
        self._timed_out = False
        self._cancel_req = False
        self._stop_taken = False
        self._result: bytes | None = None
        self._final_frames: int | None = None
        self._stream = None
        try:
            self._stream = sd.RawInputStream(
                samplerate=_RATE, channels=_CHANNELS, dtype="int16",
                blocksize=_BLOCK, callback=self._on_audio)
            self._stream.start()
        except Exception as exc:
            self._teardown()
            raise RuntimeError(f"无法打开系统默认麦克风: {exc}") from exc

    # ------------------------------------------------------------ 公开接口

    def stop(self) -> bytes:
        """停止录音, 返回完整 WAV 字节(16 kHz / mono / s16le, 内存构造)。

        幂等: 重复调用返回同一份 bytes。已被 cancel() 或无任何数据时抛
        RuntimeError; 达到 max_seconds 上限后由 Dictation 层负责丢弃。
        """
        with self._api_lock:
            self._teardown()
            if self._cancel_req:
                raise RuntimeError("录音已被 cancel() 丢弃, 无数据可用")
            if self._result is None:
                with self._lock:
                    frames = bytes(self._buf)
                if not frames:
                    raise RuntimeError("无音频数据可用")
                self._result = _make_wav(frames)
                self._final_frames = len(frames) // _FRAME_BYTES
                with self._lock:
                    self._buf.clear()
                self._stop_taken = True
            return self._result

    def cancel(self) -> None:
        """停止录音并丢弃全部音频(幂等); 之后 stop() 将抛 RuntimeError。"""
        with self._api_lock:
            self._teardown()
            if not self._stop_taken and not self._cancel_req:
                self._cancel_req = True
                self._final_frames = 0
                with self._lock:
                    self._buf.clear()

    @property
    def duration(self) -> float:
        """已录时长(秒); 结束后为最终值。"""
        if self._final_frames is not None:
            return self._final_frames / _RATE
        with self._lock:
            return (len(self._buf) // _FRAME_BYTES) / _RATE

    @property
    def is_recording(self) -> bool:
        return self._stream is not None

    @property
    def timed_out(self) -> bool:
        return self._timed_out

    # ------------------------------------------------------------ 内部实现

    def _on_audio(self, data, frames, time_info, status) -> None:
        """PortAudio 回调: 累积 PCM, 检测短静音并派发探测片段。

        只做内存拷贝与计数, 不联网不落盘; status(溢出等)交由 PortAudio
        自行恢复, 不视为错误。
        """
        try:
            block = bytes(data)
        except Exception:
            return
        if not block:
            return
        try:
            quiet = _peak(memoryview(block).cast("h")) <= _SILENCE_PEAK
        except Exception:
            quiet = False
        snippet = None
        with self._lock:
            if self._capped:
                return
            self._buf += block
            if quiet:
                self._quiet += frames
            else:
                self._quiet = 0
                self._armed = True
            if self._armed and self._quiet >= _SILENCE_FRAMES:
                self._armed = False  # 每次静音只派发一次
                snippet = bytes(self._buf[-_PROBE_BYTES:])
            if len(self._buf) // _FRAME_BYTES >= self._max_frames:
                self._capped = True
                self._timed_out = True
        if snippet is not None and self._on_pause is not None:
            try:
                self._on_pause(snippet)
            except Exception:
                pass

    def _teardown(self) -> None:
        """停止并关闭流(幂等); 只在非回调线程调用。"""
        stream, self._stream = self._stream, None
        if stream is None:
            return
        try:
            stream.stop()
        except Exception:
            pass
        try:
            stream.close()
        except Exception:
            pass


class Dictation:
    """按住右 Ctrl 听写会话: 全局键 → 录音 → 探测/转写 → 自动粘贴。

    线程模型: Tkinter 主循环独占主线程; pynput 回调线程与 PortAudio 回调
    线程只做判断、入队与派发, 所有界面操作经队列回主线程执行; 探测与转写
    各占一条后台线程联网, 结果经代数(generation)校验后回主线程, Esc/新录
    音产生的过期结果一律丢弃。
    """

    def __init__(self, sf: str, ds: str | None, root: "tk.Tk") -> None:
        self._sf = sf
        self._ds = ds
        self._root = root
        self._q: queue.SimpleQueue = queue.SimpleQueue()
        self._rec: Recorder | None = None
        self._busy = False
        self._gen = 0
        self._watch: str | int | None = None    # 119 s 看门狗定时器
        self._flash_timer: str | int | None = None
        self._pressed_at = 0.0
        self._released_at = 0.0
        self._key_ts = 0.0                      # 最近一次非右 Ctrl 按键时间
        self._limited = False                   # 最近一次探测的限流结论
        self._flag_lock = threading.Lock()      # 保护 _limited 的跨线程读写
        hud = tk.Toplevel(root)
        hud.overrideredirect(True)
        hud.attributes("-topmost", True)
        self._hud = hud
        self._label = tk.Label(hud, text="", fg="white", bg="#202020",
                               padx=18, pady=10)
        self._label.pack(fill="both", expand=True)
        hud.withdraw()
        self._listener = keyboard.Listener(
            on_press=self._on_press, on_release=self._on_release)

    # ---------------------------------------------------------- 主线程任务

    def run(self) -> bool:
        """进入 Tkinter 主循环; 全局监听不可用时弹窗说明并返回 False。"""
        self._poll()
        try:
            self._listener.start()
            try:
                ready = self._listener.wait(_LISTENER_WAIT)
            except AttributeError:  # 旧版 pynput 无 wait() → 就绪降级判定
                ready = self._listener.is_alive()
            if not ready:
                raise RuntimeError("global listener unavailable")
        except Exception:
            try:
                self._listener.stop()
            except Exception:
                pass
            messagebox.showerror(
                "墨流听写 · 无法监听按键",
                "全局键盘监听不可用: macOS 请在系统设置中授予“辅助功能/"
                "输入监控”权限; Linux 请使用 X11 会话(Wayland 暂不支持);"
                " Windows 一般无需配置。")
            return False
        try:
            self._root.mainloop()
        finally:
            self._listener.stop()
        return True

    def _post(self, task) -> None:
        """任意线程 → 主线程执行队列。"""
        self._q.put(task)

    def _poll(self) -> None:
        """主线程: 执行跨线程任务并自续。"""
        while True:
            try:
                task = self._q.get_nowait()
            except queue.Empty:
                break
            try:
                task()
            except Exception as exc:
                print("ui_error", type(exc).__name__, flush=True)
        self._root.after(_POLL_MS, self._poll)

    def _show(self, text: str, auto_hide: int | None = None) -> None:
        """主线程: 顶部居中显示状态条; auto_hide 毫秒后自动收起。"""
        if self._flash_timer is not None:
            self._root.after_cancel(self._flash_timer)
            self._flash_timer = None
        self._label.config(text=text)
        self._hud.update_idletasks()
        x = max(0, (self._hud.winfo_screenwidth() - self._hud.winfo_reqwidth()) // 2)
        self._hud.geometry(f"+{x}+{_HUD_Y}")
        self._hud.deiconify()
        self._hud.lift()
        if auto_hide is not None:
            self._flash_timer = self._root.after(auto_hide, self._flash_hide)

    def _flash_hide(self) -> None:
        self._flash_timer = None
        self._hud.withdraw()

    def _hide(self) -> None:
        if self._flash_timer is not None:
            self._root.after_cancel(self._flash_timer)
            self._flash_timer = None
        self._hud.withdraw()

    # ---------------------------------------------------------- 按键状态机

    def _on_press(self, key) -> None:
        """pynput 回调线程: 只判断入队, 不做任何界面操作。"""
        try:
            if key == keyboard.Key.ctrl_r:
                self._post(self._begin)
            else:
                self._key_ts = time.monotonic()
                if key == keyboard.Key.esc:
                    self._post(self._esc_pressed)
        except Exception:
            pass

    def _on_release(self, key) -> None:
        try:
            if key == keyboard.Key.ctrl_r:
                self._post(self._finish)
        except Exception:
            pass

    def _begin(self) -> None:
        """主线程: 右 Ctrl 按下 → 开始录音并武装静音探测。"""
        if self._busy or self._rec is not None:  # Linux 按住会连续重复触发
            return
        self._gen += 1
        self._key_ts = 0.0
        previous = getattr(self, "_log", None)
        self._log = Interaction()
        with self._flag_lock:
            self._limited = False
        try:
            self._rec = Recorder()
        except Exception:
            self._log.finish("failure", "microphone")
            self._show("麦克风不可用，请检查系统默认输入设备。", _MESSAGE_MS)
            return
        self._pressed_at = time.monotonic()
        self._checked = threading.Event()
        delay = self._log.delay(previous, _MIN_SECONDS)
        self._check_timer = threading.Timer(delay, self._probe, args=(self._gen, self._checked, self._log))
        self._check_timer.daemon = True
        if self._ds:
            self._check_timer.start()
        else:
            self._checked.set()
            self._log.trace.event("probe", status="skipped")
        self._watch = self._root.after(int(_MAX_SECONDS * 1000), self._expire)
        self._show("正在听写  ·  松开右 Ctrl 输入，Esc 取消")

    def _finish(self) -> None:
        """主线程: 右 Ctrl 松开 → 短按丢弃, 否则提交后台转写。"""
        if self._rec is None:
            return
        rec, self._rec = self._rec, None
        if self._watch is not None:
            self._root.after_cancel(self._watch)
            self._watch = None
        stop = time.monotonic()
        self._released_at = stop
        self._log.released(stop, self._pressed_at)
        if stop - self._pressed_at < _MIN_SECONDS:
            self._log.finish("cancelled")
            self._check_timer.cancel()
            rec.cancel()
            self._hide()
            return
        self._busy = True
        gen = self._gen
        self._show("正在识别  ·  Esc 丢弃")
        threading.Thread(target=self._convert, args=(rec, stop, gen),
                         name="Transcribe", daemon=True).start()

    def _esc_pressed(self) -> None:
        """主线程: 录音中取消本次; 提交后仅丢弃返回结果。"""
        if self._rec is not None:
            self._log.finish("cancelled")
            self._check_timer.cancel()
            rec, self._rec = self._rec, None
            if self._watch is not None:
                self._root.after_cancel(self._watch)
                self._watch = None
            rec.cancel()
            self._hide()
        elif self._busy:
            self._log.cancelled = True
            self._gen += 1
            self._show("已取消  ·  等待上次请求结束", _MESSAGE_MS)

    def _expire(self) -> None:
        """主线程: 119 s 看门狗, 到点丢弃本次录音。"""
        self._watch = None
        if self._rec is None:
            return
        rec, self._rec = self._rec, None
        rec.cancel()
        self._log.finish("cancelled")
        self._show("已达到 119 秒录音上限，本次录音已丢弃。", _MESSAGE_MS)

    # ---------------------------------------------------------- 探测与转写

    def _probe(self, gen: int, checked: threading.Event, log) -> None:
        try:
            limited = log.probe(routing.probe, self._sf, _make_wav(bytes(_RATE * _FRAME_BYTES // 4)))
        except Exception:
            limited = False
        with self._flag_lock:
            if gen == self._gen:
                self._limited = bool(limited)
        checked.set()

    def _convert(self, rec: Recorder, stop: float, gen: int) -> None:
        """后台线程: 收音封装 → routing.transcribe → 回主线程粘贴。"""
        text, platform, note = "", "", ""
        try:
            wav = rec.stop()
            sent = time.monotonic()
            if not self._checked.wait(.45):
                self._log.trace.event("route", status="timeout", wait_ms=round((time.monotonic()-sent)*1000))
            with self._flag_lock:
                limited = self._limited
            if gen == self._gen and len(wav) > 44:
                text, platform = self._log.transcribe(routing.transcribe, self._sf, self._ds, wav, limited, sent)
                text = text.strip()
            print(f"audio_ms={(sent - stop) * 1000:.0f}"
                  f" api_ms={(time.monotonic() - sent) * 1000:.0f}"
                  f" platform={platform}", flush=True)
        except Exception as exc:
            self._log.summary.setdefault("error", "record")
            print("dictation_error", type(exc).__name__, flush=True)
            if getattr(exc, "status", None) == 429:
                note = "语音识别服务限流，请稍后再试。"
        self._post(lambda: self._deliver(gen, text, stop, note))

    def _deliver(self, gen: int, text: str, stop: float, note: str = "") -> None:
        """主线程: 代数过期静默丢弃; 有文本则入剪贴板并尽量自动粘贴。"""
        self._busy = False
        if gen != self._gen:
            self._log.finish("cancelled")
            self._hide()
            return
        if not text:
            self._log.finish("failure", self._log.summary.get("error", "empty"))
            self._show(note or "未获得转写结果，请检查麦克风、网络或账户余额。",
                       _MESSAGE_MS)
            return
        self._log.deliver(self._place, text)
        print(f"release_to_paste_ms={(time.monotonic() - stop) * 1000:.0f}",
              flush=True)

    # ---------------------------------------------------------- 粘贴

    def _place(self, text: str) -> str | None:
        """主线程: 写剪贴板 → 尽量合成粘贴; 结果与失败原因反映在 HUD。"""
        old = None
        try:
            current = pyperclip.paste()
        except Exception:
            current = None
        old = current if isinstance(current, str) else None
        try:
            pyperclip.copy(text)
        except Exception:
            self._show("剪贴板不可用，请检查系统剪贴板组件。", _MESSAGE_MS)
            return "failure"
        if self._key_ts > self._released_at:
            self._show("已复制，检测到其他按键，请手动粘贴。", _MESSAGE_MS)
            return "copied"
        elif not self._synth_paste():
            self._show("已复制，请手动粘贴。", _MESSAGE_MS)
            return "copied"
        else:
            self._hide()
        if old is not None:
            self._root.after(_CLIPBOARD_RESTORE_MS,
                             lambda: self._restore_clipboard(text, old))

    def _synth_paste(self) -> bool:
        """主线程: 合成 Ctrl+V(macOS Cmd+V); 失败返回 False 走手动粘贴。"""
        try:
            time.sleep(_PASTE_SETTLE)  # 等剪贴板服务接管新内容
            controller = keyboard.Controller()
            modifier = (keyboard.Key.cmd if sys.platform == "darwin"
                        else keyboard.Key.ctrl)
            controller.press(modifier)
            controller.press("v")
            controller.release("v")
            controller.release(modifier)
            return True
        except Exception:
            return False

    def _restore_clipboard(self, text: str, old: str) -> None:
        """主线程: 目标应用取走文字后尽力恢复原剪贴板纯文本。"""
        try:
            if pyperclip.paste() == text:
                pyperclip.copy(old)
        except Exception:
            pass


def main() -> int:
    """入口: 校验依赖与凭据, 缺失时提示运行 setup.py, 然后进入听写循环。"""
    if _TK_IMPORT_ERROR is not None:
        sys.stderr.write("缺少 tkinter, 无法启动图形界面; 请安装 python3-tk。\n")
        return 1
    root = tk.Tk()
    root.withdraw()
    try:
        if _DEP_IMPORT_ERROR is not None:
            messagebox.showerror(
                "墨流听写 · 缺少依赖",
                f"缺少依赖 {getattr(_DEP_IMPORT_ERROR, 'name', None) or '组件'}。\n"
                "请先在本目录执行:\npython3 -m pip install -r requirements.txt")
            return 1
        try:
            sf, ds = vault.load_keys()
        except Exception:
            sf, ds = None, None
        if not sf:
            messagebox.showerror(
                "墨流听写 · 未配置",
                "本机凭据管理器中没有硅基流动密钥。\n"
                "请先运行同目录的 setup.py 完成设置后再试\n"
                "(Windows: start.cmd / macOS: start.command / Linux: start.sh)。")
            return 1
        Trace().event("service", status="started")
        if not Dictation(sf, ds, root).run():
            return 1
    finally:
        root.destroy()
    return 0


if __name__ == "__main__":
    sys.exit(main())
