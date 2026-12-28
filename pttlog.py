#!/usr/bin/env python3
"""pttlog — inkvoice 的 JSONL 追踪日志（仅标准库；禁 Shell、无凭据）。

特性
----
- 仅 Python 标准库；本模块不调用子进程/Shell，不读取任何密钥或凭据。
- 日志位置：平台用户目录，可用环境变量 ``$PTTLOG_DIR`` 覆盖——
  Linux ``$XDG_STATE_HOME/inkvoice/logs``（默认 ``~/.local/state/...``）、
  macOS ``~/Library/Logs/inkvoice``、
  Windows ``%LOCALAPPDATA%\\inkvoice\\logs``。
- 轮转：单文件达到 5 MiB 即轮转，共保留 5 个文件
  （``pttlog.jsonl`` 与 ``pttlog.jsonl.1`` … ``.4``），总量上限约 25 MiB。
- 权限：POSIX 下新建目录 ``0o700``、每个日志文件 ``0o600``；Windows 尽力而为。
- 格式：JSONL——每行一个紧凑 JSON 对象（键排序、UTF-8、换行结尾）。
- 健壮性：``Trace`` 线程安全（内部锁）；写入 I/O 失败一律吞掉不抛出，
  失败计数记在 ``PTTLog.io_errors``——日志绝不打断业务流程。

阶段（stage）约定
-----------------
仅允许 :data:`STAGES`：
``start / record / probe / request / route / paste / end / service``。
未知 stage 一律改记为 ``service`` 并计入 ``dropped``。

字段白名单（防泄密）
--------------------
``Trace().event(stage, **fields)`` 自动附加保留字段（调用方不可覆盖）：

- ``ts``：ISO-8601 UTC 时间戳（毫秒精度，如 ``2026-12-23T08:00:00.123+00:00``）
- ``id``：trace 唯一 id（uuid4 hex；同 trace 的所有事件共享）
- ``seq``：trace 内事件序号，从 1 递增
- ``stage``：阶段名（见上）
- ``elapsed_ms``：距 trace 开始的毫秒数（浮点，3 位小数）

业务字段仅接受 :data:`DEFAULT_ALLOWED_FIELDS` 且逐字段校验（仅枚举/数值）：

- ``status``：``success/failure/cancelled/started/ready/skipped/limited/timeout/copied/silence``
- ``provider``：``siliconflow/bailian/deepseek``
- ``network``：``direct/proxy/unknown``
- ``error``（安全枚举，禁止自由文本/异常消息）：
  ``timeout/http/network/microphone/paste/record/empty``
- ``http``：整数 0–599（0 = 未收到响应）
- ``*_ms``：``record_ms/probe_ms/wait_ms/api_ms/connect_ms/send_ms/ttfb_ms/
  paste_ms/total_ms/audio_ms/release_ms``，非负有限数值（毫秒，3 位小数）

白名单之外或校验失败的字段连同值直接丢弃，仅累计 ``dropped`` 个数；
自定义白名单的扩展字段做通用清洗（字符串截断 256 字符、非标量转字符串）。

汇总（stats）
------------
:meth:`PTTLog.stats` 仅统计 ``stage == "end"`` 的事件：

- 按 ``status`` 分类：success / failure / cancelled，缺失或非法归入 other；
  ``success_rate = success / (success + copied + failure)``，不计取消；
- 本地静音拦截（``status == "silence"``）单独计数：不计 API 尝试
  （不进 success_rate 分母），也不计 API 延迟（不进 p50/p95）；
- p50/p95 耗时以 ``end.release_ms`` 为主，缺失时回退 ``elapsed_ms``
  （nearest-rank 最近邻位次法）；
- 附 ``by_provider``（siliconflow / bailian / deepseek）分组同口径汇总。

用法
----
    from pttlog import PTTLog, Trace

    log = PTTLog()                       # 平台用户目录；测试可 PTTLog(log_dir=tmp)
    t = log.trace()                      # 或 Trace()（写入默认目录）
    t.event("start", status="started", provider="siliconflow", network="direct")
    t.event("record", record_ms=1200.5)
    t.event("end", status="success", release_ms=2400.0, total_ms=2600.0)

    with log.trace() as t:               # with 退出自动补写 end：
        t.event("start", status="started")   # 正常→success；KeyboardInterrupt→
                                            # cancelled；其它异常→failure（不写异常文本）

CLI
---
    python3 pttlog.py path                       # 打印日志目录与文件路径
    python3 pttlog.py tail  -n 50 --since 10     # 最近 50 行 / 最近 10 分钟
    python3 pttlog.py follow --since 5           # 类 tail -f，轮询新事件
    python3 pttlog.py stats  --since 60          # 按 end 汇总成功/失败 p50/p95
    python3 pttlog.py --dir DIR SUBCMD           # 覆盖目录（默认 $PTTLOG_DIR）

注意
----
- 写入方经内部锁串行化（多 Trace / 多线程共用一个 PTTLog 安全）；
  多进程写同一文件未做互斥，建议单进程写入。
- 读取（tail/stats/follow）在轮转瞬间可能读到不完整窗口，属尽力而为。
"""

from __future__ import annotations

import argparse
import json
import math
import os
import sys
import threading
import time
import uuid
from collections import deque
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any, Callable, Dict, Iterable, Iterator, List, Optional, Union

__all__ = [
    "APP_NAME", "ROTATE_MAX_BYTES", "ROTATE_KEEP_FILES", "FILE_MODE", "DIR_MODE",
    "STAGES", "STAGE_SET", "FALLBACK_STAGE",
    "STATUS_ENUM", "PROVIDER_ENUM", "NETWORK_ENUM", "ERROR_ENUM",
    "DEFAULT_ALLOWED_FIELDS", "RESERVED_FIELDS", "MAX_VALUE_LEN",
    "PTTLog", "Trace", "user_log_dir", "get_default_log", "main",
]

__version__ = "1.0.0"

APP_NAME = "inkvoice"
ROTATE_MAX_BYTES = 5 * 1024 * 1024   # 单文件 5 MiB
ROTATE_KEEP_FILES = 5                # 共保留 5 个文件（当前 + .1–.4）
FILE_MODE = 0o600
DIR_MODE = 0o700
MAX_VALUE_LEN = 256                  # 自定义白名单字段的字符串截断长度

#: 约定的阶段名；未知 stage 记为 FALLBACK_STAGE("service")。
STAGES = ("start", "record", "probe", "request", "route", "paste", "end", "service")
STAGE_SET = frozenset(STAGES)
FALLBACK_STAGE = "service"

#: status 字段安全枚举。
STATUS_ENUM = frozenset({
    "success", "failure", "cancelled", "started",
    "ready", "skipped", "limited", "timeout", "copied",
    "warmup", "probe_timeout", "silence",
})
#: provider 字段安全枚举。
PROVIDER_ENUM = frozenset({"siliconflow", "bailian", "deepseek"})
#: network 字段安全枚举。
NETWORK_ENUM = frozenset({"direct", "proxy", "unknown"})
#: error 字段安全枚举（禁止异常文本/自由字符串入日志）。
ERROR_ENUM = frozenset({
    "timeout", "http", "network", "microphone", "paste", "record", "empty",
})

#: 业务字段白名单（防泄密核心：白名单之外一律丢弃）。
DEFAULT_ALLOWED_FIELDS = frozenset({
    "status", "provider", "network", "error", "http",
    "record_ms", "probe_ms", "wait_ms", "api_ms", "connect_ms", "send_ms",
    "ttfb_ms", "paste_ms", "total_ms", "audio_ms", "release_ms",
})

#: 自动附加的保留字段，event() 的同名参数无效。
RESERVED_FIELDS = frozenset({"ts", "id", "seq", "stage", "elapsed_ms"})


# ---------------------------------------------------------------------------
# 基础工具
# ---------------------------------------------------------------------------

def user_log_dir(app_name: str = APP_NAME) -> Path:
    """返回平台用户日志目录（$PTTLOG_DIR 可覆盖）。"""
    override = os.environ.get("PTTLOG_DIR")
    if override:
        return Path(override).expanduser()
    home = Path.home()
    if sys.platform.startswith("win"):
        base = os.environ.get("LOCALAPPDATA")
        base_dir = Path(base) if base else home / "AppData" / "Local"
        return base_dir / app_name / "logs"
    if sys.platform == "darwin":
        return home / "Library" / "Logs" / app_name
    state = os.environ.get("XDG_STATE_HOME")
    base_dir = Path(state).expanduser() if state else home / ".local" / "state"
    return base_dir / app_name / "logs"


def _now_iso() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds")


def _parse_ts(value: Any) -> Optional[datetime]:
    if not isinstance(value, str):
        return None
    try:
        parsed = datetime.fromisoformat(value)
    except ValueError:
        return None
    return parsed if parsed.tzinfo else parsed.replace(tzinfo=timezone.utc)


def _cutoff(since_minutes: Optional[float]) -> Optional[datetime]:
    if since_minutes is None:
        return None
    minutes = float(since_minutes)
    if not math.isfinite(minutes) or minutes < 0:
        raise ValueError("since_minutes 必须为非负有限分钟数")
    return datetime.now(timezone.utc) - timedelta(minutes=minutes)


def _safe_value(value: Any) -> Any:
    """通用清洗（仅用于自定义白名单扩展字段）：标量保留，其余转截断字符串。"""
    if value is None or isinstance(value, bool) or isinstance(value, int):
        return value
    if isinstance(value, float):
        return value if math.isfinite(value) else repr(value)
    text = value if isinstance(value, str) else str(value)
    return text[:MAX_VALUE_LEN]


def _clean_field(key: str, value: Any) -> Any:
    """白名单字段校验：返回 (是否接受, 清洗后的值)。"""
    if key == "status":
        return isinstance(value, str) and value in STATUS_ENUM, value
    if key == "provider":
        return isinstance(value, str) and value in PROVIDER_ENUM, value
    if key == "network":
        return isinstance(value, str) and value in NETWORK_ENUM, value
    if key == "error":
        return isinstance(value, str) and value in ERROR_ENUM, value
    if key == "http":
        ok = isinstance(value, int) and not isinstance(value, bool) and 0 <= value <= 599
        return ok, value
    if key.endswith("_ms"):
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            return False, None
        if not math.isfinite(value) or value < 0:
            return False, None
        return True, round(float(value), 3)
    return True, _safe_value(value)


def _try_loads(line: str) -> Optional[Dict[str, Any]]:
    try:
        obj = json.loads(line)
    except ValueError:
        return None
    return obj if isinstance(obj, dict) else None


def _percentile(sorted_values: List[float], percent: int) -> Optional[float]:
    """nearest-rank 百分位：第 ceil(n*percent/100) 个值（整数运算，无浮点误差）。"""
    if not sorted_values:
        return None
    count = len(sorted_values)
    rank = min(max((count * percent + 99) // 100, 1), count)
    return round(float(sorted_values[rank - 1]), 3)


def _duration_of(end_event: Dict[str, Any]) -> Optional[float]:
    """end 事件主要耗时：release_ms 优先，缺失回退 elapsed_ms。"""
    for key in ("release_ms", "elapsed_ms"):
        value = end_event.get(key)
        if (isinstance(value, (int, float)) and not isinstance(value, bool)
                and math.isfinite(value) and value >= 0):
            return float(value)
    return None


# ---------------------------------------------------------------------------
# PTTLog：目录 / 轮转 / 权限 / 读取 / 汇总
# ---------------------------------------------------------------------------

class PTTLog:
    """JSONL 追踪日志：平台用户目录 + 5 MiB×5 轮转 + 0o600 权限。

    I/O 失败从不抛出（计入 :attr:`io_errors`）；写入经内部锁串行化。
    """

    def __init__(self,
                 app_name: str = APP_NAME,
                 log_dir: Optional[Union[str, Path]] = None,
                 *,
                 filename: str = "pttlog.jsonl",
                 max_bytes: int = ROTATE_MAX_BYTES,
                 keep_files: int = ROTATE_KEEP_FILES,
                 allowed_fields: Iterable[str] = DEFAULT_ALLOWED_FIELDS) -> None:
        self.app_name = str(app_name)
        self._dir = (Path(log_dir).expanduser() if log_dir is not None
                     else user_log_dir(self.app_name))
        self._filename = str(filename)
        self.max_bytes = int(max_bytes)
        self.keep_files = max(1, int(keep_files))
        self.allowed_fields = frozenset(allowed_fields)
        self.io_errors = 0                      # 写入失败计数（仅内存）
        self.last_io_error: Optional[str] = None
        self._lock = threading.Lock()
        self._dir_ready = False

    # -- 路径 ------------------------------------------------------------

    @property
    def dir(self) -> Path:
        return self._dir

    @property
    def path(self) -> Path:
        return self._dir / self._filename

    def trace(self,
              trace_id: Optional[str] = None,
              allowed_fields: Optional[Iterable[str]] = None) -> "Trace":
        """创建绑定本日志的 Trace。"""
        fields = (self.allowed_fields if allowed_fields is None
                  else frozenset(allowed_fields))
        return Trace(sink=self._write_event, trace_id=trace_id,
                     allowed_fields=fields)

    # -- 写入（线程安全；I/O 失败不抛）------------------------------------

    def _write_event(self, event: Dict[str, Any]) -> Dict[str, Any]:
        try:
            line = json.dumps(event, ensure_ascii=False, sort_keys=True,
                              separators=(",", ":"), allow_nan=False)
            self._append_line(line)
        except Exception as exc:  # noqa: BLE001 —— 日志绝不打断业务
            self._record_io_error(exc)
        return event

    def _append_line(self, line: str) -> None:
        try:
            with self._lock:
                self._ensure_dir()
                self._rotate_if_full()
                flags = os.O_WRONLY | os.O_CREAT | os.O_APPEND
                fd = os.open(str(self.path), flags, FILE_MODE)
                try:
                    if os.name == "posix":
                        try:
                            os.fchmod(fd, FILE_MODE)
                        except OSError:
                            pass
                    data = (line + "\n").encode("utf-8")
                    while data:
                        written = os.write(fd, data)
                        if not written:
                            raise OSError("os.write wrote 0 bytes")
                        data = data[written:]
                finally:
                    os.close(fd)
        except Exception as exc:  # noqa: BLE001
            self._record_io_error(exc)

    def _record_io_error(self, exc: BaseException) -> None:
        with self._lock:
            self.io_errors += 1
            self.last_io_error = "%s: %s" % (type(exc).__name__, exc)

    def _ensure_dir(self) -> None:
        """须持锁调用；目录惰性创建，仅在自建时收紧为 0o700。"""
        if self._dir_ready:
            return
        fresh = not self._dir.exists()
        self._dir.mkdir(parents=True, exist_ok=True)
        if fresh and os.name == "posix":
            try:
                os.chmod(self._dir, DIR_MODE)
            except OSError:
                pass
        self._dir_ready = True

    # -- 轮转 --------------------------------------------------------------

    def _suffixed(self, index: int) -> Path:
        return self._dir / ("%s.%d" % (self._filename, index))

    def _rotate_if_full(self) -> None:
        """须持锁调用。"""
        try:
            size = self.path.stat().st_size
        except OSError:
            return
        if size >= self.max_bytes:
            self._rotate_locked()

    def _rotate_locked(self) -> None:
        """须持锁调用：current → .1，.i → .i+1，仅保留 keep_files 个文件。"""
        keep = self.keep_files
        if keep < 2:
            try:
                os.remove(self.path)
            except OSError:
                pass
            return
        try:
            os.remove(self._suffixed(keep - 1))   # 最旧备份
        except OSError:
            pass
        for index in range(keep - 2, 0, -1):
            src = self._suffixed(index)
            if src.exists():
                os.replace(src, self._suffixed(index + 1))
        if self.path.exists():
            os.replace(self.path, self._suffixed(1))

    def rotate(self) -> None:
        """立即轮转（公开接口；I/O 失败同样不抛）。"""
        try:
            with self._lock:
                self._rotate_locked()
        except Exception as exc:  # noqa: BLE001
            self._record_io_error(exc)

    # -- 读取 --------------------------------------------------------------

    def _files_oldest_first(self) -> List[Path]:
        prefix = self._filename + "."
        numbered = []
        try:
            entries = list(self._dir.iterdir())
        except OSError:
            entries = []
        for entry in entries:
            name = entry.name
            if name.startswith(prefix) and name[len(prefix):].isdigit():
                numbered.append((int(name[len(prefix):]), entry))
        numbered.sort(key=lambda item: item[0], reverse=True)
        files = [entry for _, entry in numbered]
        if self.path.exists():
            files.append(self.path)
        return files

    def iter_events(self) -> Iterator[Dict[str, Any]]:
        """按时间顺序迭代全部保留文件中的事件；跳过空行/损坏行。"""
        for path in self._files_oldest_first():
            try:
                handle = path.open("r", encoding="utf-8")
            except OSError:
                continue
            with handle:
                for raw in handle:
                    line = raw.strip()
                    if not line:
                        continue
                    event = _try_loads(line)
                    if event is not None:
                        yield event

    def tail(self, n: int = 20,
             since_minutes: Optional[float] = None) -> List[str]:
        """返回最近 n 行原始 JSONL（可按“最近 MIN 分钟”过滤 ts）。"""
        n = max(0, int(n))
        if n == 0:
            return []
        cutoff = _cutoff(since_minutes)
        kept = deque(maxlen=n)
        for path in self._files_oldest_first():
            try:
                handle = path.open("r", encoding="utf-8")
            except OSError:
                continue
            with handle:
                for raw in handle:
                    line = raw.rstrip("\r\n")
                    if not line.strip():
                        continue
                    if cutoff is not None:
                        event = _try_loads(line)
                        if event is None:
                            continue
                        ts = _parse_ts(event.get("ts"))
                        if ts is None or ts < cutoff:
                            continue
                    kept.append(line)
        return list(kept)

    # -- 汇总 --------------------------------------------------------------

    def stats(self, since_minutes: Optional[float] = None) -> Dict[str, Any]:
        """按 stage=="end" 汇总：success/failure/cancelled/silence/other、
        success_rate、p50/p95（release_ms 优先，回退 elapsed_ms；silence 不计
        API 尝试与延迟）、by_provider。"""
        cutoff = _cutoff(since_minutes)
        ends: List[Dict[str, Any]] = []
        for event in self.iter_events():
            if event.get("stage") != "end":
                continue
            if cutoff is not None:
                ts = _parse_ts(event.get("ts"))
                if ts is None or ts < cutoff:
                    continue
            ends.append(event)
        result = _summarize(ends)
        result["window_minutes"] = since_minutes
        by_provider: Dict[str, List[Dict[str, Any]]] = {}
        for event in ends:
            name = event.get("provider")
            if name in PROVIDER_ENUM:
                by_provider.setdefault(name, []).append(event)
        result["by_provider"] = {
            name: _summarize(group) for name, group in sorted(by_provider.items())
        }
        return result


def _summarize(ends: List[Dict[str, Any]]) -> Dict[str, Any]:
    counts = {"success": 0, "failure": 0, "cancelled": 0, "copied": 0,
              "silence": 0, "other": 0}
    durations: List[float] = []
    for event in ends:
        status = event.get("status")
        if status in ("success", "failure", "cancelled", "copied", "silence"):
            counts[status] += 1
        else:
            counts["other"] += 1
        duration = _duration_of(event)
        # silence 未调用 API，release_ms 不代表接口延迟，不计入 p50/p95。
        if duration is not None and status in ("success", "failure", "copied"):
            durations.append(duration)
    durations.sort()
    total = len(ends)
    attempts = counts["success"] + counts["copied"] + counts["failure"]
    return {
        "traces": total,
        "success": counts["success"],
        "failure": counts["failure"],
        "cancelled": counts["cancelled"],
        "copied": counts["copied"],
        "silence": counts["silence"],
        "other": counts["other"],
        "success_rate": round(counts["success"] / attempts, 4) if attempts else None,
        "p50_ms": _percentile(durations, 50),
        "p95_ms": _percentile(durations, 95),
    }


# ---------------------------------------------------------------------------
# Trace：单次调用追踪（线程安全；I/O 失败不抛）
# ---------------------------------------------------------------------------

class Trace:
    """一次按键/任务的事件流；同 trace 共享 ``id``。

    用法：``Trace()``（默认目录）或 ``PTTLog.trace()``；
    ``event(stage, **fields)`` 返回实际落盘内容的事件 dict；
    ``end(status, **fields)`` 与上下文管理器退出自动补写收尾事件。
    """

    def __init__(self,
                 sink: Optional[Callable[[Dict[str, Any]], Any]] = None,
                 trace_id: Optional[str] = None,
                 allowed_fields: Iterable[str] = DEFAULT_ALLOWED_FIELDS) -> None:
        self._sink = (sink if sink is not None
                      else get_default_log()._write_event)
        self.id = str(trace_id)[:64] if trace_id else uuid.uuid4().hex
        self.allowed_fields = frozenset(allowed_fields)
        self.errors = 0            # sink 调用失败次数（内存计数，不落盘）
        self._t0 = time.perf_counter()
        self._seq = 0
        self._ended = False
        self._lock = threading.Lock()

    def event(self, stage: str, /, **fields: Any) -> Dict[str, Any]:
        """追加事件；未知 stage 记为 service，白名单外/校验失败字段丢弃。"""
        with self._lock:
            stage_text = stage if isinstance(stage, str) else str(stage)
            dropped = 0
            if stage_text not in STAGE_SET:
                stage_text = FALLBACK_STAGE
                dropped += 1
            self._seq += 1
            event: Dict[str, Any] = {
                "id": self.id,
                "seq": self._seq,
                "stage": stage_text,
                "ts": _now_iso(),
                "elapsed_ms": round((time.perf_counter() - self._t0) * 1000.0, 3),
            }
            for key, value in fields.items():
                if key in self.allowed_fields and key not in RESERVED_FIELDS:
                    accepted, cleaned = _clean_field(key, value)
                    if accepted:
                        event[key] = cleaned
                    else:
                        dropped += 1
                else:
                    dropped += 1
            if dropped:
                event["dropped"] = dropped
            try:
                self._sink(event)
            except Exception:  # noqa: BLE001 —— I/O 失败不抛
                self.errors += 1
            if stage_text == "end":
                self._ended = True
            return event

    def end(self, status: str = "success", **fields: Any) -> Dict[str, Any]:
        """写收尾事件（stats 依据 stage=="end" 汇总）。"""
        return self.event("end", status=status, **fields)

    def __enter__(self) -> "Trace":
        return self

    def __exit__(self, exc_type, exc_val, exc_tb) -> bool:
        """with 退出自动补写 end：正常 success；中断 cancelled；异常 failure。
        异常类型/文本不在安全枚举内，一律不落盘。"""
        if not self._ended:
            if exc_val is None:
                self.end("success")
            elif isinstance(exc_val, (KeyboardInterrupt, SystemExit)):
                self.end("cancelled")
            else:
                self.end("failure")
        return False


# ---------------------------------------------------------------------------
# 默认实例（Trace() 无参时使用；线程安全）
# ---------------------------------------------------------------------------

_DEFAULT_LOG: Optional[PTTLog] = None
_DEFAULT_LOCK = threading.Lock()


def get_default_log() -> PTTLog:
    """进程级默认 PTTLog（平台用户目录；受 $PTTLOG_DIR 影响）。"""
    global _DEFAULT_LOG
    if _DEFAULT_LOG is None:
        with _DEFAULT_LOCK:
            if _DEFAULT_LOG is None:
                _DEFAULT_LOG = PTTLog()
    return _DEFAULT_LOG


# ---------------------------------------------------------------------------
# CLI：path / tail / follow / stats（--since 分钟）
# ---------------------------------------------------------------------------

def _minutes(text: str) -> float:
    try:
        value = float(text)
    except ValueError:
        raise argparse.ArgumentTypeError("无效分钟数: %r" % (text,))
    if not math.isfinite(value) or value < 0:
        raise argparse.ArgumentTypeError("分钟数必须为非负有限数: %r" % (text,))
    return value


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="pttlog",
        description="inkvoice JSONL 追踪日志（仅标准库；不含任何凭据）")
    parser.add_argument("--dir", default=None, metavar="DIR",
                        help="日志目录覆盖（默认 $PTTLOG_DIR 或平台用户目录）")
    parser.add_argument("--pretty", action="store_true", help="中文摘要与本地时间")
    sub = parser.add_subparsers(dest="command", metavar="{path,tail,follow,stats}")
    sub.required = True

    sub.add_parser("path", help="打印日志目录与文件路径")

    p_tail = sub.add_parser("tail", help="输出最近事件")
    p_tail.add_argument("-n", "--lines", type=int, default=20, metavar="N",
                        help="输出行数（默认 20）")
    p_tail.add_argument("--since", type=_minutes, default=None, metavar="MIN",
                        help="仅显示最近 MIN 分钟内的事件")

    p_follow = sub.add_parser("follow", help="持续输出新事件（类 tail -f）")
    p_follow.add_argument("-n", "--lines", type=int, default=10, metavar="N",
                          help="起始回看行数（默认 10）")
    p_follow.add_argument("--since", type=_minutes, default=None, metavar="MIN",
                          help="起始回看仅含最近 MIN 分钟内的事件")

    p_stats = sub.add_parser(
        "stats", help="按 end 事件汇总 success/failure/cancelled 与 p50/p95")
    p_stats.add_argument("--since", type=_minutes, default=None, metavar="MIN",
                         help="仅统计最近 MIN 分钟内的事件")
    return parser


_LABELS = {
    "warmup":"空闲后立即探测", "probe_timeout":"探测超时",
    "service":"服务", "start":"按键", "record":"录音", "probe":"探测", "request":"转写",
    "route":"选路", "paste":"输入", "end":"结束", "success":"成功", "failure":"失败",
    "cancelled":"取消", "started":"开始", "ready":"就绪", "skipped":"跳过", "limited":"限流",
    "timeout":"超时", "copied":"仅复制", "silence":"静音拦截", "direct":"直连", "proxy":"代理", "unknown":"路由未知",
    "siliconflow":"硅基流动", "bailian":"阿里云百炼", "deepseek":"DeepSeek", "network":"网络错误", "http":"接口错误",
    "microphone":"麦克风不可用", "empty":"无识别结果"
}


def _brief(line):
    event = _try_loads(line)
    if not isinstance(event, dict):
        return "跳过损坏日志"
    ts = _parse_ts(event.get("ts"))
    parts = [ts.astimezone().strftime("%m-%d %H:%M:%S.%f")[:-3] if ts else "-",
             str(event.get("id", ""))[:8]]
    if event.get("stage") == "route" and event.get("status") == "limited":
        return "  ".join(parts + ["硅基流动 HTTP 429 → " + _LABELS.get(event.get("provider"), "备用平台")])
    if event.get("stage") == "route" and event.get("provider") == "deepseek":
        if event.get("status") == "timeout":
            return "  ".join(parts + ["正式识别等待满 2 秒 → 并发启动 DeepSeek"])
        if event.get("status") == "probe_timeout":
            return "  ".join(parts + ["探测超时 → 启用 DeepSeek"])
    for k in ("stage", "provider", "network", "status", "error"):
        if k == "error" and event.get("error") == event.get("status"):
            continue
        if k in event:
            parts.append(_LABELS.get(str(event[k]), "?"))
    if "http" in event:
        parts.append("HTTP " + str(event["http"]))
    for k, label in (("record","录音"), ("audio","封装"), ("probe","探测"), ("wait","等待"),
                     ("connect","建连"), ("send","发送"), ("ttfb","等响应"), ("api","接口"),
                     ("paste","输入"), ("release","松键后"), ("total","总计")):
        v = event.get(k + "_ms")
        if isinstance(v, (float, int)):
            parts.append(f"{label} {v:.0f}ms")
    return "  ".join(parts)


def _report(name, data):
    rate = data["success_rate"]
    print(f'{name}  共 {data["traces"]} 条  成功 {data["success"]}  仅复制 {data["copied"]}  '
          f'失败 {data["failure"]}  取消 {data["cancelled"]}  静音拦截 {data["silence"]}')
    if rate is not None:
        print(f'  自动输入率 {rate:.1%}（不含取消）')
    if data["p50_ms"] is not None:
        print(f'  松键后耗时：中位数 {data["p50_ms"]:.0f}ms  P95 {data["p95_ms"]:.0f}ms')


def _follow(log: PTTLog,
            n: int,
            since_minutes: Optional[float],
            interval: float = 0.5,
            max_polls: Optional[int] = None,
            out: Optional[Any] = None, pretty: bool = False) -> None:
    """先回看再轮询增量；文件轮转/重建后从头重读。max_polls 仅供测试。"""
    stream = out if out is not None else sys.stdout
    for line in log.tail(n, since_minutes):
        print(_brief(line) if pretty else line, file=stream)
    stream.flush()
    path = log.path
    try:
        stat = path.stat()
        key = (stat.st_dev, stat.st_ino)
        offset = stat.st_size
    except OSError:
        key = None
        offset = 0
    buffer = b""
    polls = 0
    while max_polls is None or polls < max_polls:
        time.sleep(interval)
        polls += 1
        try:
            stat = path.stat()
        except OSError:
            continue
        current = (stat.st_dev, stat.st_ino)
        if current != key or stat.st_size < offset:
            key, offset, buffer = current, 0, b""   # 轮转/重建：从头重读
        if stat.st_size <= offset:
            continue
        with path.open("rb") as handle:
            handle.seek(offset)
            chunk = handle.read()
        offset += len(chunk)
        buffer += chunk
        while b"\n" in buffer:
            raw, buffer = buffer.split(b"\n", 1)
            text = raw.decode("utf-8", "replace").rstrip("\r")
            if text.strip():
                print(_brief(text) if pretty else text, file=stream)
        stream.flush()


def main(argv: Optional[List[str]] = None) -> int:
    args = _build_parser().parse_args(argv)
    log = PTTLog(log_dir=args.dir)
    if args.command == "path":
        print("dir: %s" % log.dir)
        print("file: %s" % log.path)
        return 0
    if args.command == "tail":
        for line in log.tail(args.lines, args.since):
            print(_brief(line) if args.pretty else line)
        return 0
    if args.command == "stats":
        data = log.stats(args.since)
        if args.pretty:
            _report("全部" if args.since is None else f"最近 {args.since:g} 分钟", data)
            for provider, group in data["by_provider"].items():
                _report(_LABELS[provider], group)
        else:
            print(json.dumps(data, ensure_ascii=False, indent=2, sort_keys=True))
        return 0
    if args.command == "follow":
        try:
            _follow(log, args.lines, args.since, pretty=args.pretty)
        except KeyboardInterrupt:
            pass
        return 0
    return 2


if __name__ == "__main__":
    sys.exit(main())
