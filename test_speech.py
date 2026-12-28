"""audio.has_speech 离线语音门测试: 逐条移植 windows/tests/Silence.cs 用例。

纯离线: PCM 全部内存合成, 经标准库 wave 封包(与 Recorder.stop() 产出同构
的 16 kHz/单声道/s16le WAV), 不碰音频设备、网络与文件。判定口径与
windows/Program.cs 提交识别前的本地语音门一致: 整段静音/直流偏置/弱噪/
单击不上传, 轻声短词与带长停顿的句子照常通过。

运行: python3 test_speech.py; 全过打印 Speech OK 退出 0, 失败非 0。
"""
import array
import io
import math
import sys
import wave

from audio import has_speech

SAMPLE_RATE = 16000


def make_pcm(duration_ms):
    """指定毫秒的全零 int16 PCM(样本数整数除法, 对齐 C# MakePcm)。"""
    return [0] * (duration_ms * SAMPLE_RATE // 1000)


def clamp_sample(value):
    """C# Silence.ClampSample 对应: 半值远离零取整后夹取 int16 范围。"""
    rounded = math.trunc(value + math.copysign(0.5, value))
    return max(-32768, min(32767, rounded))


def build_wav(pcm):
    """int16 单声道 PCM → 内存 WAV 字节(16 kHz/s16le, 同 Recorder.stop 布局)。"""
    samples = array.array("h", pcm)
    if sys.byteorder != "little":
        samples.byteswap()
    bio = io.BytesIO()
    with wave.open(bio, "wb") as stream:
        stream.setnchannels(1)
        stream.setsampwidth(2)
        stream.setframerate(SAMPLE_RATE)
        stream.writeframes(samples.tobytes())
    return bio.getvalue()


def add_voice(pcm, start_ms, duration_ms, f0, peak, phase):
    """C# Silence.AddVoice 对应: 25 ms 软边谐波元音 + 5 Hz 音节起伏, 原地叠加。"""
    edge_seconds = 0.025
    harmonic_sum = 1.0 + 0.5 + 0.28 + 0.14
    start = start_ms * SAMPLE_RATE // 1000
    count = duration_ms * SAMPLE_RATE // 1000
    duration = duration_ms / 1000.0

    for i in range(count):
        index = start + i
        if index < 0 or index >= len(pcm):
            continue
        t = i / SAMPLE_RATE
        if t < edge_seconds:
            env = math.sin(0.5 * math.pi * t / edge_seconds)
        elif t > duration - edge_seconds:
            env = math.sin(0.5 * math.pi * (duration - t) / edge_seconds)
        else:
            env = 1.0
        # 轻微音节起伏, 让发声更接近真实语音。
        env *= 0.9 + 0.1 * math.sin(2.0 * math.pi * 5.0 * t + phase)

        w = 2.0 * math.pi * f0 * t + phase
        voice = (math.sin(w)
                 + 0.5 * math.sin(2.0 * w + 0.4)
                 + 0.28 * math.sin(3.0 * w + 1.1)
                 + 0.14 * math.sin(4.0 * w + 0.2))
        pcm[index] = clamp_sample(pcm[index] + peak * env * voice / harmonic_sum)


def expect(wav, expected, label):
    """断言 has_speech(wav) == expected 并打印 [PASS] 行(对齐 Silence.cs 输出)。"""
    actual = has_speech(wav)
    if actual != expected:
        raise AssertionError(
            f"{label}: 期望 {'speech' if expected else 'no speech'},"
            f" 实得 {'speech' if actual else 'no speech'}")
    print(f"[PASS] {label} -> {'speech' if actual else 'no speech'}")


def main():
    # ---- windows/tests/Silence.cs 用例逐条移植(顺序一致, 便于对照) ----

    # 2.0 s 数字静音。
    expect(build_wav(make_pcm(2000)), False, "digital silence")

    # 恒定非零直流偏置: 能量高, 但帧内去直流后 RMS 为 0, 非语音。
    dc = [2400] * (2000 * SAMPLE_RATE // 1000)
    expect(build_wav(dc), False, "DC offset")

    # 低电平确定性宽带噪声(峰值 ±180, RMS≈104, 止于起始门槛之下)。
    noise = make_pcm(2000)
    state = 0x12345678
    for i in range(len(noise)):
        state = (state ^ (state << 13)) & 0xFFFFFFFF  # xorshift32, 对齐 C# uint 回绕
        state ^= state >> 17
        state = (state ^ (state << 5)) & 0xFFFFFFFF
        noise[i] = state % 361 - 180
    expect(build_wav(noise), False, "low-level noise")

    # 静音中单次强阻尼 8 ms 瞬态(720 ms 处单击): 撑不满连续段。
    click = make_pcm(2000)
    click_start = 720 * SAMPLE_RATE // 1000
    for i in range(8 * SAMPLE_RATE // 1000):
        t = i / SAMPLE_RATE
        value = 22000.0 * math.exp(-t / 0.002) * math.sin(2.0 * math.pi * 1100.0 * t)
        click[click_start + i] = clamp_sample(click[click_start + i] + value)
    expect(build_wav(click), False, "single click")

    # 噪底(±80 交替抖动)之上每 120 ms 一记 ±300 短簇: 强帧数不足成段。
    pulses = make_pcm(400)
    for i in range(len(pulses)):
        pulses[i] = (1 if i % 2 == 0 else -1) * (300 if i // 320 % 6 == 0 else 80)
    expect(build_wav(pulses), False, "separated taps above a noise floor")

    # 同一素材前 60 ms 改为强交替(±300): 3 帧达起始门槛 + 保持门续段 → 有声。
    for i in range(960):
        pulses[i] = 300 if i % 2 == 0 else -300
    expect(build_wav(pulses), True, "three strong frames with a soft tail")

    # 短促轻声元音: 280 ms, 峰值 ~3200(轻声短词须照常通过)。
    soft = make_pcm(1000)
    add_voice(soft, 360, 280, 185.0, 3200.0, 0.0)
    expect(build_wav(soft), True, "short soft speech")

    # 100 ms 205 Hz Hann 包络轻声纯音(50 ms 起)。
    quiet_tone = make_pcm(354)
    for i in range(1600):
        quiet_tone[800 + i] = round(
            280.0 * math.sin(2.0 * math.pi * 205.0 * i / 16000.0)
            * math.sin(math.pi * i / 1600.0))
    expect(build_wav(quiet_tone), True, "quiet 205 Hz tone")

    # 一句两短语, 中间 2.54 s 长停顿。
    sentence = make_pcm(4000)
    add_voice(sentence, 200, 360, 165.0, 8000.0, 0.3)
    add_voice(sentence, 3100, 440, 205.0, 8000.0, 1.1)
    expect(build_wav(sentence), True, "sentence with long pause")

    # ---- Python 侧健壮性补充: 异常输入一律 False, 不抛异常 ----

    expect(None, False, "None input")
    expect(b"", False, "empty input")
    expect(b"RIFF" + b"\x00" * 20, False, "truncated header")
    expect(b"NOTAWAV" * 20, False, "not a WAV")
    riff_no_data = (b"RIFF" + (44).to_bytes(4, "little") + b"WAVE"
                    + b"fmt " + (16).to_bytes(4, "little") + b"\x00" * 16
                    + b"JUNK" + (4).to_bytes(4, "little") + b"\x00" * 4)
    expect(riff_no_data, False, "RIFF without data chunk")

    # data 尺寸字段虚报为 2 帧(1280 B < 实际 32000 B): 夹取后仅剩开头静音帧。
    lying = bytearray(build_wav(soft))
    lying[40:44] = (2 * 640).to_bytes(4, "little")
    expect(lying, False, "data size field clamps analysis window")

    print("Speech OK")


if __name__ == "__main__":
    main()
