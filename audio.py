"""Push-to-Talk 麦克风录音: parec 后台采集, 内存 WAV, 零落盘。

仅依赖 Python3 标准库与系统命令 ``parec``(pulseaudio-utils 提供; PipeWire
桌面经 pipewire-pulse 兼容层时 ``parec`` 同样可用)。

``Recorder()`` 构造即启动 parec 录制默认源(默认麦克风), 16 kHz / 单声道 /
s16le / 低延迟; 单条后台线程持续读取, 全部音频驻留内存, 本模块不写任何文件。

接口
----
    rec = Recorder()                 # 开始录音(默认源, 硬上限 300 s)
    wav: bytes = rec.stop()           # 停止 → 完整 WAV(RIFF)字节; 幂等
    rec.cancel()                      # 停止并丢弃全部音频; 幂等
    rec.duration -> float             # 已录秒数(结束后为终值)
    rec.level -> float                # 实时电平 0..1(最近约 50 ms PCM 的
                                      # 峰值归一化; 停录/取消/停更>150 ms 归零)
    rec.timed_out -> bool             # 是否因 300 s 上限自动停止
    rec.is_recording -> bool         # 是否仍在录
    has_speech(wav) -> bool           # 本地语音门(移植 windows/Microphone.cs
                                      # 的 HasSpeech): 整段静音/弱噪/单击返
                                      # 回 False, 轻声短词照常通过
    with Recorder() as rec: ...       # 异常退出自动 cancel()

构造参数: Recorder(device=None, max_seconds=300.0, latency_msec=5)
    device        PulseAudio 源名; None = 默认源, 即由 parec 读取
                  ``PULSE_SOURCE`` 环境变量或系统默认源(main.py 依赖
                  ``PULSE_SOURCE`` 指定所选默认音频输入设备/麦克风,
                  默认勿传本参数)。
    max_seconds   录音硬上限; 到点自动停止并回收进程, 事后 stop() 仍可取回
                  已录部分(timed_out=True)。
    latency_msec  传给 parec 的目标延迟(ms), 数值越小延迟越低。

行为要点
--------
- stop(): 请求停止 → SIGTERM parec → 吸干管道尾巴(至多 0.5 s) → 回收进程
  → 内存拼 WAV 返回; 重复调用返回同一份 bytes。
- stop()/cancel() 内部互斥, 可安全并发; 竞争时 cancel() 优先; stop() 成功
  返回后 cancel() 为无操作。
- 构造失败(缺 parec 等)抛 RuntimeError; 录音失败且无任何数据时 stop()
  抛 RuntimeError, 附 parec stderr 末尾(至多 2 KiB)诊断。
- 峰值内存 ≈ 2 × max_seconds × 32000 B/s(PCM 缓冲 + WAV 拷贝), 收尾即释放。

风险与限制
----------
- 需要系统有 parec、可用的 pulse 兼容服务及麦克风权限; 不满足时 stop() 抛错。
- 默认源被静音/拔出时, 可能得到 0 帧空 WAV(合法 WAV, 下游按空音频处理)。
- 自动停止精度约 ±0.05 s(读线程轮询粒度)。
- 宿主进程被 SIGKILL 时, parec 写管道遇 EPIPE 自行退出, 不会永久残留;
  正常路径由读线程统一 terminate/kill/wait 回收, 不留僵尸进程。
"""

from __future__ import annotations

import array
import io
import math
import os
import selectors
import subprocess
import sys
import threading
import time
import wave

__all__ = ["Recorder", "has_speech"]

_SAMPLE_RATE = 16000
_CHANNELS = 1
_SAMPLE_WIDTH = 2                          # s16le
_FRAME_BYTES = _CHANNELS * _SAMPLE_WIDTH   # 2 字节/帧
_MAX_SECONDS = 300.0
_LATENCY_MSEC = 5                          # 低延迟
_CHUNK = 4096
_POLL_INTERVAL = 0.05                      # 读线程轮询粒度(s)
_DRAIN_WAIT = 0.5                          # stop 后吸干管道上限(s)
_REAP_TIMEOUT = 2.0
_API_WAIT = 10.0                           # stop/cancel 等收尾上限(s)
_STDERR_KEEP = 2048                        # 仅保留 stderr 末尾诊断
_LEVEL_WINDOW_BYTES = 1600                 # 电平窗口 ~50 ms(16 kHz s16le 单声道)
_LEVEL_STALE_SEC = 0.15                    # PCM 停更超过该秒数电平归零

# ---- 本地语音门 has_speech(移植 windows/Microphone.cs 的 HasSpeech) ----
_SPEECH_FRAME_MS = 20                                            # 分析帧长(ms)
_SPEECH_FRAME_SAMPLES = _SAMPLE_RATE * _SPEECH_FRAME_MS // 1000  # 320 样本/帧
_SPEECH_FRAME_BYTES = _SPEECH_FRAME_SAMPLES * _FRAME_BYTES       # 640 字节/帧
_SPEECH_RMS_GATE = 0.0035     # 起始门槛 ≈ -49 dBFS: 起段帧须达到
_SPEECH_HOLD_GATE = 0.0016    # 保持门 ≈ -56 dBFS: 起段后弱帧续段不断链(滞回)
_SPEECH_MIN_FRAMES = 4        # 连续 4 帧(80 ms)成段才判语音: 单击瞬态不足
_SPEECH_STRONG_FRAMES = 3     # 段内最近 4 帧至少 3 帧达起始门槛: 防弱能量成段


def _stderr_note(tail: bytes) -> str:
    text = tail.decode("utf-8", "replace").strip() if tail else ""
    if not text:
        return ""
    return "; stderr: " + text[-_STDERR_KEEP:]


def _make_wav(frames: bytes) -> bytes:
    """PCM(s16le/16k/mono) → 完整 WAV 字节, 全程内存。"""
    odd = len(frames) % _FRAME_BYTES
    if odd:  # 防御性截齐整帧(正常字节流不会出现半帧)
        frames = frames[:-odd]
    bio = io.BytesIO()
    with wave.open(bio, "wb") as w:
        w.setnchannels(_CHANNELS)
        w.setsampwidth(_SAMPLE_WIDTH)
        w.setframerate(_SAMPLE_RATE)
        w.writeframes(frames)
    return bio.getvalue()


if hasattr(math, "sumprod"):  # Python 3.12+: 帧内平方和整数精确, 全程 C 速度
    def _sum_squares(samples) -> int:
        return math.sumprod(samples, samples)
else:  # Python < 3.12 兜底: 逐项平方累加, 整数同样精确
    def _sum_squares(samples) -> int:
        return sum(value * value for value in samples)


def _locate_pcm(wav):
    """定位 WAV 的 ``data`` 块 → (起始偏移, 字节长度); 无法定位返回 None。

    校验 RIFF/WAVE 头后按块扫描(Recorder 产出的固定 44 字节头是本扫描的
    特例), ``data`` 尺寸夹取到实际边界并按偶数字节截断; 过短/非 WAV 布局/
    负尺寸/无 data 块一律返回 None。移植 windows/Microphone.cs 的
    TryLocatePcm, 入参须为 bytes/bytearray。
    """
    if len(wav) < 44 or wav[0:4] != b"RIFF" or wav[8:12] != b"WAVE":
        return None
    position = 12                                     # RIFF 头之后逐块扫描
    while position + 8 <= len(wav):
        size = int.from_bytes(wav[position + 4:position + 8],
                              "little", signed=True)
        if wav[position:position + 4] == b"data":
            start = position + 8
            available = len(wav) - start
            if size < 0 or size > available:
                size = available                      # 异常长度夹取
            length = size & ~1                        # PCM16 按偶数字节
            return (start, length) if length > 0 else None
        if size < 0:
            return None                               # 负长度: 损坏布局
        nxt = position + 8 + size + (size & 1)        # 块按 2 字节对齐推进
        if nxt <= position:
            return None                               # 无推进防御
        position = nxt
    return None


def has_speech(wav: bytes) -> bool:
    """本地语音门: 判断 WAV(Recorder.stop() 产出)是否含语音能量。

    移植 windows/Microphone.cs 的 HasSpeech(windows/Program.cs 在提交识别
    前调用, windows/tests/Silence.cs 为离线用例, test_speech.py 逐条移植):
    20 ms 一帧, 帧内去直流(方差 = 平方均值 - 均值², 消掉廉价声卡的直流偏
    置)后算 RMS; 起始帧须过 ``_SPEECH_RMS_GATE`` 起段, 段内后续帧只要不
    低于更低的 ``_SPEECH_HOLD_GATE`` 即不断链(滞回), 连续
    ``_SPEECH_MIN_FRAMES`` 帧且其中最近 4 帧至少 ``_SPEECH_STRONG_FRAMES``
    帧达起始门槛才返回 True——整段静音/弱噪止于门槛之下, 单击等瞬态撑不满
    连续段, 轻声短词的帧间强弱起伏由保持门兜住不至断链丢失。

    ``wav`` 为 None/过短/非 WAV 布局/空数据时返回 False; 对任何输入不抛
    异常。
    """
    if wav is None:
        return False
    if not isinstance(wav, (bytes, bytearray)):
        try:
            wav = bytes(wav)              # memoryview 等按值转 bytes
        except (TypeError, ValueError):
            return False
    located = _locate_pcm(wav)
    if located is None:
        return False
    start, length = located
    samples = array.array("h", wav[start:start + length])
    if sys.byteorder != "little":
        samples.byteswap()

    frames = len(samples) // _SPEECH_FRAME_SAMPLES    # 尾部不足 20 ms 残帧丢弃
    run = 0        # 当前连续段长: 段首过起始门, 后续帧过保持门
    strong = 0     # 最近 _SPEECH_MIN_FRAMES 帧中达起始门槛的帧数
    recent = 0     # 各帧 hot 标志滑窗(低位最新), 供 strong 增量维护
    mask = (1 << _SPEECH_MIN_FRAMES) - 1
    for frame in range(frames):
        chunk = samples[frame * _SPEECH_FRAME_SAMPLES:
                        (frame + 1) * _SPEECH_FRAME_SAMPLES]
        # 单遍累积样本和与平方和: 方差 = 平方均值 - 均值², 恰为去直流后的
        # 均方值, 开方即 RMS(与 Microphone.cs 的整数累加/双精度降维一致)。
        mean = sum(chunk) / _SPEECH_FRAME_SAMPLES
        variance = _sum_squares(chunk) / _SPEECH_FRAME_SAMPLES - mean * mean
        if variance < 0.0:
            variance = 0.0                            # 舍入防御
        rms = math.sqrt(variance) / 32768.0
        if rms < _SPEECH_HOLD_GATE or (run == 0 and rms < _SPEECH_RMS_GATE):
            run = strong = recent = 0                 # 断链: 段统计全部清零
            continue
        hot = 1 if rms >= _SPEECH_RMS_GATE else 0
        strong += hot - (recent >> (_SPEECH_MIN_FRAMES - 1))  # 滑出窗口的旧帧
        recent = ((recent << 1) | hot) & mask
        run += 1
        if run >= _SPEECH_MIN_FRAMES and strong >= _SPEECH_STRONG_FRAMES:
            return True
    return False


class Recorder:
    """parec 后台录音器: 构造即录, stop() 收 WAV, cancel() 丢弃, 300 s 自停。

    线程模型: 单条后台线程(_reader)独占子进程管道与 PCM 缓冲, 并负责子进程
    的终止与回收; stop()/cancel() 只设事件并等收尾, 内部互斥, 可并发调用。
    """

    def __init__(self, device=None, max_seconds: float = _MAX_SECONDS,
                 latency_msec: int = _LATENCY_MSEC) -> None:
        if max_seconds <= 0:
            raise ValueError("max_seconds 必须为正数")
        if latency_msec <= 0:
            raise ValueError("latency_msec 必须为正数")

        self._max_seconds = float(max_seconds)
        self._cmd = [
            "parec",
            "--format=s16le",
            "--rate=%d" % _SAMPLE_RATE,
            "--channels=%d" % _CHANNELS,
            "--latency-msec=%d" % int(latency_msec),
        ]
        if device:
            self._cmd += ["--device", str(device)]

        self._lock = threading.Lock()       # 保护 _buf / _stderr_tail
        self._api_lock = threading.Lock()   # 串行化 stop()/cancel()
        self._stop_req = threading.Event()
        self._cancel_req = threading.Event()
        self._done = threading.Event()      # 读线程收尾完成, 结果就绪
        self._proc: subprocess.Popen | None = None
        self._thread: threading.Thread | None = None
        self._buf = bytearray()
        self._stderr_tail = bytearray()
        self._last_pcm: float | None = None  # 最近一次 PCM 到达时刻(level 属性用)
        self._result: bytes | None = None
        self._error: str | None = None
        self._timed_out = False
        self._cancelled = False
        self._stop_taken = False
        self._duration_frames = 0

        try:
            self._proc = subprocess.Popen(
                self._cmd,
                stdin=subprocess.DEVNULL,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                bufsize=0,  # 用 os.read 直读管道 fd, 不经缓冲层
            )
        except FileNotFoundError as exc:
            raise RuntimeError(
                "未找到 parec 命令: 请安装 pulseaudio-utils"
                "(PipeWire 需 pipewire-pulse 兼容层)"
            ) from exc
        except OSError as exc:
            raise RuntimeError(f"启动 parec 失败: {exc}") from exc

        try:
            self._thread = threading.Thread(
                target=self._reader, name="RecorderReader", daemon=True
            )
            self._thread.start()
        except BaseException:
            self._reap_proc()
            raise

    # ------------------------------------------------------------ 公开接口

    def stop(self) -> bytes:
        """停止录音, 返回完整 WAV 字节(16 kHz / mono / s16le, 内存构造)。

        幂等: 重复调用返回同一份 bytes。已被 cancel() 或录音失败且无数据时
        抛 RuntimeError; 300 s 上限自动停止后调用, 返回已录的部分。
        """
        with self._api_lock:
            self._stop_req.set()
            self._wait_reader()
            if self._cancelled:
                raise RuntimeError("录音已被 cancel() 丢弃, 无数据可用")
            if self._result is None:
                raise RuntimeError(self._error or "无音频数据可用")
            self._stop_taken = True
            return self._result

    def cancel(self) -> None:
        """停止录音并丢弃全部音频(幂等); 之后 stop() 将抛 RuntimeError。"""
        with self._api_lock:
            self._cancel_req.set()
            self._stop_req.set()
            self._wait_reader()
            if not self._stop_taken and not self._cancelled:
                # 读线程可能已因超时/EOF 自行收尾: 就地作废尚未取走的结果
                self._cancelled = True
                self._result = None
                self._duration_frames = 0
                with self._lock:
                    self._buf.clear()

    @property
    def duration(self) -> float:
        """已录时长(秒); 结束后为最终值。"""
        if self._done.is_set():
            return self._duration_frames / _SAMPLE_RATE
        with self._lock:
            return (len(self._buf) // _FRAME_BYTES) / _SAMPLE_RATE

    @property
    def level(self) -> float:
        """实时录音电平(0.0~1.0, 线程安全只读)。

        取锁内快照的最近约 50 ms PCM(尾部 1600 字节)计算绝对峰值, 除以
        32768 归一化; 已停止(stop/cancel/超时/EOF 收尾, ``_done`` 置位)
        或 PCM 停更超过 150 ms 时精确返回 0.0, 不残留旧值。只读缓冲
        尾部、不改任何录音与 stop/cancel 行为; 无数据/半帧截齐按空处理。
        """
        if self._done.is_set():
            return 0.0
        now = time.monotonic()
        with self._lock:
            stamp = self._last_pcm
            if stamp is None or now - stamp > _LEVEL_STALE_SEC:
                return 0.0
            end = len(self._buf) // _FRAME_BYTES * _FRAME_BYTES
            tail = bytes(self._buf[max(0, end - _LEVEL_WINDOW_BYTES):end])
        if not tail:
            return 0.0
        samples = array.array("h", tail)
        if sys.byteorder != "little":
            samples.byteswap()
        return max(abs(min(samples)), max(samples)) / 32768.0

    @property
    def is_recording(self) -> bool:
        """录音是否仍在进行(尚未停止/取消/超时)。"""
        return not self._done.is_set()

    @property
    def timed_out(self) -> bool:
        """是否因达到 max_seconds(默认 300 s)上限而自动停止。"""
        return self._timed_out

    def __enter__(self) -> Recorder:
        return self

    def __exit__(self, exc_type, exc, tb) -> bool:
        if not self._done.is_set():
            self.cancel()
        return False

    # ------------------------------------------------------------ 内部实现

    def _wait_reader(self) -> None:
        """等读线程收尾; 极端卡死时强杀子进程兜底, 防永久挂起。"""
        if not self._done.wait(_API_WAIT):
            try:
                self._proc.kill()
            except Exception:
                pass
            self._done.wait(_REAP_TIMEOUT)
            if not self._done.is_set() and self._error is None:
                self._error = "录音线程未能正常收尾"
        if self._thread is not None and threading.current_thread() is not self._thread:
            self._thread.join(timeout=_REAP_TIMEOUT)

    def _reader(self) -> None:
        """后台读线程: 读 stdout 累积 PCM, 响应停止/取消/超时, 回收子进程。"""
        proc = self._proc
        sel = selectors.DefaultSelector()
        reason = "eof"
        try:
            sel.register(proc.stdout.fileno(), selectors.EVENT_READ, "out")
            sel.register(proc.stderr.fileno(), selectors.EVENT_READ, "err")
            deadline = time.monotonic() + self._max_seconds
            while True:
                if self._stop_req.is_set():
                    reason = "cancel" if self._cancel_req.is_set() else "stop"
                    break
                if time.monotonic() >= deadline:
                    reason = "timeout"
                    self._timed_out = True
                    break
                eof = False
                for key, _mask in sel.select(timeout=_POLL_INTERVAL):
                    try:
                        data = os.read(key.fd, _CHUNK)
                    except OSError:
                        data = b""
                    if key.data == "err":
                        if data:
                            with self._lock:
                                self._stderr_tail += data
                                del self._stderr_tail[:-_STDERR_KEEP]
                        else:  # stderr 已关: 注销, 避免空转
                            try:
                                sel.unregister(key.fd)
                            except (KeyError, ValueError, OSError):
                                pass
                    else:
                        if data:
                            with self._lock:
                                self._buf += data
                                self._last_pcm = time.monotonic()
                        else:
                            eof = True
                if eof:
                    reason = "eof"
                    break

            if reason in ("stop", "timeout"):
                if proc.poll() is None:
                    try:
                        proc.terminate()
                    except OSError:
                        pass
                self._drain(sel)
            self._reap_proc()

            with self._lock:
                frames = bytes(self._buf)
                tail = bytes(self._stderr_tail)
            rc = proc.returncode

            if reason == "cancel" or self._cancel_req.is_set():
                self._cancelled = True
                self._result = None
                self._duration_frames = 0
                with self._lock:
                    self._buf.clear()
            else:
                if reason == "eof":
                    if rc not in (None, 0):
                        self._error = f"parec 异常退出, 退出码 {rc}" + _stderr_note(tail)
                    elif not frames:
                        self._error = "parec 未返回任何音频数据" + _stderr_note(tail)
                if self._error is not None and not frames:
                    self._result = None
                    self._duration_frames = 0
                    with self._lock:
                        self._buf.clear()
                else:
                    self._result = _make_wav(frames)
                    self._duration_frames = len(frames) // _FRAME_BYTES
                    with self._lock:
                        self._buf.clear()
        except BaseException as exc:  # 线程内兜底, 不让对象停留半死态
            if self._error is None:
                self._error = f"录音线程内部异常: {exc!r}"
            self._result = None
            try:
                self._reap_proc()
            except Exception:
                pass
        finally:
            try:
                sel.close()
            except Exception:
                pass
            self._done.set()

    def _drain(self, sel: selectors.BaseSelector) -> None:
        """terminate 之后把管道里残留的音频吸干(至多 _DRAIN_WAIT 秒)。"""
        proc = self._proc
        end = time.monotonic() + _DRAIN_WAIT
        while time.monotonic() < end:
            events = sel.select(timeout=0.02)
            if not events:
                if proc.poll() is not None:
                    return  # 进程已死且管道已空
                continue
            for key, _mask in events:
                try:
                    data = os.read(key.fd, _CHUNK)
                except OSError:
                    return
                if key.data == "out":
                    if data:
                        with self._lock:
                            self._buf += data
                            self._last_pcm = time.monotonic()
                    else:
                        return  # EOF: 已吸干
                elif data:
                    with self._lock:
                        self._stderr_tail += data
                        del self._stderr_tail[:-_STDERR_KEEP]

    def _reap_proc(self) -> None:
        """确保子进程终止并被 wait(不留僵尸), 关闭管道; 可重入。"""
        proc = self._proc
        if proc is None:
            return
        if proc.poll() is None:
            try:
                proc.terminate()
            except OSError:
                pass
            try:
                proc.wait(timeout=_REAP_TIMEOUT)
            except subprocess.TimeoutExpired:
                try:
                    proc.kill()
                except OSError:
                    pass
                try:
                    proc.wait(timeout=_REAP_TIMEOUT)
                except subprocess.TimeoutExpired:
                    pass
        for stream in (proc.stdout, proc.stderr, proc.stdin):
            try:
                if stream is not None:
                    stream.close()
            except (OSError, ValueError):
                pass
