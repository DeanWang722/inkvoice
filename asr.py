"""SiliconFlow 语音识别 (ASR) 客户端 — 仅依赖 Python 标准库。

供 main.py 平铺导入: from asr import Client

接口:
    client = Client(key)            # key: SiliconFlow API Key (str)
    client.warmup()                 # 仅预建 TCP+TLS; 不发请求, 不产生计费
    text = client.transcribe(wav)   # wav: WAV 文件原始字节 -> 识别文本 (str)
    client.close()                  # 可选: 主动关闭底层连接 (幂等)

设计要点:
    - 复用 HTTP/1.1 keep-alive 连接; socket 超时贯穿连接/发送/读取全程;
    - 错误脱敏: 对外异常消息一律不含 API Key (并做长度截断);
    - 上传失败不自动重发，避免重复计费。
    - 异常一律带 status 属性: 服务端 HTTP 状态码 (int), 未到达 HTTP
      阶段的失败 (连接/超时/本地参数) 为 None。
    - 非线程安全: warmup/transcribe 并发时不会共用同一 socket, 但连接
      引用可能相互覆盖, 建议按 main.py 的用法时间上错开调用。

命令行自测 (不打印密钥):
    SILICONFLOW_API_KEY=... python3 asr.py in.wav
    成功打印识别文本并以 0 退出; 失败向 stderr 打印脱敏错误并以非零退出。
"""

from __future__ import annotations

import hashlib
import http.client
import json
import secrets
import select
import socket
import ssl
import threading
from time import monotonic
from telemetry import Exchange

__all__ = [
    "Client",
    "ASRError",
    "ASRConnectionError",
    "ASRTimeoutError",
    "ASRAPIError",
]


class ASRError(Exception):
    """ASR 客户端异常基类。消息已脱敏, 不含 API Key。

    所有实例带 status 属性: 服务端已返回 HTTP 响应时为状态码 (int),
    其余失败 (连接/超时/本地参数校验) 为 None。
    """

    status: int | None = None


class ASRConnectionError(ASRError):
    """连接/发送/读取失败 (在排除重复计费风险后仍未成功)。"""


class ASRTimeoutError(ASRConnectionError):
    """超时。请求可能已被服务端处理, 本客户端不自动重试。"""


class ASRAPIError(ASRError):
    """服务端返回非 2xx, 或响应不是含 text 字段的 JSON。

    status 为触发异常那次响应的 HTTP 状态码; 2xx 但响应内容异常时
    也如实携带该 2xx 状态。
    """

    def __init__(self, *args: object, status: int | None = None) -> None:
        super().__init__(*args)
        self.status = status


def close_quietly(conn):
    try:
        conn.close()
    except Exception:
        pass


class ConnectionPool:
    """每个主机最多留一个空闲连接；取出即独占，不串用不同账户的连接。"""

    def __init__(self):
        self._lock = threading.Lock()
        self._idle = {}

    def take(self, host, key, timeout):
        identity = hashlib.sha256(key.encode("ascii")).digest()
        with self._lock:
            previous = self._idle.pop(host, None)
        if previous is not None:
            conn, returned = previous
            now = monotonic()
            try:
                if (identity == conn._ptt_identity and now - returned < 30
                        and now - conn._ptt_created < 60 and conn.sock is not None
                        and not select.select([conn.sock], [], [], 0)[0]):
                    # 限流探测和正式识别使用不同的超时。
                    conn.sock.settimeout(timeout)
                    conn.timeout = timeout
                    return conn
            except (OSError, ValueError):
                pass
            close_quietly(conn)
        conn = http.client.HTTPSConnection(host, timeout=timeout, context=ssl.create_default_context())
        conn._ptt_created = monotonic()
        conn._ptt_identity = identity
        return conn

    def release(self, conn):
        with self._lock:
            previous = self._idle.get(conn.host)
            self._idle[conn.host] = (conn, monotonic())
        if previous is not None:
            close_quietly(previous[0])


class Client:
    """POST api.siliconflow.cn/v1/audio/transcriptions 的最小客户端。"""

    HOST = "api.siliconflow.cn"
    ENDPOINT = "/v1/audio/transcriptions"
    MODEL = "FunAudioLLM/SenseVoiceSmall"
    DEFAULT_TIMEOUT = 60.0
    _SNIPPET_MAX = 200

    def __init__(self, key: str, timeout: float = DEFAULT_TIMEOUT, *, pool=None) -> None:
        if not isinstance(key, str) or not key:
            raise ValueError("key must be a non-empty string")
        # 拦截非法字符: 避免其经 http.client 的头校验以回显形式出现在
        # 异常消息里 (泄密通道)。sk- 密钥天然满足本检查。
        if not key.isascii() or not key.isprintable():
            raise ValueError("key must consist of ASCII printable characters")
        self._key = key
        self.timeout = float(timeout)
        self._pool = pool
        self._conn: http.client.HTTPSConnection | None = None

    def __repr__(self) -> str:
        return (
            f"<{type(self).__name__} host={self.HOST!r} "
            f"connected={self._conn is not None}>"
        )

    # ---------------------------------------------------------- 连接管理

    def _new_conn(self) -> http.client.HTTPSConnection:
        return http.client.HTTPSConnection(
            self.HOST,
            timeout=self.timeout,
            context=ssl.create_default_context(),
        )

    def _drop_conn(self) -> None:
        conn, self._conn = self._conn, None
        if conn is not None:
            close_quietly(conn)

    def close(self) -> None:
        """主动关闭底层连接 (幂等, 可选调用)。"""
        self._drop_conn()

    def warmup(self) -> None:
        """预建 TCP+TLS 连接: 仅握手, 不发送任何 HTTP 请求, 不产生计费。

        之后首次 transcribe() 复用该连接, 省去握手延迟; 重复调用会丢弃
        旧连接并重建。
        """
        self._drop_conn()
        conn = self._new_conn()
        try:
            conn.connect()  # 只建 socket 并完成 TLS 握手, 不发 HTTP 字节
        except Exception as exc:
            close_quietly(conn)
            raise ASRConnectionError(
                f"warmup failed: {self._safe(exc)}"
            ) from None
        self._conn = conn

    # ---------------------------------------------------------- 请求

    def transcribe(self, wav: bytes) -> str:
        """上传 WAV 原始字节, 返回识别文本。

        成功: 返回响应 JSON 的 "text" (str; 纯静音可能是空串)。
        失败: 抛 ASRError 子类 (消息脱敏)。已完整发出的请求绝不自动重试,
              因此不会重复计费。
        """
        if not isinstance(wav, (bytes, bytearray, memoryview)):
            raise TypeError("wav must be bytes-like")
        wav = bytes(wav)
        if not wav:
            raise ValueError("wav is empty")

        body, content_type = self._multipart(wav)
        headers = {
            "Authorization": "Bearer " + self._key,
            "Content-Type": content_type,
            "Accept": "application/json",
            "Content-Length": str(len(body)),
        }

        conn = self._conn
        from_pool = False
        if conn is None:
            if self._pool is not None:
                conn = self._pool.take(self.HOST, self._key, self.timeout)
                from_pool = True
            else:
                conn = self._new_conn()
        exchange = Exchange("siliconflow")
        try:
            exchange.send(conn, "POST", self.ENDPOINT, body=body, headers=headers)
        except Exception as exc:
            close_quietly(conn)
            self._conn = None
            error = ASRTimeoutError if isinstance(exc, TimeoutError) else ASRConnectionError
            raise error("request send failed") from None
        self._conn = conn

        # ---- 响应阶段: 任何失败/超时都不重试 (避免重复计费) ----
        resp, raw = self._read_response(conn, exchange)

        if resp.will_close:
            self._drop_conn()
        elif from_pool:
            # 池借出的连接用完归还；warmup/未池化连接不进入池。
            self._conn = None
            self._pool.release(conn)
        else:
            self._conn = conn  # warmup 或未池化连接, 留给本客户端复用

        status = resp.status
        if not 200 <= status < 300:
            raise ASRAPIError(
                f"HTTP {status}{self._detail(raw)}", status=status
            )
        try:
            data = json.loads(raw.decode("utf-8", "replace"))
        except ValueError:
            raise ASRAPIError(
                f"invalid JSON response{self._detail(raw)}", status=status
            ) from None
        if not isinstance(data, dict) or not isinstance(data.get("text"), str):
            raise ASRAPIError(
                f"response missing 'text'{self._detail(raw)}", status=status
            )
        return data["text"]

    # ---------------------------------------------------------- 内部工具

    def _read_response(
        self, conn: http.client.HTTPSConnection, exchange: Exchange
    ) -> tuple[http.client.HTTPResponse, bytes]:
        """读取完整响应; 任何异常都清理连接并转为脱敏的 ASRError。"""
        try:
            resp = exchange.response(conn)
        except http.client.RemoteDisconnected as exc:
            self._drop_conn()
            raise ASRConnectionError(
                "server closed connection without response; 为避免重复计费"
                "不自动重试, 需要时请调用方自行决定是否重试"
                f" [{self._safe(exc)}]"
            ) from None
        except (TimeoutError, socket.timeout) as exc:
            self._drop_conn()
            raise ASRTimeoutError(
                f"response header timeout: {self._safe(exc)}"
            ) from None
        except Exception as exc:
            self._drop_conn()
            raise ASRConnectionError(
                f"response header read failed: {self._safe(exc)}"
            ) from None
        try:
            raw = exchange.read(resp)
        except (TimeoutError, socket.timeout) as exc:
            self._drop_conn()
            raise ASRTimeoutError(
                f"response body timeout: {self._safe(exc)}"
            ) from None
        except Exception as exc:
            self._drop_conn()
            raise ASRConnectionError(
                f"response body read failed: {self._safe(exc)}"
            ) from None
        return resp, raw

    def _multipart(self, wav: bytes) -> tuple[bytes, str]:
        while True:
            boundary = "----asr-" + secrets.token_hex(16)
            if boundary.encode("ascii") not in wav:
                break
        head = (
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="model"\r\n\r\n'
            f"{self.MODEL}\r\n"
            f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="file"; '
            f'filename="audio.wav"\r\n'
            f"Content-Type: audio/wav\r\n\r\n"
        ).encode("ascii")
        tail = f"\r\n--{boundary}--\r\n".encode("ascii")
        return head + wav + tail, f"multipart/form-data; boundary={boundary}"

    def _safe(self, exc: BaseException) -> str:
        """异常消息脱敏: 截断并抹去 API Key。"""
        msg = f"{type(exc).__name__}: {exc}"
        if self._key:
            msg = msg.replace(self._key, "***")
        return msg[: self._SNIPPET_MAX]

    def _snippet(self, raw: bytes) -> str:
        text = raw.decode("utf-8", "replace").strip()
        if self._key:
            text = text.replace(self._key, "***")
        return text[: self._SNIPPET_MAX]

    def _detail(self, raw: bytes) -> str:
        snippet = self._snippet(raw)
        return f": {snippet}" if snippet else " (empty body)"


if __name__ == "__main__":
    # 最小自测入口 (不打印密钥):
    #   SILICONFLOW_API_KEY=... python3 asr.py in.wav
    import os
    import sys

    if len(sys.argv) != 2 or not os.environ.get("SILICONFLOW_API_KEY"):
        sys.stderr.write(
            "usage: SILICONFLOW_API_KEY=... python3 asr.py <in.wav>\n"
        )
        sys.exit(2)
    try:
        with open(sys.argv[1], "rb") as fh:
            audio = fh.read()
    except OSError as exc:
        sys.stderr.write(f"read wav failed: {exc}\n")
        sys.exit(2)
    _client = Client(os.environ["SILICONFLOW_API_KEY"])
    try:
        _client.warmup()
        sys.stdout.write(_client.transcribe(audio) + "\n")
    except ASRError as exc:
        sys.stderr.write(f"asr failed: {exc}\n")
        sys.exit(1)
