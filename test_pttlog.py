#!/usr/bin/env python3
"""test_pttlog.py — pttlog 单元测试（仅标准库 unittest；禁 Shell/子进程）。

运行：
    python3 test_pttlog.py
    python3 -m unittest test_pttlog -v
"""

import io
import json
import os
import sys
import tempfile
import threading
import time
import unittest
from contextlib import redirect_stderr, redirect_stdout
from datetime import datetime, timedelta, timezone
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))

import pttlog
from pttlog import PTTLog, Trace


def _iso(moment):
    return moment.isoformat(timespec="milliseconds")


def _hours_ago(hours):
    return datetime.now(timezone.utc) - timedelta(hours=hours)


class PttlogTestCase(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="pttlog-test-")
        self.addCleanup(tmp.cleanup)
        self.dir = Path(tmp.name)
        self.log = PTTLog(log_dir=self.dir)

    def _read_text(self):
        if self.log.path.exists():
            return self.log.path.read_text(encoding="utf-8")
        return ""

    def _append_raw(self, event):
        """直接追加原始事件行（绕过白名单，模拟历史/外部数据）。"""
        self.log.dir.mkdir(parents=True, exist_ok=True)
        with self.log.path.open("a", encoding="utf-8") as handle:
            handle.write(json.dumps(event, ensure_ascii=False, sort_keys=True) + "\n")

    def _end(self, trace_id, status="success", release_ms=None, elapsed_ms=None,
             provider=None, network=None, error=None, ts=None):
        event = {"id": trace_id, "seq": 9, "stage": "end",
                 "ts": ts if ts is not None else pttlog._now_iso()}
        if status is not None:
            event["status"] = status
        if release_ms is not None:
            event["release_ms"] = release_ms
        if elapsed_ms is not None:
            event["elapsed_ms"] = elapsed_ms
        if provider is not None:
            event["provider"] = provider
        if network is not None:
            event["network"] = network
        if error is not None:
            event["error"] = error
        self._append_raw(event)


class TestDefaults(unittest.TestCase):
    def test_rotation_and_mode_constants(self):
        self.assertEqual(pttlog.ROTATE_MAX_BYTES, 5 * 1024 * 1024)
        self.assertEqual(pttlog.ROTATE_KEEP_FILES, 5)
        self.assertEqual(pttlog.FILE_MODE, 0o600)
        self.assertEqual(pttlog.DIR_MODE, 0o700)

    def test_stage_convention(self):
        self.assertEqual(pttlog.STAGES,
                         ("start", "record", "probe", "request",
                          "route", "paste", "end", "service"))

    def test_field_whitelist_matches_convention(self):
        expected = {"status", "provider", "network", "error", "http",
                    "record_ms", "probe_ms", "wait_ms", "api_ms", "connect_ms",
                    "send_ms", "ttfb_ms", "paste_ms", "total_ms", "audio_ms",
                    "release_ms"}
        self.assertEqual(set(pttlog.DEFAULT_ALLOWED_FIELDS), expected)
        for banned in ("api_key", "token", "secret", "password", "authorization",
                       "prompt", "text", "audio", "key", "url", "message"):
            self.assertNotIn(banned, pttlog.DEFAULT_ALLOWED_FIELDS)

    def test_enums(self):
        self.assertEqual(set(pttlog.STATUS_ENUM),
                         {"success", "failure", "cancelled", "started", "ready",
                          "skipped", "limited", "timeout", "copied", "warmup",
                          "probe_timeout", "silence"})
        self.assertEqual(set(pttlog.PROVIDER_ENUM), {"siliconflow", "bailian", "deepseek"})
        self.assertEqual(set(pttlog.NETWORK_ENUM), {"direct", "proxy", "unknown"})
        self.assertEqual(set(pttlog.ERROR_ENUM),
                         {"timeout", "http", "network", "microphone",
                          "paste", "record", "empty"})


class TestTraceEvents(PttlogTestCase):
    def test_event_auto_fields_and_written_line(self):
        trace = self.log.trace(trace_id="fixed-id")
        first = trace.event("start", status="started", provider="siliconflow",
                            network="direct")
        self.assertEqual(first["id"], "fixed-id")
        self.assertEqual(first["seq"], 1)
        self.assertEqual(first["stage"], "start")
        self.assertEqual(first["status"], "started")
        self.assertEqual(first["provider"], "siliconflow")
        self.assertEqual(first["network"], "direct")
        self.assertTrue(first["ts"].endswith("+00:00"))
        self.assertIsInstance(first["elapsed_ms"], float)
        self.assertGreaterEqual(first["elapsed_ms"], 0.0)
        time.sleep(0.002)
        second = trace.event("end", status="success", release_ms=5.0)
        self.assertEqual(second["seq"], 2)
        self.assertGreaterEqual(second["elapsed_ms"], first["elapsed_ms"])
        lines = self._read_text().splitlines()
        self.assertEqual(len(lines), 2)
        self.assertEqual(json.loads(lines[0]), first)
        self.assertEqual(json.loads(lines[1]), second)

    def test_whitelist_drops_sensitive_fields(self):
        trace = self.log.trace()
        event = trace.event("request", api_key="sk-SUPER-SECRET",
                            Authorization="Bearer xx", prompt="你好世界",
                            http=200)
        self.assertNotIn("api_key", event)
        self.assertNotIn("Authorization", event)
        self.assertNotIn("prompt", event)
        self.assertEqual(event["http"], 200)
        self.assertEqual(event["dropped"], 3)
        text = self._read_text()
        self.assertNotIn("sk-SUPER-SECRET", text)
        self.assertNotIn("你好世界", text)

    def test_reserved_fields_cannot_be_overridden(self):
        trace = self.log.trace(trace_id="tid")
        event = trace.event("record", id="evil", ts="evil", seq=99,
                            stage="evil", elapsed_ms=9999.0, record_ms=1.0)
        self.assertEqual(event["id"], "tid")
        self.assertTrue(event["ts"].startswith("20"))
        self.assertEqual(event["seq"], 1)
        self.assertEqual(event["stage"], "record")
        self.assertLess(event["elapsed_ms"], 9999.0)
        self.assertEqual(event["record_ms"], 1.0)
        self.assertEqual(event["dropped"], 5)

    def test_unknown_stage_falls_back_to_service(self):
        event = self.log.trace().event("recod", record_ms=5)  # 拼写错误
        self.assertEqual(event["stage"], "service")
        self.assertEqual(event["record_ms"], 5.0)
        self.assertEqual(event["dropped"], 1)

    def test_enum_and_type_validation(self):
        trace = self.log.trace()
        event = trace.event("request", status="weird", provider="openai",
                            network="wifi", error="ValueError: sekrit",
                            http="200", ttfb_ms=-3, wait_ms=float("nan"))
        for key in ("status", "provider", "network", "error", "http",
                    "ttfb_ms", "wait_ms"):
            self.assertNotIn(key, event)
        self.assertEqual(event["dropped"], 7)

        event = trace.event("route", status="ready", provider="deepseek",
                            network="proxy", error="timeout", http=429,
                            api_ms=123.4567)
        self.assertEqual(event["status"], "ready")
        self.assertEqual(event["provider"], "deepseek")
        self.assertEqual(event["network"], "proxy")
        self.assertEqual(event["error"], "timeout")
        self.assertEqual(event["http"], 429)
        self.assertEqual(event["api_ms"], 123.457)
        self.assertNotIn("dropped", event)

    def test_http_bounds(self):
        trace = self.log.trace()
        self.assertEqual(trace.event("request", http=0)["http"], 0)
        self.assertNotIn("http", trace.event("request", http=600))
        self.assertNotIn("http", trace.event("request", http=True))

    def test_custom_whitelist_generic_sanitization(self):
        trace = self.log.trace(allowed_fields={"note"})
        event = trace.event("service", note="n" * 1000, other="x")
        self.assertEqual(event["note"], "n" * pttlog.MAX_VALUE_LEN)
        self.assertNotIn("other", event)
        self.assertEqual(event["dropped"], 1)

    def test_unique_ids(self):
        ids = {self.log.trace().id for _ in range(50)}
        self.assertEqual(len(ids), 50)

    def test_lifecycle_success(self):
        with self.log.trace(trace_id="ok") as trace:
            trace.event("record", record_ms=5.0)
        events = [e for e in self.log.iter_events() if e["id"] == "ok"]
        self.assertEqual([e["stage"] for e in events], ["record", "end"])
        self.assertEqual(events[-1]["status"], "success")

    def test_lifecycle_exception_writes_failure_without_details(self):
        with self.assertRaises(ValueError):
            with self.log.trace(trace_id="err") as trace:
                trace.event("start", status="started")
                raise ValueError("sekrit-msg-xyz")
        events = [e for e in self.log.iter_events() if e["id"] == "err"]
        self.assertEqual(events[-1]["stage"], "end")
        self.assertEqual(events[-1]["status"], "failure")
        self.assertNotIn("error", events[-1])   # 异常类不在安全枚举内
        self.assertNotIn("sekrit-msg-xyz", self._read_text())

    def test_lifecycle_interrupt_writes_cancelled(self):
        with self.assertRaises(KeyboardInterrupt):
            with self.log.trace(trace_id="ki") as trace:
                trace.event("start", status="started")
                raise KeyboardInterrupt()
        events = [e for e in self.log.iter_events() if e["id"] == "ki"]
        self.assertEqual(events[-1]["status"], "cancelled")

    def test_manual_end_prevents_double_end(self):
        with self.log.trace(trace_id="manual") as trace:
            trace.event("start", status="started")
            trace.end("success", release_ms=9.0)
        events = [e for e in self.log.iter_events() if e["id"] == "manual"]
        self.assertEqual([e["stage"] for e in events], ["start", "end"])

    def test_silence_end_status_accepted(self):
        trace = self.log.trace(trace_id="sil")
        event = trace.event("end", status="silence", record_ms=800.0,
                            release_ms=20.0, total_ms=850.0)
        self.assertEqual(event["stage"], "end")
        self.assertEqual(event["status"], "silence")
        self.assertNotIn("dropped", event)   # status 不再被白名单丢弃


class TestThreadSafety(PttlogTestCase):
    def test_single_trace_concurrent_events(self):
        trace = self.log.trace(trace_id="mt")

        def worker():
            for _ in range(25):
                trace.event("record", record_ms=1.0)

        threads = [threading.Thread(target=worker) for _ in range(8)]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join()
        events = list(self.log.iter_events())
        self.assertEqual(len(events), 200)
        self.assertEqual({e["id"] for e in events}, {"mt"})
        self.assertEqual(sorted(e["seq"] for e in events),
                         list(range(1, 201)))
        ordered = sorted(events, key=lambda e: e["seq"])
        elapsed = [e["elapsed_ms"] for e in ordered]
        self.assertEqual(elapsed, sorted(elapsed))   # seq 序即时间序

    def test_multiple_traces_share_log(self):
        def worker(number):
            trace = self.log.trace(trace_id="t%d" % number)
            for i in range(50):
                trace.event("probe", probe_ms=float(i))

        threads = [threading.Thread(target=worker, args=(n,)) for n in range(4)]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join()
        events = list(self.log.iter_events())
        self.assertEqual(len(events), 200)
        for number in range(4):
            own = [e for e in events if e["id"] == "t%d" % number]
            self.assertEqual(len(own), 50)
            self.assertEqual(sorted(e["seq"] for e in own), list(range(1, 51)))


class TestRobustness(PttlogTestCase):
    def test_write_failure_never_raises(self):
        blocker = self.dir / "blocker"
        blocker.write_text("not a dir", encoding="utf-8")
        log = PTTLog(log_dir=blocker)
        event = log.trace(trace_id="io").event("start", status="started")
        self.assertEqual(event["stage"], "start")
        self.assertGreaterEqual(log.io_errors, 1)
        self.assertEqual(log.stats()["traces"], 0)
        self.assertEqual(log.tail(), [])

    def test_sink_exception_never_raises(self):
        def boom(event):
            raise RuntimeError("sink down")

        trace = Trace(sink=boom)
        event = trace.event("start", status="started")
        self.assertEqual(event["stage"], "start")
        self.assertEqual(trace.errors, 1)

    def test_iter_events_skips_malformed_lines(self):
        self._append_raw({"id": "a", "seq": 1, "stage": "record",
                          "ts": pttlog._now_iso(), "elapsed_ms": 0.0})
        self.log.dir.mkdir(parents=True, exist_ok=True)
        with self.log.path.open("a", encoding="utf-8") as handle:
            handle.write("{not json}\n\n")
        self._append_raw({"id": "a", "seq": 2, "stage": "end",
                          "ts": pttlog._now_iso(), "elapsed_ms": 1.0})
        events = list(self.log.iter_events())
        self.assertEqual([e["seq"] for e in events], [1, 2])

    def test_reads_on_missing_dir_are_empty(self):
        missing = self.dir / "nope"
        log = PTTLog(log_dir=missing)
        self.assertEqual(log.tail(), [])
        self.assertEqual(log.stats()["traces"], 0)
        self.assertFalse(missing.exists())          # 读取不创建目录
        log.trace().event("start", status="started")
        self.assertTrue(missing.exists())           # 首次写入才创建


class TestStats(PttlogTestCase):
    def test_stats_empty(self):
        stats = self.log.stats()
        self.assertEqual(stats["traces"], 0)
        self.assertEqual(stats["success"], 0)
        self.assertEqual(stats["failure"], 0)
        self.assertEqual(stats["silence"], 0)
        self.assertIsNone(stats["success_rate"])
        self.assertIsNone(stats["p50_ms"])
        self.assertIsNone(stats["p95_ms"])
        self.assertEqual(stats["by_provider"], {})

    def test_stats_ignores_non_end_events(self):
        self.log.trace().event("record", record_ms=1.0)
        self.assertEqual(self.log.stats()["traces"], 0)

    def test_stats_classification_and_rate(self):
        self._end("a", status="success", release_ms=100.0)
        self._end("b", status="success", release_ms=200.0)
        self._end("c", status="failure", release_ms=300.0, error="network")
        self._end("d", status="cancelled")
        self._end("e", status=None)                 # 缺 status → other
        stats = self.log.stats()
        self.assertEqual(stats["traces"], 5)
        self.assertEqual(stats["success"], 2)
        self.assertEqual(stats["failure"], 1)
        self.assertEqual(stats["cancelled"], 1)
        self.assertEqual(stats["other"], 1)
        self.assertEqual(stats["success_rate"], 0.6667)
        self.assertEqual(stats["p50_ms"], 200.0)    # durations 100/200/300
        self.assertEqual(stats["p95_ms"], 300.0)

    def test_stats_copied_and_cancelled(self):
        self._end("a", status="copied", release_ms=200)
        self._end("b", status="cancelled", release_ms=10000)
        stats = self.log.stats()
        self.assertEqual(stats["copied"], 1)
        self.assertEqual(stats["p95_ms"], 200)

    def test_stats_silence_own_bucket(self):
        self._end("s1", status="silence", release_ms=15.0, elapsed_ms=900.0)
        self._end("s2", status="success", release_ms=100.0)
        stats = self.log.stats()
        self.assertEqual(stats["traces"], 2)
        self.assertEqual(stats["silence"], 1)
        self.assertEqual(stats["success"], 1)
        self.assertEqual(stats["failure"], 0)
        self.assertEqual(stats["cancelled"], 0)
        self.assertEqual(stats["other"], 0)

    def test_stats_silence_not_attempt_not_latency(self):
        # 静音拦截未调用 API: 不进 success_rate 分母, 也不进延迟样本。
        self._end("s", status="silence", release_ms=5.0)
        stats = self.log.stats()
        self.assertIsNone(stats["success_rate"])
        self.assertIsNone(stats["p50_ms"])
        self.assertIsNone(stats["p95_ms"])
        self._end("ok", status="success", release_ms=500.0)
        stats = self.log.stats()
        self.assertEqual(stats["success_rate"], 1.0)
        self.assertEqual(stats["p50_ms"], 500.0)   # 若混入 silence 将得 5.0
        self.assertEqual(stats["p95_ms"], 500.0)

    def test_stats_prefers_release_ms(self):
        for i in range(1, 11):
            self._end("t%d" % i, status="success",
                      release_ms=i * 100.0, elapsed_ms=99999.0)
        stats = self.log.stats()
        self.assertEqual(stats["p50_ms"], 500.0)
        self.assertEqual(stats["p95_ms"], 1000.0)

    def test_stats_falls_back_to_elapsed_ms(self):
        for ms in (100.0, 200.0, 300.0):
            self._end("f%d" % int(ms), status="success", elapsed_ms=ms)
        stats = self.log.stats()
        self.assertEqual(stats["p50_ms"], 200.0)
        self.assertEqual(stats["p95_ms"], 300.0)

    def test_stats_by_provider(self):
        self._end("a", status="success", release_ms=100.0, provider="siliconflow")
        self._end("b", status="failure", release_ms=200.0, provider="siliconflow")
        self._end("c", status="success", release_ms=300.0, provider="deepseek")
        stats = self.log.stats()
        self.assertEqual(stats["by_provider"]["siliconflow"]["traces"], 2)
        self.assertEqual(stats["by_provider"]["siliconflow"]["failure"], 1)
        self.assertEqual(stats["by_provider"]["deepseek"]["success"], 1)
        self.assertEqual(stats["by_provider"]["deepseek"]["p50_ms"], 300.0)

    def test_stats_since_window(self):
        for ms in (100.0, 200.0, 300.0):
            self._end("n%d" % int(ms), status="success", release_ms=ms)
        self._end("old-ok", status="success", release_ms=9999.0,
                  ts=_iso(_hours_ago(2)))
        self._end("old-bad", status="failure", release_ms=8888.0,
                  error="timeout", ts=_iso(_hours_ago(2)))
        stats_all = self.log.stats()
        self.assertEqual(stats_all["traces"], 5)
        self.assertEqual(stats_all["success"], 4)
        stats_recent = self.log.stats(since_minutes=60)
        self.assertEqual(stats_recent["traces"], 3)
        self.assertEqual(stats_recent["success"], 3)
        self.assertEqual(stats_recent["failure"], 0)
        self.assertEqual(stats_recent["p50_ms"], 200.0)
        self.assertEqual(stats_recent["p95_ms"], 300.0)
        self.assertEqual(stats_recent["window_minutes"], 60)


class TestRotation(PttlogTestCase):
    def test_rotation_keeps_five_files_and_caps_size(self):
        log = PTTLog(log_dir=self.dir, max_bytes=2048, keep_files=5)
        trace = log.trace(trace_id="rot")
        for i in range(200):
            trace.event("record", record_ms=float(i), total_ms=float(i))
        files = sorted(p.name for p in self.dir.iterdir())
        self.assertEqual(files, ["pttlog.jsonl", "pttlog.jsonl.1",
                                 "pttlog.jsonl.2", "pttlog.jsonl.3",
                                 "pttlog.jsonl.4"])
        for name in files:
            size = (self.dir / name).stat().st_size
            self.assertLessEqual(size, 2048 + 512, name)
        events = list(log.iter_events())
        self.assertLess(len(events), 200)           # 旧事件已被轮转掉
        self.assertGreaterEqual(len(events), 5)
        seqs = [e["seq"] for e in events]
        self.assertEqual(seqs, sorted(seqs))
        self.assertEqual(events[-1]["seq"], 200)


@unittest.skipIf(os.name != "posix", "POSIX 权限位测试")
class TestPermissions(PttlogTestCase):
    def test_created_dir_and_file_modes(self):
        log = PTTLog(log_dir=self.dir / "logs")     # 由 pttlog 自建目录
        log.trace().event("service", status="ready")
        self.assertEqual(log.path.stat().st_mode & 0o777, 0o600)
        self.assertEqual(log.dir.stat().st_mode & 0o777, 0o700)

    def test_rotated_files_keep_mode(self):
        log = PTTLog(log_dir=self.dir / "logs", max_bytes=256, keep_files=3)
        for i in range(60):
            log.trace().event("record", record_ms=float(i))
        paths = list((self.dir / "logs").iterdir())
        self.assertGreaterEqual(len(paths), 3)
        for path in paths:
            self.assertEqual(path.stat().st_mode & 0o777, 0o600, str(path))


class TestUserLogDir(unittest.TestCase):
    def test_env_override(self):
        with mock.patch.dict(os.environ, {"PTTLOG_DIR": "/tmp/opencode/ptt-x"}):
            self.assertEqual(pttlog.user_log_dir("app"),
                             Path("/tmp/opencode/ptt-x"))

    def test_linux_default(self):
        with mock.patch.dict(os.environ, {"PTTLOG_DIR": "", "XDG_STATE_HOME": ""}):
            with mock.patch.object(pttlog.Path, "home", return_value=Path("/tmp/pttlog-mock-home")):
                with mock.patch.object(pttlog.sys, "platform", "linux"):
                    self.assertEqual(
                        pttlog.user_log_dir("app"),
                        Path("/tmp/pttlog-mock-home/.local/state/app/logs"))

    def test_linux_xdg_state_home(self):
        with mock.patch.dict(os.environ, {"PTTLOG_DIR": "",
                                          "XDG_STATE_HOME": "/tmp/pttlog-mock-xdg"}):
            with mock.patch.object(pttlog.sys, "platform", "linux"):
                self.assertEqual(pttlog.user_log_dir("app"),
                                 Path("/tmp/pttlog-mock-xdg/app/logs"))

    def test_macos(self):
        with mock.patch.dict(os.environ, {"PTTLOG_DIR": ""}):
            with mock.patch.object(pttlog.Path, "home", return_value=Path("/tmp/pttlog-mock-machome")):
                with mock.patch.object(pttlog.sys, "platform", "darwin"):
                    self.assertEqual(
                        pttlog.user_log_dir("app"),
                        Path("/tmp/pttlog-mock-machome/Library/Logs/app"))

    def test_windows_localappdata(self):
        with mock.patch.dict(os.environ, {"PTTLOG_DIR": "",
                                          "LOCALAPPDATA": "/tmp/pttlog-mock-la"}):  # 模拟路径统一 /tmp 前缀
            with mock.patch.object(pttlog.sys, "platform", "win32"):
                self.assertEqual(pttlog.user_log_dir("app"),
                                 Path("/tmp/pttlog-mock-la") / "app" / "logs")


class TestDefaultTrace(PttlogTestCase):
    def test_trace_without_args_uses_env_dir(self):
        pttlog._DEFAULT_LOG = None
        self.addCleanup(setattr, pttlog, "_DEFAULT_LOG", None)
        with mock.patch.dict(os.environ, {"PTTLOG_DIR": str(self.dir)}):
            trace = Trace()                        # 规格：Trace().event(stage, **fields)
            event = trace.event("start", status="started")
        self.assertTrue((self.dir / "pttlog.jsonl").exists())
        events = list(PTTLog(log_dir=self.dir).iter_events())
        self.assertEqual(events, [event])


class TestBrief(PttlogTestCase):
    def test_silence_end_brief_shows_chinese_label(self):
        trace = self.log.trace(trace_id="zh-brief")
        trace.event("record", status="success", record_ms=800.0)
        event = trace.event("end", status="silence", release_ms=20.0, total_ms=850.0)
        line = json.dumps(event, ensure_ascii=False, sort_keys=True,
                          separators=(",", ":"))
        brief = pttlog._brief(line)
        self.assertIn("结束", brief)
        self.assertIn("静音拦截", brief)   # 中文标签, 而非 "?" 或原文
        self.assertNotIn("silence", brief)


class TestCli(PttlogTestCase):
    def _run(self, argv):
        buffer = io.StringIO()
        with redirect_stdout(buffer):
            code = pttlog.main(argv)
        return code, buffer.getvalue()

    def test_path(self):
        code, out = self._run(["--dir", str(self.dir), "path"])
        self.assertEqual(code, 0)
        self.assertIn("dir: %s" % self.dir, out)
        self.assertIn("file: %s" % (self.dir / "pttlog.jsonl"), out)

    def test_tail_and_since(self):
        trace = self.log.trace(trace_id="cli")
        trace.event("start", status="started")
        trace.event("end", status="success", release_ms=4.0)
        self._end("old", status="success", release_ms=1.0, ts=_iso(_hours_ago(3)))

        code, out = self._run(["--dir", str(self.dir), "tail"])
        self.assertEqual(code, 0)
        self.assertEqual(len(out.splitlines()), 3)

        code, out = self._run(["--dir", str(self.dir), "tail", "-n", "1"])
        self.assertEqual(code, 0)
        self.assertEqual(len(out.splitlines()), 1)

        code, out = self._run(["--dir", str(self.dir), "tail", "--since", "60"])
        self.assertEqual(code, 0)
        self.assertEqual(len(out.splitlines()), 2)   # 3 小时前的事件被过滤
        self.assertNotIn('"old"', out)

        code, out = self._run(["--dir", str(self.dir), "tail", "-n", "0"])
        self.assertEqual(code, 0)
        self.assertEqual(out, "")

    def test_stats_cli(self):
        self._end("c0", status="success", release_ms=100.0, provider="siliconflow")
        self._end("c1", status="success", release_ms=200.0, provider="siliconflow")
        self._end("c2", status="failure", release_ms=300.0,
                  provider="deepseek", error="http")
        code, out = self._run(["--dir", str(self.dir), "stats"])
        self.assertEqual(code, 0)
        stats = json.loads(out)
        self.assertEqual(stats["traces"], 3)
        self.assertEqual(stats["success"], 2)
        self.assertEqual(stats["failure"], 1)
        self.assertEqual(stats["p50_ms"], 200.0)
        self.assertEqual(stats["p95_ms"], 300.0)
        self.assertEqual(stats["by_provider"]["deepseek"]["failure"], 1)

        code, out = self._run(["--dir", str(self.dir), "stats", "--since", "60"])
        self.assertEqual(code, 0)
        self.assertEqual(json.loads(out)["traces"], 3)

    def test_stats_pretty_shows_silence(self):
        self._end("p0", status="success", release_ms=100.0, provider="siliconflow")
        self._end("p1", status="silence", release_ms=20.0)
        code, out = self._run(["--pretty", "--dir", str(self.dir), "stats"])
        self.assertEqual(code, 0)
        self.assertIn("成功 1", out)
        self.assertIn("静音拦截 1", out)
        self.assertIn("中位数 100ms", out)   # silence 的 release_ms 不进延迟统计

    def test_reject_negative_since(self):
        with redirect_stdout(io.StringIO()), redirect_stderr(io.StringIO()):
            with self.assertRaises(SystemExit) as ctx:
                pttlog.main(["--dir", str(self.dir), "tail", "--since", "-5"])
        self.assertEqual(ctx.exception.code, 2)

    def test_missing_command_exits_2(self):
        with redirect_stdout(io.StringIO()), redirect_stderr(io.StringIO()):
            with self.assertRaises(SystemExit) as ctx:
                pttlog.main(["--dir", str(self.dir)])
        self.assertEqual(ctx.exception.code, 2)

    def test_commands_on_missing_dir(self):
        missing = str(self.dir / "nope")
        code, out = self._run(["--dir", missing, "path"])
        self.assertEqual(code, 0)
        self.assertIn(missing, out)
        code, out = self._run(["--dir", missing, "tail"])
        self.assertEqual(code, 0)
        self.assertEqual(out, "")
        code, out = self._run(["--dir", missing, "stats"])
        self.assertEqual(code, 0)
        self.assertEqual(json.loads(out)["traces"], 0)


class TestFollow(PttlogTestCase):
    def test_follow_initial_dump_then_append(self):
        trace = self.log.trace(trace_id="fw")
        trace.event("start", status="started")
        trace.event("end", status="success", release_ms=12.0)

        def writer():
            time.sleep(0.05)
            trace.event("service", status="ready", network="direct")

        out = io.StringIO()
        thread = threading.Thread(target=writer)
        thread.start()
        try:
            pttlog._follow(self.log, n=5, since_minutes=None, interval=0.03,
                           max_polls=8, out=out)
        finally:
            thread.join()
        lines = out.getvalue().splitlines()
        self.assertGreaterEqual(len(lines), 3)
        self.assertIn('"stage":"start"', lines[0])
        self.assertIn('"stage":"end"', lines[1])
        self.assertTrue(any('"stage":"service"' in line for line in lines[2:]),
                        out.getvalue())


if __name__ == "__main__":
    unittest.main(verbosity=2)
