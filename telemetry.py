"""One interaction ID per dictation. No credentials, bodies or URLs in events."""
from contextvars import ContextVar, copy_context
from queue import Queue, Empty
from threading import Thread
import http.client
import json
import os
import socket
import sys
from time import monotonic

from pttlog import Trace

_current = ContextVar("ptt_request", default=None)


HEDGE_SECONDS = 2.0


def hedge(reason):
    ctx = _current.get()
    if ctx:
        item = ctx[0]
        if item.cancelled:
            raise InterruptedError("cancelled")
        if reason == "probe_timeout" and item.probe_limited:
            reason = "limited"
        item.summary["provider"] = "deepseek"
        item.trace.event("route", provider="deepseek", status=reason)


def race(item, func, sf, ds, wav):
    """Each call has only one possible destination. Return without joining the slower request."""
    results = Queue()

    def run(backup):
        try:
            result = func(sf, ds if backup else None, wav, backup)
        except Exception as exc:
            results.put((backup, None, exc))
        else:
            results.put((backup, result, None))

    def start(backup):
        Thread(target=copy_context().run, args=(run, backup), daemon=True).start()

    deadline = monotonic() + HEDGE_SECONDS
    start(False)
    while True:
        wait = max(0, deadline - monotonic())
        probe = item.remaining()
        try:
            _, result, error = results.get(timeout=wait if probe is None else min(wait, probe))
        except Empty:
            if item.remaining() == 0:
                hedge("probe_timeout")
            elif monotonic() >= deadline:
                hedge("timeout")
            else:
                continue
            break
        if error is None:
            return result
        if getattr(error, "status", None) != 429:
            raise error
        hedge("limited")
        return func(sf, ds, wav, True)

    start(True)
    for _ in range(2):
        backup, result, error = results.get()
        if error is None and result[0].strip():
            return result
        if backup:
            fallback, failure = result, error
    if failure is not None:
        raise failure
    return fallback


def network_path(conn):
    """Best effort, local-only lookup. A missing match never proves direct routing."""
    if not sys.platform.startswith("linux"):
        return "unknown"
    local = None
    try:
        if conn.host not in ("api.siliconflow.cn", "api.deepseek.com"):
            return "unknown"
        port = str(conn.sock.getsockname()[1])
        path = f"/run/clash-verge-service/users/{os.getuid()}/verge-mihomo.sock"
        local = http.client.HTTPConnection("localhost", timeout=.04)
        local.sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        local.sock.settimeout(.04)
        local.sock.connect(path)
        local.request("GET", "/connections")
        response = local.getresponse()
        if response.status == 200:
            for row in json.loads(response.read(2**20)).get("connections", []):
                meta = row.get("metadata", {})
                if (meta.get("host") == conn.host and str(meta.get("sourcePort")) == port
                        and meta.get("network") == "tcp" and row.get("chains")):
                    return "direct" if row["chains"] == ["DIRECT"] else "proxy"
    except Exception:
        pass
    finally:
        if local is not None:
            local.close()
    return "unknown"


def ms(start):
    return max(0, round((monotonic() - start) * 1000))


def reason(exc):
    if isinstance(exc, TimeoutError) or type(exc).__name__ == "ASRTimeoutError":
        return "timeout"
    if getattr(exc, "status", None):
        return "http"
    return "network"


class Interaction:
    def __init__(self):
        self.trace = Trace()
        self.start = monotonic()
        self.release = None
        self.summary = {}
        self.finished = False
        self.cancelled = False
        self.deadline = None
        self.probe_limited = False
        self.warmup = False
        self.responses = {}
        self.ended_at = None
        self.trace.event("start", status="started")

    def delay(self, previous, normal):
        self.warmup = previous is None or (
            previous.ended_at is not None and self.start - previous.ended_at >= 60
        )
        return 0 if self.warmup else normal

    def remaining(self):
        deadline = self.deadline
        return None if deadline is None else max(0, deadline - monotonic())

    def released(self, stop, start):
        self.release = stop
        self.summary["record_ms"] = max(0, round((stop - start) * 1000))
        self.trace.event("record", status="success", record_ms=self.summary["record_ms"])

    def probe(self, func, sf, silence):
        if self.warmup:
            self.trace.event("probe", status="warmup")
        token = _current.set((self, "probe"))
        self.deadline = monotonic() + 1.5
        try:
            self.probe_limited = func(sf, silence)
            return self.probe_limited
        finally:
            if self.probe_limited or self.remaining() == 0:
                self.deadline = 0
            else:
                self.deadline = None
            _current.reset(token)

    def transcribe(self, func, sf, ds, wav, limited, sent, *, primary=None):
        self.summary["audio_ms"] = round((sent - self.release) * 1000)
        self.summary["wait_ms"] = ms(sent)
        limited = limited or self.probe_limited
        # Native callers schedule their own provider list. Only the legacy
        # portable client needs the two-provider race and probe timeout path.
        slow = primary is None and bool(ds) and self.remaining() == 0 and not limited
        provider = primary or ("deepseek" if (limited or slow) and ds else "siliconflow")
        self.summary["provider"] = provider
        status = "limited" if limited else "probe_timeout" if slow else "started"
        self.trace.event("route", status=status, **self.summary)
        token = _current.set((self, "request"))
        started = monotonic()
        try:
            if self.cancelled:
                raise InterruptedError("cancelled")
            if primary is None and ds and not (limited or slow):
                text, provider = race(self, func, sf, ds, wav)
            else:
                text, provider = func(sf, ds, wav, limited or slow)
            self.summary["provider"] = provider
            return text, provider
        except Exception as exc:
            self.summary["error"] = reason(exc)
            raise
        finally:
            self.summary.update(self.responses.get(self.summary["provider"], {}))
            self.summary["api_ms"] = ms(started)
            _current.reset(token)

    def finish(self, status, error=None):
        if self.finished:
            return
        self.finished = True
        self.ended_at = monotonic()
        if error:
            self.summary["error"] = error
        if self.release is not None:
            self.summary["release_ms"] = ms(self.release)
        self.trace.event("end", status=status, total_ms=ms(self.start), **self.summary)

    def deliver(self, func, *args):
        started = monotonic()
        try:
            status = func(*args)
            if status not in ("copied", "failure"):
                status = "success"
        except Exception:
            status = "failure"
        self.summary["paste_ms"] = ms(started)
        self.trace.event("paste", status=status, paste_ms=self.summary["paste_ms"])
        self.finish(status, "paste" if status == "failure" else None)
        return status


class Exchange:
    """Instrument the existing HTTP calls, without logging HTTP payloads."""
    def __init__(self, provider):
        self.ctx = _current.get()
        self.started = monotonic()
        self.fields = {"provider": provider}
        if self.ctx:
            interaction, stage = self.ctx
            interaction.trace.event(stage, status="started", provider=provider)

    def send(self, conn, *args, **kwargs):
        if not self.ctx:
            return conn.request(*args, **kwargs)
        try:
            if getattr(conn, "sock", False) is None:
                conn.connect()
            self.fields["connect_ms"] = ms(self.started)
            t = monotonic()
            conn.request(*args, **kwargs)
            self.fields["send_ms"] = ms(t)
            self.uploaded = monotonic()
            self.fields["network"] = network_path(conn)
        except Exception as exc:
            self.finish(error=reason(exc))
            raise

    def response(self, conn):
        t = getattr(self, "uploaded", monotonic())
        try:
            resp = conn.getresponse()
            self.fields["ttfb_ms"] = ms(t)
            self.fields["http"] = resp.status
            return resp
        except Exception as exc:
            self.fields["ttfb_ms"] = ms(t)
            self.finish(error=reason(exc))
            raise

    def read(self, response):
        try:
            data = response.read()
        except Exception as exc:
            self.finish(error=reason(exc))
            raise
        self.finish()
        return data

    def finish(self, error=None):
        if not self.ctx:
            return
        interaction, stage = self.ctx
        code = self.fields.get("http", 0)
        status = "success" if 200 <= code < 300 else "limited" if code == 429 else "failure"
        if error:
            self.fields["error"] = error
            status = "timeout" if error == "timeout" else "failure"
        if stage == "probe":
            if error == "timeout":
                interaction.deadline = 0
            self.fields["probe_ms"] = ms(self.started)
        else:
            self.fields["api_ms"] = ms(self.started)
            result = {"network": self.fields.get("network", "unknown")}
            if code:
                result["http"] = code
            interaction.responses[self.fields["provider"]] = result
        interaction.trace.event(stage, status=status, **self.fields)
