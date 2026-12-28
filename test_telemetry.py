import time
import threading
import unittest
from unittest.mock import Mock, patch

import asr
import routing
import telemetry
from test_routing import fake_network, err429, ok


class TestInteraction(unittest.TestCase):
    def setUp(self):
        stub = patch.object(telemetry, "Trace")
        self.trace = stub.start().return_value
        self.addCleanup(stub.stop)
        self.item = telemetry.Interaction()
        now = time.monotonic()
        self.item.released(now, now - 2)

    def events(self, name):
        return [call.kwargs for call in self.trace.event.call_args_list if call.args == (name,)]

    def test_idle_threshold(self):
        self.assertEqual(self.item.delay(None, .22), 0)
        previous = Mock(ended_at=self.item.start - 59.99)
        self.assertEqual(self.item.delay(previous, .22), .22)
        previous.ended_at = self.item.start - 60
        self.assertEqual(self.item.delay(previous, .22), 0)

    def test_probe_slow_without_429(self):
        with patch.object(telemetry, "monotonic", side_effect=[10, 11.51]):
            self.item.probe(lambda *_: False, "sf", b"silence")
        self.assertEqual(self.item.remaining(), 0)
        with fake_network([ok("valid")]):
            result = self.item.transcribe(routing.transcribe, "sf", "ds", b"wav", False, time.monotonic())
        self.assertEqual(result, ("valid", "deepseek"))
        self.assertEqual(self.events("route")[0]["status"], "probe_timeout")
        self.assertIsNone(telemetry.Interaction().remaining())

    def test_fast_probe_deadline_cleared(self):
        self.item.probe(lambda *_: False, "sf", b"silence")
        self.assertIsNone(self.item.remaining())

    def test_cancel_before_backup(self):
        def dispatch(*_):
            telemetry.hedge("timeout")
        self.item.cancelled = True
        with self.assertRaises(InterruptedError):
            self.item.transcribe(dispatch, "sf", "ds", b"wav", False, time.monotonic())
        self.assertEqual(len(self.events("route")), 1)

    def test_late_response_cannot_change_winner(self):
        requests = []
        def dispatch(*_):
            primary = telemetry.Exchange("siliconflow")
            telemetry.hedge("timeout")
            backup = telemetry.Exchange("deepseek")
            backup.fields.update(http=200, network="direct")
            backup.finish()
            requests.append(primary)
            return "ok", "deepseek"
        self.item.transcribe(dispatch, "sf", "ds", b"wav", False, time.monotonic())
        self.item.deliver(lambda: "copied")
        requests[0].fields.update(http=429, network="proxy")
        requests[0].finish()
        self.assertEqual(self.item.summary["http"], 200)
        self.assertEqual(self.item.summary["network"], "direct")
        self.assertEqual(self.events("end")[0]["provider"], "deepseek")
        self.assertEqual(len(self.events("end")), 1)

    def test_race_winners_and_late_failures(self):
        for first, blank, expected in [(True, False, "deepseek"), (False, False, "siliconflow"),
                                       (True, True, "siliconflow"), (False, True, "deepseek")]:
            with self.subTest(first=first, blank=blank), patch.object(telemetry, "HEDGE_SECONDS", .02):
                calls = []
                both = threading.Event()
                release = threading.Event()
                done = threading.Event()
                def dispatch(sf, ds, wav, backup):
                    calls.append((ds, backup))
                    if backup:
                        both.set()
                    if not both.wait(1):
                        raise AssertionError("missing backup")
                    if first != backup:
                        release.wait(1)
                        done.set()
                    elif blank:
                        release.set()
                        if backup:
                            raise TimeoutError()
                        return " ", "siliconflow"
                    return "valid", "deepseek" if backup else "siliconflow"
                try:
                    result = self.item.transcribe(dispatch, "sf", "ds", b"x", False, time.monotonic())
                    self.assertEqual(result, ("valid", expected))
                    if not blank:
                        self.assertFalse(done.is_set())
                    self.assertEqual(calls, [(None, False), ("ds", True)])
                finally:
                    release.set()
                    self.assertTrue(done.wait(2))

    def test_pending_probe_triggers_backup_before_two_seconds(self):
        gate = threading.Event()
        def dispatch(sf, ds, wav, backup):
            if not backup:
                gate.wait(1)
                return "slow", "siliconflow"
            return "fast", "deepseek"
        self.item.deadline = time.monotonic() + .03
        try:
            result = self.item.transcribe(dispatch, "sf", "ds", b"wav", False, time.monotonic())
            self.assertEqual(result, ("fast", "deepseek"))
            self.assertEqual(self.events("route")[-1]["status"], "probe_timeout")
        finally:
            gate.set()

    def test_slow_probe_no_backup(self):
        self.item.deadline = 0
        with fake_network([ok("primary")]):
            result = self.item.transcribe(routing.transcribe, "sf", None, b"wav", False, time.monotonic())
        self.assertEqual(result, ("primary", "siliconflow"))

    def test_fallback_and_copy(self):
        with fake_network([ok(""), err429(), ok("private text")]), \
                patch.object(telemetry, "network_path", return_value="direct"):
            limited = self.item.probe(routing.probe, "secret-sf", b"silence")
            text, provider = self.item.transcribe(routing.transcribe, "secret-sf", "secret-ds",
                                                  b"private-audio", limited, time.monotonic())
            self.assertEqual(provider, "deepseek")
            self.item.deliver(lambda value: "copied", text)
            self.item.finish("failure")
        end, = self.events("end")
        self.assertEqual(end["status"], "copied")
        self.assertEqual(end["provider"], "deepseek")
        self.assertEqual(end["network"], "direct")
        self.assertEqual(end["record_ms"], 2000)
        self.assertEqual([e["http"] for e in self.events("request") if "http" in e], [429, 200])
        for name in ["connect_ms", "send_ms", "ttfb_ms", "probe_ms"]:
            self.assertIn(name, self.events("probe")[-1])
        for private in ["private text", "secret-sf", "secret-ds", "private-audio"]:
            self.assertNotIn(private, str(self.trace.event.call_args_list))

    def test_timeout_and_cancel(self):
        with fake_network([{"header_exc": TimeoutError("private")}]):
            self.assertFalse(self.item.probe(routing.probe, "test", b"probe"))
        self.assertEqual(self.events("probe")[-1]["status"], "timeout")
        self.item.finish("cancelled")
        self.assertEqual(self.events("end")[0]["status"], "cancelled")

    def test_paste_failure(self):
        self.item.deliver(Mock(side_effect=RuntimeError("private text")), "private text")
        self.assertEqual(self.events("end")[0]["error"], "paste")
        self.assertNotIn("private text", str(self.trace.event.call_args_list))

    def test_failed_request(self):
        with fake_network([err429()]), self.assertRaises(asr.ASRAPIError):
            self.item.transcribe(routing.transcribe, "sf", None, b"x", False, time.monotonic())
        self.item.finish("failure")
        self.assertEqual(self.events("end")[0]["http"], 429)


if __name__ == "__main__":
    unittest.main()
