"""routing.py 的本地无网络自测 — 仅标准库, 不使用真实凭据, 不联网。

运行: python3 -B test_routing.py   (函数名以 test_ 开头, 也可用 pytest)
全部通过打印逐项 PASS 与汇总并以 0 退出; 失败向 stderr 打印用例名与栈
回溯并以 1 退出。

原理: 以 FakeConn 临时替换 http.client.HTTPSConnection (asr 与 routing
共用该模块符号), 按脚本回放响应/故障并记录每次请求, 断言路由行为; 退
出时恢复原符号。所有密钥均为假值, 脚本耗尽后再发请求即视为用例失败,
绝不会触达真实网络。

对冲 (HEDGE) 用例: FakeConn 的脚本项可带 block=threading.Event, 把某条
响应闸住以模拟「主平台慢」; 用 hedge_delay 把 routing.HEDGE_AFTER 临时
调小, 让「2 秒无果并发派备用」在零点几秒内确定性触发; 用 threading.Timer
在对冲派发之后放行主请求。用例结束时统一放行闸门并 join 后台线程, 避
免用例间串扰。
"""

import base64
import contextlib
import http.client
import json
import os
import socket
import sys
import threading
import time
import traceback

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import asr
import routing

SF_KEY = "sk-sf-fake-000000000000000000000000"
DS_KEY = "sk-ds-fake-111111111111111111111111"
BL_KEY = "sk-bl-fake-222222222222222222222222"
SF_HOST = "api.siliconflow.cn"
SF_URL = "/v1/audio/transcriptions"
WAV = b"RIFF-fake-wav-" + b"\x00" * 32

GATE_TIMEOUT = 30.0      # 闸门保护上限: 用例 bug 不放行时报错而非挂死
HEDGE_TEST_DELAY = 0.1   # 对冲用例里的 HEDGE_AFTER (秒)
MAIN_RELEASE_AT = 0.5    # 对冲派发之后放行主请求的时刻 (秒), 须大于前者


class FakeResponse:
    def __init__(self, status, body, read_exc=None):
        self.status = status
        self._body = body
        self._read_exc = read_exc
        self.will_close = False

    def read(self):
        if self._read_exc is not None:
            raise self._read_exc
        return self._body


class FakeConn:
    """最小 HTTPSConnection 替身: 记录请求, 依脚本回放响应或故障。

    脚本项可带 block=threading.Event: getresponse 先等它 set 再回放,
    用于模拟「主平台慢」并触发 routing 的对冲派发。
    """

    requests = []  # 每项: {host, method, url, body, headers}
    script = []   # 每次请求消费一项 (FIFO); 耗尽后再请求即用例失败

    def __init__(self, host, timeout=None, context=None):
        self.host = host
        self.sock = None
        self.closed = False
        self._item = None

    def connect(self):
        # Exchange 显式测量握手耗时。普通脚本无需创建可复用的 socket。
        assert not self.closed

    def request(self, method, url, body=None, headers=None):
        type(self).requests.append({
            "host": self.host,
            "method": method,
            "url": url,
            "body": body,
            "headers": dict(headers or {}),
        })
        if not type(self).script:
            raise AssertionError("unexpected HTTP request: script exhausted")
        self._item = type(self).script.pop(0)
        exc = self._item.get("send_exc")
        if exc is not None:
            raise exc

    def getresponse(self):
        if self._item is None:
            raise AssertionError("getresponse before request")
        gate = self._item.get("block")
        if gate is not None and not gate.wait(GATE_TIMEOUT):
            raise AssertionError("gated response was never released")
        exc = self._item.get("header_exc")
        if exc is not None:
            raise exc
        return FakeResponse(
            self._item.get("status", 200),
            self._item.get("body", b""),
            self._item.get("read_exc"),
        )

    def close(self):
        self.closed = True
        if self.sock is not None:
            self.sock.close()


@contextlib.contextmanager
def fake_network(script):
    """在 with 块内把 http.client.HTTPSConnection 换成 FakeConn。"""
    FakeConn.requests = []
    FakeConn.script = list(script)
    original = http.client.HTTPSConnection
    original_pool = routing._pool
    routing._pool = asr.ConnectionPool()
    http.client.HTTPSConnection = FakeConn
    try:
        yield FakeConn.requests
    finally:
        for conn, _ in routing._pool._idle.values():
            conn.close()
        routing._pool = original_pool
        http.client.HTTPSConnection = original
        FakeConn.script = []


def reply(status=200, body=b"", **failures):
    item = {"status": status, "body": body}
    item.update(failures)
    return item


def ok(text, **extra):
    return reply(200, json.dumps({"text": text}).encode("utf-8"), **extra)


def bl_ok(text, **extra):
    """百炼 chat/completions 形态的成功响应: choices[0].message.content。"""
    return reply(200, json.dumps({
        "choices": [{"message": {"content": text}}],
    }).encode("utf-8"), **extra)


def err429():
    return reply(429, b'{"code":42900,"message":"rate limited"}')


@contextlib.contextmanager
def hedge_delay(seconds=HEDGE_TEST_DELAY):
    """临时调小 routing.HEDGE_AFTER, 让对冲路径快速且确定性地触发。"""
    original = routing.HEDGE_AFTER
    routing.HEDGE_AFTER = seconds
    try:
        yield
    finally:
        routing.HEDGE_AFTER = original


def join_background(timeout=5.0):
    """等待后台 daemon 线程 (含 Timer) 退出, 避免用例间串扰。"""
    me = threading.main_thread()
    deadline = time.monotonic() + timeout
    for thread in threading.enumerate():
        if thread is me or not thread.daemon:
            continue
        thread.join(max(0.0, deadline - time.monotonic()))


def expect_raises(exc_type, fn, *args, **kwargs):
    try:
        fn(*args, **kwargs)
    except exc_type as exc:
        return exc
    except Exception as other:
        raise AssertionError(
            f"expected {exc_type.__name__}, "
            f"got {type(other).__name__}: {other}"
        ) from other
    raise AssertionError(f"expected {exc_type.__name__}, nothing raised")


# ------------------------------------------------------------ asr.status

def test_asr_api_error_carries_http_status():
    for status in (429, 500, 401):
        with fake_network([reply(status, b"oops")]):
            client = asr.Client(SF_KEY)
            try:
                client.transcribe(WAV)
            except asr.ASRAPIError as exc:
                assert exc.status == status, (status, exc.status)
            else:
                raise AssertionError("expected ASRAPIError")


def test_asr_connection_error_has_no_status():
    with fake_network([reply(send_exc=OSError("unreachable"))]):
        client = asr.Client(SF_KEY)
        try:
            client.transcribe(WAV)
        except asr.ASRConnectionError as exc:
            assert exc.status is None
        else:
            raise AssertionError("expected ASRConnectionError")


def test_asr_bad_payload_keeps_http_status():
    for body in (b"not-json{", b'{"other":"x"}'):
        with fake_network([reply(200, body)]):
            client = asr.Client(SF_KEY)
            try:
                client.transcribe(WAV)
            except asr.ASRAPIError as exc:
                assert exc.status == 200, body
            else:
                raise AssertionError("expected ASRAPIError for " + repr(body))


# ------------------------------------------------------------- probe

def test_probe_true_only_for_429():
    with fake_network([ok("text")]):
        assert routing.probe(SF_KEY, WAV) is False  # 成功也返回 False
    for status in (200, 201, 400, 401, 403, 500, 502, 503):
        with fake_network([reply(status, b"{}")]):
            assert routing.probe(SF_KEY, WAV) is False, status
    with fake_network([err429()]):
        assert routing.probe(SF_KEY, WAV) is True


def test_probe_swallows_network_failures():
    failures = (
        {"send_exc": OSError("no route")},
        {"send_exc": TimeoutError("send timeout")},
        {"header_exc": OSError("reset")},
        {"header_exc": TimeoutError("header timeout")},
        {"read_exc": OSError("broken pipe")},
        {"read_exc": TimeoutError("body timeout")},
        {"header_exc": http.client.RemoteDisconnected()},
    )
    for fail in failures:
        with fake_network([reply(**fail)]):
            assert routing.probe(SF_KEY, WAV) is False, fail


def test_probe_bad_key_returns_false():
    for bad_key in ("", None, 123, "含非ASCII的密钥"):
        with fake_network([]):
            assert routing.probe(bad_key, WAV) is False, repr(bad_key)


def test_probe_argument_errors():
    with fake_network([]):
        expect_raises(TypeError, routing.probe, SF_KEY, "not-bytes")
    with fake_network([]):
        expect_raises(ValueError, routing.probe, SF_KEY, b"")


# ------------------------------------------------------ 探测慢不跳过主

def test_slow_probe_does_not_skip_siliconflow():
    """探测慢 (超时) 只返回 False: 主平台照常首发, 不跳去备用。"""
    script = [reply(header_exc=TimeoutError("probe slow")), ok("main ok")]
    with fake_network(script) as reqs:
        limited = routing.probe(SF_KEY, b"probe-only")
        text, platform = routing.transcribe(SF_KEY, DS_KEY, WAV, limited)
    assert limited is False
    assert (text, platform) == ("main ok", routing.SILICONFLOW)
    assert [r["host"] for r in reqs] == [SF_HOST, SF_HOST], reqs
    assert b"probe-only" in reqs[0]["body"] and WAV in reqs[1]["body"]


# ---------------------------------------------------------- transcribe

def test_transcribe_prefers_siliconflow():
    with fake_network([ok("你好 world")]) as reqs:
        text, platform = routing.transcribe(SF_KEY, DS_KEY, WAV, limited=False)
    assert (text, platform) == ("你好 world", routing.SILICONFLOW)
    assert len(reqs) == 1, reqs
    only = reqs[0]
    assert only["host"] == SF_HOST and only["url"] == SF_URL
    assert only["headers"]["Authorization"] == "Bearer " + SF_KEY
    assert b'name="model"' in only["body"] and b'name="file"' in only["body"]
    assert WAV in only["body"]


def test_transcribe_ds_ignored_when_siliconflow_ok():
    for ds in ("", None):
        with fake_network([ok("hi")]) as reqs:
            text, platform = routing.transcribe(SF_KEY, ds, WAV, limited=False)
        assert (text, platform) == ("hi", routing.SILICONFLOW)
        assert len(reqs) == 1, reqs


def test_transcribe_formal_429_falls_back_to_deepseek():
    with fake_network([err429(), ok("deep says")]) as reqs:
        text, platform = routing.transcribe(SF_KEY, DS_KEY, WAV, limited=False)
    assert (text, platform) == ("deep says", routing.DEEPSEEK)
    assert len(reqs) == 2, reqs
    sf_req, ds_req = reqs
    assert sf_req["host"] == SF_HOST and sf_req["url"] == SF_URL
    assert ds_req["host"] == routing.DS_HOST
    assert ds_req["url"] == routing.DS_ENDPOINT
    assert ds_req["method"] == "POST"
    assert ds_req["headers"]["Authorization"] == "Bearer " + DS_KEY
    body = ds_req["body"]
    assert body.count(b"Content-Disposition") == 1  # 仅 file 一个字段
    assert b'name="file"' in body
    assert b"model" not in body
    assert WAV in body


def test_transcribe_formal_429_without_ds_raises():
    for ds in ("", None):
        with fake_network([err429()]) as reqs:
            exc = expect_raises(
                asr.ASRAPIError, routing.transcribe, SF_KEY, ds, WAV, False
            )
        assert exc.status == 429
        assert len(reqs) == 1, reqs  # 没有 DeepSeek 请求


def test_transcribe_other_api_errors_do_not_fall_back():
    for status in (401, 500):
        with fake_network([reply(status, b"boom")]) as reqs:
            exc = expect_raises(
                asr.ASRAPIError, routing.transcribe, SF_KEY, DS_KEY, WAV, False
            )
        assert exc.status == status
        assert len(reqs) == 1, reqs


def test_transcribe_limited_probe_429_goes_deepseek():
    with fake_network([err429(), ok("fallback text")]) as reqs:
        limited = routing.probe(SF_KEY, b"probe-only")
        text, platform = routing.transcribe(SF_KEY, DS_KEY, WAV, limited)
    assert b"probe-only" in reqs[0]["body"] and WAV not in reqs[0]["body"]
    assert WAV in reqs[1]["body"]
    assert (text, platform) == ("fallback text", routing.DEEPSEEK)
    assert len(reqs) == 2, reqs
    assert reqs[0]["host"] == SF_HOST and reqs[0]["url"] == SF_URL
    assert reqs[0]["headers"]["Authorization"] == "Bearer " + SF_KEY
    assert reqs[1]["host"] == routing.DS_HOST
    assert reqs[1]["url"] == routing.DS_ENDPOINT


def test_transcribe_limited_probe_429_without_ds():
    with fake_network([err429()]) as reqs:
        assert routing.probe(SF_KEY, b"probe-only")
        exc = expect_raises(
            asr.ASRAPIError, routing.transcribe, SF_KEY, "", WAV, True
        )
    assert exc.status == 429
    assert "probe" in str(exc)
    assert len(reqs) == 1, reqs  # 仅探测请求, 无正式请求与转投


def test_transcribe_limited_probe_clears_then_formal():
    script = [ok("discarded"), ok("formal text")]
    with fake_network(script) as reqs:
        text, platform = routing.transcribe(SF_KEY, DS_KEY, WAV, routing.probe(SF_KEY, b"probe-only"))
    assert (text, platform) == ("formal text", routing.SILICONFLOW)
    assert len(reqs) == 2, reqs
    first, second = reqs
    assert first["host"] == SF_HOST and second["host"] == SF_HOST
    assert first["url"] == SF_URL and second["url"] == SF_URL
    assert WAV not in first["body"] and WAV in second["body"]


def test_transcribe_limited_probe_clears_then_formal_429():
    script = [ok("discarded"), err429(), ok("fallback text")]
    with fake_network(script) as reqs:
        text, platform = routing.transcribe(SF_KEY, DS_KEY, WAV, routing.probe(SF_KEY, b"probe-only"))
    assert (text, platform) == ("fallback text", routing.DEEPSEEK)
    hosts = [r["host"] for r in reqs]
    assert hosts == [SF_HOST, SF_HOST, routing.DS_HOST], hosts


def test_transcribe_timeout_never_falls_back():
    with fake_network([reply(header_exc=TimeoutError("sim"))]) as reqs:
        expect_raises(
            asr.ASRTimeoutError, routing.transcribe, SF_KEY, DS_KEY, WAV, False
        )
    assert len(reqs) == 1, reqs


def test_transcribe_connection_error_never_falls_back():
    with fake_network([reply(send_exc=OSError("down"))]) as reqs:
        expect_raises(
            asr.ASRConnectionError, routing.transcribe,
            SF_KEY, DS_KEY, WAV, False,
        )
    assert len(reqs) == 1, reqs


def test_deepseek_failure_propagates():
    with fake_network([err429(), reply(503, b"upstream busy")]) as reqs:
        exc = expect_raises(
            asr.ASRAPIError, routing.transcribe, SF_KEY, DS_KEY, WAV, False
        )
    assert exc.status == 503
    assert "deepseek" in str(exc).lower()
    assert len(reqs) == 2, reqs


def test_deepseek_connection_failure_propagates():
    script = [err429(), reply(send_exc=OSError("net down"))]
    with fake_network(script):
        expect_raises(
            asr.ASRConnectionError, routing.transcribe,
            SF_KEY, DS_KEY, WAV, False,
        )


def test_deepseek_bad_payload_propagates():
    for body in (b"not-json{", b'{"no_text":1}'):
        script = [err429(), reply(200, body)]
        with fake_network(script):
            exc = expect_raises(
                asr.ASRAPIError, routing.transcribe,
                SF_KEY, DS_KEY, WAV, False,
            )
        assert exc.status == 200, body


# ------------------------------------------------------------- 百炼

def test_transcribe_bailian_ignored_when_siliconflow_ok():
    with fake_network([ok("hi")]) as reqs:
        text, platform = routing.transcribe(
            SF_KEY, DS_KEY, WAV, False, bailian_key=BL_KEY)
    assert (text, platform) == ("hi", routing.SILICONFLOW)
    assert len(reqs) == 1, reqs


def test_transcribe_bailian_skipped_without_key():
    for bl in ("", None):
        with fake_network([err429(), ok("deep says")]) as reqs:
            text, platform = routing.transcribe(
                SF_KEY, DS_KEY, WAV, False, bailian_key=bl)
        assert (text, platform) == ("deep says", routing.DEEPSEEK)
        assert [r["host"] for r in reqs] == [SF_HOST, routing.DS_HOST]


def test_transcribe_429_falls_back_to_bailian():
    with fake_network([err429(), bl_ok("百炼说")]) as reqs:
        text, platform = routing.transcribe(
            SF_KEY, DS_KEY, WAV, False, bailian_key=BL_KEY)
    assert (text, platform) == ("百炼说", routing.BAILIAN)
    sf_req, bl_req = reqs
    assert sf_req["host"] == SF_HOST and sf_req["url"] == SF_URL
    assert bl_req["host"] == routing.BL_HOST
    assert bl_req["url"] == routing.BL_ENDPOINT
    assert bl_req["method"] == "POST"
    assert bl_req["headers"]["Authorization"] == "Bearer " + BL_KEY
    assert bl_req["headers"]["Content-Type"] == "application/json"
    payload = json.loads(bl_req["body"].decode("utf-8"))
    assert payload["model"] == routing.BL_MODEL
    messages = payload["messages"]
    assert len(messages) == 1 and messages[0]["role"] == "user"
    blocks = messages[0]["content"]
    assert len(blocks) == 1 and blocks[0]["type"] == "input_audio"
    audio = blocks[0]["input_audio"]["data"]
    expected = "data:audio/wav;base64," + base64.b64encode(WAV).decode("ascii")
    assert audio == expected


def test_bailian_extracts_message_content_as_is():
    """choices[0].message.content 原样返回 (不裁空白), 其余字段忽略。"""
    body = json.dumps({
        "id": "chatcmpl-x",
        "model": routing.BL_MODEL,
        "choices": [{
            "index": 0,
            "finish_reason": "stop",
            "message": {"role": "assistant", "content": "  百炼文本  "},
        }],
    }).encode("utf-8")
    script = [err429(), reply(200, body)]
    with fake_network(script):
        text, platform = routing.transcribe(
            SF_KEY, DS_KEY, WAV, False, bailian_key=BL_KEY)
    assert text == "  百炼文本  "
    assert platform == routing.BAILIAN


def test_transcribe_bailian_429_falls_through_to_deepseek():
    script = [err429(), err429(), ok("deep again")]
    with fake_network(script) as reqs:
        text, platform = routing.transcribe(
            SF_KEY, DS_KEY, WAV, False, bailian_key=BL_KEY)
    assert (text, platform) == ("deep again", routing.DEEPSEEK)
    hosts = [r["host"] for r in reqs]
    assert hosts == [SF_HOST, routing.BL_HOST, routing.DS_HOST], hosts


def test_transcribe_bailian_429_without_deepseek_raises_bailian_error():
    with fake_network([err429(), err429()]) as reqs:
        exc = expect_raises(
            asr.ASRAPIError, routing.transcribe, SF_KEY, "", WAV, False,
            bailian_key=BL_KEY)
    assert exc.status == 429
    assert "bailian" in str(exc).lower()
    assert len(reqs) == 2, reqs


def test_bailian_failure_propagates():
    with fake_network([err429(), reply(401, b"bad key")]) as reqs:
        exc = expect_raises(
            asr.ASRAPIError, routing.transcribe, SF_KEY, DS_KEY, WAV, False,
            bailian_key=BL_KEY)
    assert exc.status == 401
    assert "bailian" in str(exc).lower()
    assert len(reqs) == 2, reqs


def test_bailian_bad_payload_propagates():
    for body in (
        b"not-json{",
        b'{"choices":[]}',
        b'{"choices":[{"message":{"content":null}}]}',
    ):
        script = [err429(), reply(200, body)]
        with fake_network(script):
            exc = expect_raises(
                asr.ASRAPIError, routing.transcribe, SF_KEY, DS_KEY, WAV,
                False, bailian_key=BL_KEY)
        assert exc.status == 200, body


def test_bailian_error_messages_do_not_leak_keys():
    body = json.dumps({"message": "bad key: " + BL_KEY}).encode()
    script = [err429(), reply(401, body)]
    with fake_network(script):
        exc = expect_raises(
            asr.ASRAPIError, routing.transcribe, SF_KEY, DS_KEY, WAV, False,
            bailian_key=BL_KEY)
    assert BL_KEY not in str(exc)
    assert SF_KEY not in str(exc)
    assert "***" in str(exc)


# ------------------------------------------------------------- order

def test_transcribe_order_starts_with_bailian():
    with fake_network([bl_ok("bl first")]) as reqs:
        text, platform = routing.transcribe(
            SF_KEY, DS_KEY, WAV, False,
            order=(routing.BAILIAN, routing.SILICONFLOW, routing.DEEPSEEK),
            bailian_key=BL_KEY)
    assert (text, platform) == ("bl first", routing.BAILIAN)
    assert len(reqs) == 1 and reqs[0]["host"] == routing.BL_HOST


def test_transcribe_order_controls_fallback_sequence():
    """三平台任意顺序: 429 后按 order 接力, 而非固定 sf->bl->ds。"""
    script = [err429(), err429(), ok("sf last")]
    order = (routing.BAILIAN, routing.DEEPSEEK, routing.SILICONFLOW)
    with fake_network(script) as reqs:
        text, platform = routing.transcribe(
            SF_KEY, DS_KEY, WAV, False, order=order, bailian_key=BL_KEY)
    assert (text, platform) == ("sf last", routing.SILICONFLOW)
    hosts = [r["host"] for r in reqs]
    assert hosts == [routing.BL_HOST, routing.DS_HOST, SF_HOST], hosts


def test_transcribe_limited_skips_siliconflow_anywhere_in_order():
    script = [bl_ok("bl via limited")]
    order = (routing.SILICONFLOW, routing.BAILIAN, routing.DEEPSEEK)
    with fake_network(script) as reqs:
        text, platform = routing.transcribe(
            SF_KEY, DS_KEY, WAV, True, order=order, bailian_key=BL_KEY)
    assert (text, platform) == ("bl via limited", routing.BAILIAN)
    assert len(reqs) == 1 and reqs[0]["host"] == routing.BL_HOST


def test_transcribe_rejects_invalid_order():
    for bad in (
        ("siliconflow", "bogus"),   # 未知标识
        ("deepseek", "deepseek"),   # 重复
        ("siliconflow", 42),        # 非字符串元素
    ):
        with fake_network([]):
            expect_raises(
                ValueError, routing.transcribe,
                SF_KEY, DS_KEY, WAV, False, order=bad)
    for bad in ("siliconflow", 123):  # 字符串/非序列
        with fake_network([]):
            expect_raises(
                TypeError, routing.transcribe,
                SF_KEY, DS_KEY, WAV, False, order=bad)


def test_transcribe_keyless_order_raises_without_dispatch():
    for order in ((), ("deepseek",)):
        with fake_network([]) as reqs:
            expect_raises(
                ValueError, routing.transcribe, SF_KEY, "", WAV, False,
                order=order)
        assert reqs == []


# --------------------------------------------------------- 参数校验

def test_transcribe_argument_errors():
    with fake_network([]):
        expect_raises(
            TypeError, routing.transcribe, SF_KEY, DS_KEY, "nope", False
        )
        expect_raises(
            ValueError, routing.transcribe, SF_KEY, DS_KEY, b"", False
        )
        expect_raises(TypeError, routing.transcribe, SF_KEY, 123, WAV, False)


def test_transcribe_argument_errors_new_keywords():
    with fake_network([]):
        expect_raises(
            TypeError, routing.transcribe, SF_KEY, DS_KEY, WAV, False,
            bailian_key=123)
        expect_raises(
            TypeError, routing.transcribe, SF_KEY, DS_KEY, WAV, False,
            on_send="nope")


# ------------------------------------------------------------- 脱敏

def test_error_messages_do_not_leak_keys():
    body = json.dumps({"message": "bad key: " + DS_KEY}).encode()
    script = [err429(), reply(401, body)]
    with fake_network(script):
        exc = expect_raises(
            asr.ASRAPIError, routing.transcribe, SF_KEY, DS_KEY, WAV, False
        )
    msg = str(exc)
    assert DS_KEY not in msg
    assert SF_KEY not in msg
    assert "***" in msg


def test_send_failure_messages_do_not_leak_keys():
    leaky = OSError("send failed for Bearer " + DS_KEY)
    script = [err429(), reply(send_exc=leaky)]
    with fake_network(script):
        exc = expect_raises(
            asr.ASRConnectionError, routing.transcribe,
            SF_KEY, DS_KEY, WAV, False,
        )
    assert DS_KEY not in str(exc)


# ------------------------------------------------------------- on_send

def test_on_send_runs_once_per_dispatch_on_caller_thread():
    seen = []

    def record(provider):
        seen.append(
            (provider, threading.current_thread() is threading.main_thread()))

    script = [err429(), err429(), ok("done")]
    with fake_network(script) as reqs:
        text, platform = routing.transcribe(
            SF_KEY, DS_KEY, WAV, False, bailian_key=BL_KEY, on_send=record)
    assert text == "done"
    assert [p for p, _ in seen] == [
        routing.SILICONFLOW, routing.BAILIAN, routing.DEEPSEEK]
    assert all(on_main for _, on_main in seen), seen
    assert len(reqs) == 3, reqs


def test_on_send_error_stops_dispatch():
    class Cancelled(Exception):
        pass

    def boom(provider):
        raise Cancelled(provider)

    with fake_network([]) as reqs:
        exc = expect_raises(
            Cancelled, routing.transcribe, SF_KEY, DS_KEY, WAV, False,
            on_send=boom)
    assert exc.args == (routing.SILICONFLOW,)
    assert reqs == []


# ------------------------------------------------------------- 对冲

def test_hedge_default_is_two_seconds():
    assert routing.HEDGE_AFTER == 2.0


def test_hedge_fires_concurrent_backup_after_delay():
    """主平台 HEDGE_AFTER 无果 -> 并发派出备用; 备用先成即胜。"""
    gate = threading.Event()
    script = [reply(200, b"", block=gate), ok("backup wins")]
    with hedge_delay(), fake_network(script) as reqs:
        try:
            text, platform = routing.transcribe(
                SF_KEY, DS_KEY, WAV, False,
                order=(routing.SILICONFLOW, routing.DEEPSEEK))
        finally:
            gate.set()
            join_background()
    assert (text, platform) == ("backup wins", routing.DEEPSEEK)
    hosts = [r["host"] for r in reqs]
    assert hosts == [SF_HOST, routing.DS_HOST], hosts
    assert len(reqs) == 2, reqs


def test_hedge_slow_main_beats_failed_backup():
    """对冲派出的备用 429 时仍等主平台; 主平台后到成功照样取胜。"""
    gate = threading.Event()
    release = threading.Timer(MAIN_RELEASE_AT, gate.set)
    release.daemon = True
    release.start()
    sent = []
    script = [ok("main wins", block=gate), err429()]
    with hedge_delay(), fake_network(script) as reqs:
        try:
            text, platform = routing.transcribe(
                SF_KEY, DS_KEY, WAV, False,
                order=(routing.SILICONFLOW, routing.DEEPSEEK),
                on_send=sent.append)
        finally:
            release.cancel()
            gate.set()
            join_background()
    assert (text, platform) == ("main wins", routing.SILICONFLOW)
    assert sent == [routing.SILICONFLOW, routing.DEEPSEEK]
    hosts = [r["host"] for r in reqs]
    assert hosts == [SF_HOST, routing.DS_HOST], hosts


def test_hedge_ladder_reaches_third_platform():
    """主、备1 都慢: 依次对冲到备2 (默认顺序 sf -> bl -> ds)。"""
    gates = [threading.Event(), threading.Event()]
    script = [
        reply(200, b"", block=gates[0]),
        reply(200, b"", block=gates[1]),
        ok("third wins"),
    ]
    sent = []
    with hedge_delay(), fake_network(script) as reqs:
        try:
            text, platform = routing.transcribe(
                SF_KEY, DS_KEY, WAV, False, bailian_key=BL_KEY,
                on_send=sent.append)
        finally:
            for gate in gates:
                gate.set()
            join_background()
    assert (text, platform) == ("third wins", routing.DEEPSEEK)
    hosts = [r["host"] for r in reqs]
    assert hosts == [SF_HOST, routing.BL_HOST, routing.DS_HOST], hosts
    assert sent == [routing.SILICONFLOW, routing.BAILIAN, routing.DEEPSEEK]


def test_hedge_all_failed_raises_last_dispatched_error():
    """对冲后全军覆没: 抛最后派发平台的异常 (与旧转投口径一致)。"""
    gate = threading.Event()
    release = threading.Timer(MAIN_RELEASE_AT, gate.set)
    release.daemon = True
    release.start()
    script = [reply(200, b"", block=gate), err429()]
    with hedge_delay(), fake_network(script) as reqs:
        try:
            exc = expect_raises(
                asr.ASRAPIError, routing.transcribe, SF_KEY, DS_KEY, WAV,
                False, order=(routing.SILICONFLOW, routing.DEEPSEEK))
        finally:
            release.cancel()
            gate.set()
            join_background()
    assert exc.status == 429
    assert "deepseek" in str(exc).lower()
    assert len(reqs) == 2, reqs


# --------------------------------------------------------- 并发结果取舍

def test_blank_text_returns_without_fallback():
    """顺序路径: 空白文本是合法结果, 无在途立即返回, 不触发转投。"""
    with fake_network([ok("")]) as reqs:
        text, platform = routing.transcribe(SF_KEY, DS_KEY, WAV, False)
    assert (text, platform) == ("", routing.SILICONFLOW)
    assert len(reqs) == 1, reqs  # 空白不是 429, 不派备用


def test_concurrent_blank_waits_for_inflight_text():
    """并发时空白不抢先: 备用先回空白, 等在途主平台后到的非空文本。"""
    gate = threading.Event()
    release = threading.Timer(MAIN_RELEASE_AT, gate.set)
    release.daemon = True
    release.start()
    script = [ok("late text", block=gate), ok("")]  # 主慢/非空, 备快/空白
    with hedge_delay(), fake_network(script) as reqs:
        try:
            text, platform = routing.transcribe(
                SF_KEY, DS_KEY, WAV, False,
                order=(routing.SILICONFLOW, routing.DEEPSEEK))
        finally:
            release.cancel()
            gate.set()
            join_background()
    assert (text, platform) == ("late text", routing.SILICONFLOW)
    hosts = [r["host"] for r in reqs]
    assert hosts == [SF_HOST, routing.DS_HOST], hosts


def test_concurrent_blank_preferred_over_failures():
    """在途全部失败后不抛异常: 返回最早的空白结果。"""
    gate = threading.Event()
    release = threading.Timer(MAIN_RELEASE_AT, gate.set)
    release.daemon = True
    release.start()
    script = [ok("", block=gate), err429()]  # 主慢/空白, 备 429
    with hedge_delay(), fake_network(script) as reqs:
        try:
            text, platform = routing.transcribe(
                SF_KEY, DS_KEY, WAV, False,
                order=(routing.SILICONFLOW, routing.DEEPSEEK))
        finally:
            release.cancel()
            gate.set()
            join_background()
    assert (text, platform) == ("", routing.SILICONFLOW)
    hosts = [r["host"] for r in reqs]
    assert hosts == [SF_HOST, routing.DS_HOST], hosts
    assert len(reqs) == 2, reqs


def test_latest_dispatch_429_relays_immediately():
    """最新派发平台 429: 不等早前在途请求, 立即接力下一平台。"""
    gate = threading.Event()
    release = threading.Timer(MAIN_RELEASE_AT, gate.set)
    release.daemon = True
    release.start()
    script = [
        ok("late main", block=gate),  # 主平台慢, 后到非空
        err429(),                     # 对冲出的百炼 429 (最新派发)
        ok("rescue"),                 # 立即接力的 DeepSeek
    ]
    with hedge_delay(), fake_network(script) as reqs:
        try:
            text, platform = routing.transcribe(
                SF_KEY, DS_KEY, WAV, False, bailian_key=BL_KEY)
        finally:
            release.cancel()
            gate.set()
            join_background()
    assert (text, platform) == ("rescue", routing.DEEPSEEK)
    hosts = [r["host"] for r in reqs]
    assert hosts == [SF_HOST, routing.BL_HOST, routing.DS_HOST], hosts
    assert len(reqs) == 3, reqs


def test_earlier_late_429_does_not_trigger_relay():
    """早前平台的迟到 429 只记账: 不触发转投, 按最新派发的失败收尾。"""
    gate = threading.Event()
    release = threading.Timer(0.4, gate.set)  # 晚于对冲派发 (0.3), 早于下一次对冲线 (0.6)
    release.daemon = True
    release.start()
    script = [
        reply(429, b"late limited", block=gate),  # 主平台迟到 429 (早前)
        reply(401, b"bad key"),                   # 对冲出的百炼 401 (最新)
    ]
    with hedge_delay(0.3), fake_network(script) as reqs:
        try:
            exc = expect_raises(
                asr.ASRAPIError, routing.transcribe, SF_KEY, DS_KEY, WAV,
                False, bailian_key=BL_KEY)
        finally:
            release.cancel()
            gate.set()
            join_background()
    assert exc.status == 401
    assert "bailian" in str(exc).lower()
    hosts = [r["host"] for r in reqs]
    assert hosts == [SF_HOST, routing.BL_HOST], hosts  # DeepSeek 未被触发
    assert len(reqs) == 2, reqs


def test_pool_exclusive_and_isolated():
    with fake_network([]), contextlib.ExitStack() as stack:
        pool = routing._pool
        first = pool.take(SF_HOST, SF_KEY, 1.5)
        first.sock, peer = socket.socketpair()
        stack.callback(peer.close)
        stack.callback(first.close)
        pool.release(first)
        assert pool.take(SF_HOST, SF_KEY, 20) is first
        assert first.sock.gettimeout() == 20
        other = pool.take(SF_HOST, SF_KEY, 20)
        assert other is not first
        pool.release(other)
        pool.release(first)
        assert other.closed and not first.closed
        assert pool.take(SF_HOST, "different-account", 20) is not first
        assert first.closed


def test_pool_drops_stale_or_readable_socket():
    for expired in (True, False):
        with fake_network([]), contextlib.ExitStack() as stack:
            pool = routing._pool
            conn = pool.take(SF_HOST, SF_KEY, 20)
            conn.sock, peer = socket.socketpair()
            stack.callback(peer.close)
            stack.callback(conn.close)
            if expired:
                conn._ptt_created -= 61
            else:
                peer.close()
            pool.release(conn)
            assert pool.take(SF_HOST, SF_KEY, 20) is not conn
            assert conn.closed


def test_all_providers_reuse_without_retry():
    for platform, response in (("siliconflow", ok), ("bailian", bl_ok), ("deepseek", ok)):
        with fake_network([response("one"), response("two"), {"read_exc": TimeoutError()}]) as reqs:
            def send():
                return routing.transcribe(SF_KEY, DS_KEY, WAV, order=[platform], bailian_key=BL_KEY)
            assert send() == ("one", platform)
            conn, _ = next(iter(routing._pool._idle.values()))
            conn.sock, peer = socket.socketpair()
            with peer, conn.sock:
                assert send() == ("two", platform)
                assert routing._pool._idle[conn.host][0] is conn
                try:
                    send()
                except asr.ASRTimeoutError:
                    pass
                else:
                    raise AssertionError("expected timeout")
                assert not routing._pool._idle and conn.closed and len(reqs) == 3


# ------------------------------------------------------------- 运行器

def _collect():
    return sorted(
        (name, fn) for name, fn in list(globals().items())
        if name.startswith("test_") and callable(fn)
    )


def main():
    tests = _collect()
    failures = []
    for name, fn in tests:
        try:
            fn()
        except Exception:
            failures.append(name)
            sys.stderr.write(f"FAIL {name}\n{traceback.format_exc()}\n")
        else:
            print(f"PASS {name}")
    if failures:
        sys.stderr.write(f"\n{len(failures)}/{len(tests)} tests failed\n")
        return 1
    print(f"\n{len(tests)} tests passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
