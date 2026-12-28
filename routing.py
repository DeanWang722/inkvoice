"""硅基流动 / 阿里云百炼 / DeepSeek 三平台 ASR 路由 — 仅依赖 Python 标准库。

背景: 硅基流动 FunAudioLLM/SenseVoiceSmall 为免费模型, 密集使用会触发
HTTP 429 限流。本模块按调用方给定的 order 顺序尝试三个平台; 某平台返回
429 后立即接力下一平台, 最近一次派发 HEDGE_AFTER 秒 (默认 2 秒) 仍无任
何结果时并发派出下一平台 (对冲备用), 先成功先得:

    siliconflow  api.siliconflow.cn/v1/audio/transcriptions (asr.Client)
    bailian      dashscope.aliyuncs.com/compatible-mode/v1/chat/completions
                 (百炼 qwen3-asr-flash: JSON 体含 model 与 messages, user
                 消息 content 为 input_audio 块, 其 data 内嵌
                 data:audio/wav;base64 的 WAV 数据 URI; 转写文本取响应
                 JSON 的 choices[0].message.content)
    deepseek     api.deepseek.com/v1/tools/asr (multipart 仅含 file 字段)

供 main.py 平铺导入: from routing import probe, transcribe

接口:
    limited = probe(sf, wav)   # 仅 HTTP 429 -> True, 其余失败 -> False
    text, platform = transcribe(sf, ds, wav, limited=False, *,
                                order=DEFAULT_ORDER, bailian_key=None,
                                on_send=None)

    sf / ds / bailian_key 为密钥字符串; ds 与 bailian_key 可为空串或
    None, 为空的平台绝不派发。platform 为三平台英文标识之一。order 为
    三平台英文标识的任意非空序列 (允许子集, 不许重复), 默认
    (siliconflow, bailian, deepseek)。limited=True 表示静音探测已确认
    硅基流动 429, 无论硅基流动位于 order 何处都跳过它。on_send(provider)
    在每次实际派发前于调用线程执行一次; 其抛出的异常 (如取消) 原样上
    抛并中止后续派发。

接力与对冲 (转投只认 429, 与旧行为一致):
     1. 最新派发平台返回 429 且仍有后续已配置平台 -> 立即顺序转投
        下一平台 (与是否还有在途请求无关); 早前平台的迟到 429 只记
        账, 不提前触发转投。
     2. 最近一次派发 HEDGE_AFTER 秒仍无任何非空结果且仍有后续平台
        -> 并发派出下一平台; 在途请求不放弃。
     3. 结果取舍: 任一平台先完成非空文本即返回 (先到先得), 其余在
        途请求的结果被丢弃 (后台线程自清理, 已发出的请求可能照常计
        费); 空白文本不抢先 —— 等在途请求出非空, 在途全部结束仍无
        非空时返回最早的空白 (无在途即可返回空); 其余失败 (连接/
        超时/其他 HTTP 状态) 不触发转投, 全部失败且无空白时抛出最
        后派发平台的异常 (复用 asr 异常类型并带 status)。

探测: probe 仅针对硅基流动, 只上传调用方给的合成静音; 探测慢/超时/网
络失败一律返回 False, 绝不因此跳过主平台 —— 只有明确的 429 才跳过。
每条重新探测, 不继承上次结果。

其余: 所有对外消息一律不含 API Key。按主机和账户复用空闲连接，可
并发调用; 旧位置参数接口 transcribe(sf, ds, wav, limited) 保
持不变, 不传新关键字时行为与旧版一致。
"""

from __future__ import annotations

import base64
import json
import secrets
import socket
import threading
from contextlib import closing
from contextvars import copy_context
from time import monotonic

import asr
from telemetry import Exchange

__all__ = [
    "probe",
    "transcribe",
    "SILICONFLOW",
    "BAILIAN",
    "DEEPSEEK",
    "DEFAULT_ORDER",
]

SILICONFLOW = "siliconflow"
BAILIAN = "bailian"
DEEPSEEK = "deepseek"

# 三平台默认尝试顺序; order 关键字可传任意排列或子集。
DEFAULT_ORDER = (SILICONFLOW, BAILIAN, DEEPSEEK)
_PLATFORMS = frozenset(DEFAULT_ORDER)

# 百炼 qwen3-asr-flash 实测走的 OpenAI 兼容 chat 接口 (DashScope)。
BL_HOST = "dashscope.aliyuncs.com"
BL_ENDPOINT = "/compatible-mode/v1/chat/completions"
BL_MODEL = "qwen3-asr-flash"

DS_HOST = "api.deepseek.com"
DS_ENDPOINT = "/v1/tools/asr"

DEFAULT_TIMEOUT = 20.0
# 对冲等待: 最近一次派发这么多秒仍无任何结果, 就并发派出下一平台。
HEDGE_AFTER = 2.0
_SNIPPET_MAX = 200
_pool = asr.ConnectionPool()


def probe(sf: str, wav: bytes) -> bool:
    """探测硅基流动是否正在对 sf 限流: 仅 HTTP 429 返回 True。

    其余任何结果 —— 转写成功、其他 HTTP 状态、连接/超时失败、Key 无
    效 —— 一律返回 False, 不抛 ASR 异常 (wav 非字节或为空仍抛
    TypeError/ValueError)。探测上传调用方给的 wav: 若成功, 转写文本被
    丢弃; 若被 429 拒绝则不会计费。探测慢 (超时) 同样返回 False: 主
    平台不会因探测迟缓被跳过, 只有明确的 429 才跳过。
    """
    if not isinstance(wav, (bytes, bytearray, memoryview)):
        raise TypeError("wav must be bytes-like")
    wav = bytes(wav)
    if not wav:
        raise ValueError("wav is empty")
    try:
        with closing(asr.Client(sf, timeout=1.5, pool=_pool)) as client:
            client.transcribe(wav)
    except asr.ASRAPIError as exc:
        return exc.status == 429
    except (asr.ASRError, ValueError):
        # ValueError: Key 为空/非字符串/含非法字符; 其余为网络层失败。
        return False
    return False


def transcribe(
    sf: str,
    ds: str | None,
    wav: bytes,
    limited: bool = False,
    *,
    order: tuple[str, ...] = DEFAULT_ORDER,
    bailian_key: str | None = None,
    on_send=None,
) -> tuple[str, str]:
    """转写 wav: 按 order 顺序尝试三平台, 429 接力, 2 秒对冲并发。

    返回 (text, platform), platform 为三平台英文标识之一。sf / ds /
    bailian_key 为密钥字符串; ds 与 bailian_key 可为空串或 None, 为空
    的平台绝不派发 (硅基流动的 Key 沿用 asr.Client 的派发时校验)。

    limited=True 表示本条静音探测已确认硅基流动 429, 跳过 order 中的
    硅基流动; 若因此无任何可派发平台, 抛 status=429 的 ASRAPIError
    (旧语义)。order 只接受三平台英文标识的非空、去重序列, 否则抛
    TypeError/ValueError。on_send(provider) 在每次实际派发前于调用线
    程执行一次, 其异常原样上抛。
    """
    if ds is None:
        ds = ""
    if not isinstance(ds, str):
        raise TypeError("ds must be a str or None")
    if not isinstance(wav, (bytes, bytearray, memoryview)):
        raise TypeError("wav must be bytes-like")
    wav = bytes(wav)
    if not wav:
        raise ValueError("wav is empty")
    if bailian_key is None:
        bailian_key = ""
    if not isinstance(bailian_key, str):
        raise TypeError("bailian_key must be a str or None")
    if on_send is not None and not callable(on_send):
        raise TypeError("on_send must be callable")
    order = _check_order(order)

    plan = _plan(order, sf, ds, bailian_key, bool(limited))
    if not plan:
        if limited:
            raise asr.ASRAPIError(
                "HTTP 429 (probe): rate limited and no fallback key",
                status=429,
            )
        raise ValueError("no platform to try: no platform in order has a key")
    return _run(plan, wav, on_send)


# ------------------------------------------------------------ 顺序与派发

def _check_order(order: object) -> tuple[str, ...]:
    """校验 order: 只接受三平台英文标识组成的非空、去重序列。"""
    if isinstance(order, str) or not isinstance(order, (list, tuple)):
        raise TypeError("order must be a list or tuple of platform names")
    names = tuple(order)
    if not names:
        raise ValueError("order is empty")
    seen: set[str] = set()
    for name in names:
        if not isinstance(name, str) or name not in _PLATFORMS:
            raise ValueError(f"order contains unknown platform: {name!r}")
        if name in seen:
            raise ValueError(f"order contains duplicate platform: {name!r}")
        seen.add(name)
    return names


def _plan(
    order: tuple[str, ...], sf: str, ds: str, bailian_key: str, limited: bool
) -> list:
    """把 order 折算成待派发计划 [(平台名, 派发函数)], 保持 order 顺序。

    limited=True 时跳过硅基流动 (探测已确认 429); ds / bailian_key 为
    空的平台不派发; 硅基流动即使 Key 为空也保留在计划里, 由
    asr.Client 在派发时校验并抛错 (与旧版一致)。
    """
    plan = []
    for name in order:
        if name == SILICONFLOW:
            if not limited:
                plan.append((name, _leg_siliconflow(sf)))
        elif name == BAILIAN:
            if bailian_key:
                plan.append((name, _leg_bailian(bailian_key)))
        else:  # 只可能是 DEEPSEEK (_check_order 已过滤其余取值)
            if ds:
                plan.append((name, _leg_deepseek(ds)))
    return plan


def _leg_siliconflow(sf: str):
    def leg(wav: bytes) -> str:
        with closing(asr.Client(sf, timeout=DEFAULT_TIMEOUT, pool=_pool)) as client:
            return client.transcribe(wav)
    return leg


def _leg_bailian(key: str):
    def leg(wav: bytes) -> str:
        return _bailian(key, wav)
    return leg


def _leg_deepseek(key: str):
    def leg(wav: bytes) -> str:
        return _deepseek(key, wav)
    return leg


def _run(plan: list, wav: bytes, on_send) -> tuple[str, str]:
    """执行派发计划: 最新派发 429 立即接力, HEDGE_AFTER 秒无果并发对冲。

    每次实际派发前在调用线程执行 on_send(平台名) (如有)。结果取舍:
      - 任一平台先完成非空文本 -> 立即返回 (先到先得), 其余在途请求被
        放弃等待 (后台线程自行收尾, 已发出的请求可能照常计费);
      - 空白文本 (空串/纯空白) 不抢先: 记账后等在途请求出非空; 在途全
        部结束仍无非空时返回最早的空白 (无在途即可返回空);
      - 转投只认「最新派发平台」的 429: 有后续平台就立即接力 (与在途
        与否无关); 早前平台的迟到 429 只记账, 不提前触发转投;
      - 其余失败不触发转投; 已派发平台全部失败且无空白时, 抛出最后
        派发平台的异常 —— 顺序转投路径下与旧行为一致 (例如 硅基流
        动 429 -> DeepSeek 503 时抛 DeepSeek 的 503)。
    """
    results: list = []       # (平台名, text|None, exc|None), 按完成顺序
    failures: dict = {}      # 平台名 -> 异常
    blanks: list = []        # (平台名, text): 空白但成功的转写, 按完成顺序
    dispatch_seq: list = []  # 实际派发顺序 (供「最后派发」判定)
    active = 0               # 在途请求数
    hedge_at = 0.0           # 下一次对冲时刻 (monotonic)
    cond = threading.Condition()

    def racer(name: str, leg) -> None:
        try:
            text = leg(wav)
        except BaseException as exc:  # 线程兜底: 任何失败都记账, 协调者不悬死
            item = (name, None, exc)
        else:
            item = (name, text, None)
        with cond:
            results.append(item)
            cond.notify_all()

    def dispatch(name: str, leg) -> None:  # 须在持有 cond 时调用
        nonlocal active, hedge_at
        if on_send is not None:
            on_send(name)  # 派发前回调; 取消等异常原样抛给调用方
        dispatch_seq.append(name)
        active += 1
        hedge_at = monotonic() + HEDGE_AFTER
        context = copy_context()  # 继承 telemetry 的 contextvars 上下文
        threading.Thread(
            target=context.run, args=(racer, name, leg),
            name=f"asr-{name}", daemon=True,
        ).start()

    rest = list(plan)
    with cond:
        dispatch(*rest.pop(0))
        while True:
            while results:
                name, text, exc = results.pop(0)
                active -= 1
                if exc is None:
                    if text.strip():
                        return text, name          # 非空成功: 先到先得
                    blanks.append((name, text))    # 空白: 不抢先, 等在途非空
                    continue
                failures[name] = exc
                if (rest and name == dispatch_seq[-1]
                        and getattr(exc, "status", None) == 429):
                    dispatch(*rest.pop(0))   # 最新派发 429: 立即接力
                # 早前平台的迟到 429 只记账, 不提前触发转投
            if active == 0:
                if blanks:
                    first_name, first_text = blanks[0]
                    return first_text, first_name   # 无在途: 可返回空白
                raise failures[dispatch_seq[-1]]    # 全部失败: 原样抛出
            if rest:
                now = monotonic()
                if now >= hedge_at:
                    dispatch(*rest.pop(0))     # 对冲: 并发派出下一平台
                    continue
                cond.wait(hedge_at - now)
            else:
                cond.wait()                    # 只等在途请求出结果


# ------------------------------------------------------ 百炼 / DeepSeek 侧

def _bailian(key: str, wav: bytes) -> str:
    """POST 百炼 /compatible-mode/v1/chat/completions (qwen3-asr-flash)。

    实测形态: JSON 体含 model 与 messages; user 消息的 content 为
    input_audio 块, 其 data 内嵌 data:audio/wav;base64 的 WAV 数据
    URI; 转写文本取响应 JSON 的 choices[0].message.content (原样返
    回, 空白清理交给调用方)。
    """
    # 与 asr.Client 相同的 Key 预检: 拦截会经 http.client 头校验以回显
    # 形式出现在异常消息里的非法字符 (泄密通道)。
    if not key.isascii() or not key.isprintable():
        raise ValueError("bailian key must consist of ASCII printable characters")
    audio = "data:audio/wav;base64," + base64.b64encode(wav).decode("ascii")
    payload = {
        "model": BL_MODEL,
        "messages": [
            {
                "role": "user",
                "content": [
                    {"type": "input_audio", "input_audio": {"data": audio}}
                ],
            }
        ],
    }
    body = json.dumps(payload, separators=(",", ":")).encode("utf-8")
    status, raw = _https_post(
        BAILIAN, BL_HOST, BL_ENDPOINT, key, body, "application/json"
    )
    return _chat_content(BAILIAN, status, raw, key)


def _deepseek(ds: str, wav: bytes) -> str:
    """POST api.deepseek.com/v1/tools/asr, multipart 仅含 file 字段。"""
    if not ds.isascii() or not ds.isprintable():
        raise ValueError("ds must consist of ASCII printable characters")
    body, content_type = _multipart_file_only(wav)
    status, raw = _https_post(
        DEEPSEEK, DS_HOST, DS_ENDPOINT, ds, body, content_type
    )
    return _text_field(DEEPSEEK, status, raw, ds)


def _https_post(
    provider: str, host: str, endpoint: str, key: str,
    body: bytes, content_type: str,
) -> tuple[int, bytes]:
    """POST; 完整读取响应后归还可复用的连接，返回 (HTTP 状态, 响应体字节)。

    发送/响应阶段的连接类失败抛脱敏的 asr 异常 (带 provider 前缀);
    HTTP 状态错误与响应体解析由调用方完成。
    """
    headers = {
        "Authorization": "Bearer " + key,
        "Content-Type": content_type,
        "Accept": "application/json",
        "Content-Length": str(len(body)),
    }
    exchange = Exchange(provider)
    conn = _pool.take(host, key, DEFAULT_TIMEOUT)
    try:
        try:
            exchange.send(conn, "POST", endpoint, body=body, headers=headers)
        except Exception as exc:
            raise asr.ASRConnectionError(
                f"{provider} request send failed: {_safe(exc, key)}"
            ) from None
        try:
            resp = exchange.response(conn)
            raw = exchange.read(resp)
            if not resp.will_close:
                _pool.release(conn)
                conn = None
        except (TimeoutError, socket.timeout) as exc:
            raise asr.ASRTimeoutError(
                f"{provider} response timeout: {_safe(exc, key)}"
            ) from None
        except Exception as exc:
            raise asr.ASRConnectionError(
                f"{provider} response read failed: {_safe(exc, key)}"
            ) from None
    finally:
        if conn is not None:
            asr.close_quietly(conn)
    return resp.status, raw


def _text_field(provider: str, status: int, raw: bytes, key: str) -> str:
    """非 2xx 抛 ASRAPIError; 成功取响应 JSON 顶层 "text" (DeepSeek 形态)。"""
    if not 200 <= status < 300:
        raise asr.ASRAPIError(
            f"{provider} HTTP {status}{_detail(raw, key)}", status=status
        )
    try:
        data = json.loads(raw.decode("utf-8", "replace"))
    except ValueError:
        raise asr.ASRAPIError(
            f"{provider} invalid JSON response{_detail(raw, key)}",
            status=status,
        ) from None
    if not isinstance(data, dict) or not isinstance(data.get("text"), str):
        raise asr.ASRAPIError(
            f"{provider} response missing 'text'{_detail(raw, key)}",
            status=status,
        )
    return data["text"]


def _chat_content(provider: str, status: int, raw: bytes, key: str) -> str:
    """非 2xx 抛 ASRAPIError; 成功取 choices[0].message.content (百炼形态)。"""
    if not 200 <= status < 300:
        raise asr.ASRAPIError(
            f"{provider} HTTP {status}{_detail(raw, key)}", status=status
        )
    try:
        data = json.loads(raw.decode("utf-8", "replace"))
    except ValueError:
        raise asr.ASRAPIError(
            f"{provider} invalid JSON response{_detail(raw, key)}",
            status=status,
        ) from None
    content = _extract_chat_content(data)
    if content is None:
        raise asr.ASRAPIError(
            f"{provider} response missing choices[0].message.content"
            f"{_detail(raw, key)}",
            status=status,
        )
    return content


def _extract_chat_content(data: object) -> str | None:
    """从 chat/completions 响应 JSON 安全提取 choices[0].message.content。"""
    if not isinstance(data, dict):
        return None
    choices = data.get("choices")
    if not isinstance(choices, list) or not choices:
        return None
    first = choices[0]
    if not isinstance(first, dict):
        return None
    message = first.get("message")
    if not isinstance(message, dict):
        return None
    content = message.get("content")
    return content if isinstance(content, str) else None


# ------------------------------------------------------------ multipart

def _multipart_file_only(wav: bytes) -> tuple[bytes, str]:
    """构造仅含 file 字段的 multipart 体 (DeepSeek 转投要求)。"""
    while True:
        boundary = "----asr-" + secrets.token_hex(16)
        if boundary.encode("ascii") not in wav:
            break
    head = (
        f"--{boundary}\r\n"
        f'Content-Disposition: form-data; name="file"; '
        f'filename="audio.wav"\r\n'
        f"Content-Type: audio/wav\r\n\r\n"
    ).encode("ascii")
    tail = f"\r\n--{boundary}--\r\n".encode("ascii")
    return head + wav + tail, f"multipart/form-data; boundary={boundary}"


# ------------------------------------------------------------ 脱敏

def _safe(exc: BaseException, key: str) -> str:
    """异常消息脱敏: 截断并抹去 Key。"""
    msg = f"{type(exc).__name__}: {exc}"
    if key:
        msg = msg.replace(key, "***")
    return msg[:_SNIPPET_MAX]


def _snippet(raw: bytes, key: str) -> str:
    text = raw.decode("utf-8", "replace").strip()
    if key:
        text = text.replace(key, "***")
    return text[:_SNIPPET_MAX]


def _detail(raw: bytes, key: str) -> str:
    snippet = _snippet(raw, key)
    return f": {snippet}" if snippet else " (empty body)"
