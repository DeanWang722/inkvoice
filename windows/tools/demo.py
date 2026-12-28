#!/usr/bin/env python3
"""离线生成 README 首图 docs/demo.gif: 深浅背景 + 无边框流式字幕 + 柔和墨浪。

- 对应 windows/README.md 的 ![深浅背景下的墨浪与实时字幕（5 秒模拟演示）]:
  纯 Pillow 离屏合成, 不联网、不调 Shell、无 GUI 依赖; 呼应主程序
  "无边框实时字幕, 字色随背景明暗变化"与浮窗墨色自动适应背景。
- 画面 640x360, 10 fps, 50 帧 x 100ms = 恰 5.0 秒, 循环播放:
  前段墨夜蓝渐变稳态 -> 中段柔和过渡 -> 后段暖宣纸渐变稳态; 底部三
  层正弦墨浪整体高斯模糊晕染(连续波带, 无粒子/密集圆点); 字幕逐字
  浮现 + 行尾光标闪烁, 不带任何边框/底框, 颜色按字幕带实测亮度切换
  (深底浅字、浅底深字), 另叠同色柔焦衬底保证过渡段可读; 左上角常驻
  "模拟演示"水印, 全程不含真实数据。
- 输出: 相对本脚本的 ../docs/demo.gif(即 windows/docs/demo.gif),
  目录不存在自动创建, 旧文件直接覆盖。
- 退出码: 0 = 成功; 1 = 缺 Pillow; 其余异常按原样抛出。
- 运行: python tools/demo.py (需 Pillow >= 8.0, 建议 9.1+)。
"""
import math
import sys
from pathlib import Path

try:
    from PIL import Image, ImageDraw, ImageFilter, ImageFont, ImageOps, ImageStat
except ImportError:                               # 延迟到 main 给友好报错
    Image = None

OUT_PATH = Path(__file__).resolve().parent.parent / "docs" / "demo.gif"
W, H = 640, 360
FPS, SECONDS = 10, 5.0
FRAMES = int(FPS * SECONDS)                       # 50 帧
FRAME_MS = int(round(1000 / FPS))                 # 100ms -> 总时长恰 5.0s

DARK_TOP, DARK_BOTTOM = (16, 20, 27), (27, 33, 44)        # 深色: 墨夜蓝渐变
LIGHT_TOP, LIGHT_BOTTOM = (244, 241, 234), (221, 215, 202)  # 浅色: 暖宣纸渐变
BG_T0, BG_T1 = 0.26, 0.74                         # 过渡区间, 前后各留稳态

MIST_INK, DEEP_INK = (168, 184, 205), (33, 43, 57)  # 墨浪: 深底淡雾/浅底浓墨
TEXT_ON_DARK, TEXT_ON_LIGHT = (247, 248, 252), (27, 29, 37)  # 字色两极

LINE_Y = (136, 184)                               # 两行字幕中心 y
FONT_SZ, MARK_SZ = 26, 17

# (基线y, 振幅, 波长px, 相位速度 圈/5s, 不透明度) —— 连续波带, 拒绝点阵
WAVES = ((240, 12, 340.0, 0.55, 30),
         (262, 17, 250.0, -0.80, 48),
         (288, 15, 420.0, 0.42, 68))

_FONT_CANDIDATES = (r"C:\Windows\Fonts\msyh.ttc", r"C:\Windows\Fonts\simhei.ttf",
                    r"C:\Windows\Fonts\Deng.ttf", r"C:\Windows\Fonts\simsun.ttc",
                    "/usr/share/fonts/truetype/wqy/wqy-microhei.ttc",
                    "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
                    "/System/Library/Fonts/PingFang.ttc")

_DITHER_NONE = getattr(getattr(Image, "Dither", None), "NONE", 0)


def _smoothstep(x):
    x = 0.0 if x < 0.0 else (1.0 if x > 1.0 else x)
    return x * x * (3.0 - 2.0 * x)


def _lerp(c1, c2, t):
    return tuple(int(round(a + (b - a) * t)) for a, b in zip(c1, c2))


def _load_font(size):
    """返回 (字体, 是否中文): 优先系统中文字体, 否则回退内置 ASCII 字体。"""
    for path in _FONT_CANDIDATES:
        try:
            return ImageFont.truetype(path, size), True
        except OSError:
            continue
    try:                                           # Pillow>=10.1 可指定字号
        return ImageFont.load_default(size=size), False
    except TypeError:
        return ImageFont.load_default(), False


def _text_center(draw, center, text, font, fill):
    """居中画字, 兼容不支持 anchor 的旧版。"""
    try:
        draw.text(center, text, font=font, fill=fill, anchor="mm")
        return
    except (AttributeError, TypeError, ValueError):
        pass
    box = draw.textbbox((0, 0), text, font=font)
    draw.text((center[0] - (box[2] - box[0]) / 2 - box[0],
               center[1] - (box[3] - box[1]) / 2 - box[1]),
              text, font=font, fill=fill)


def _text_w(draw, text, font):
    try:
        return float(draw.textlength(text, font=font))
    except (AttributeError, TypeError, ValueError):
        box = draw.textbbox((0, 0), text, font=font)
        return float(box[2] - box[0])


def _backgrounds():
    """预渲染深/浅两套竖向渐变(RGB), 逐帧 Image.blend 实现柔和过渡。"""
    grad = Image.linear_gradient("L").resize((W, H))
    dark = ImageOps.colorize(grad, black=DARK_TOP, white=DARK_BOTTOM).convert("RGB")
    light = ImageOps.colorize(grad, black=LIGHT_TOP, white=LIGHT_BOTTOM).convert("RGB")
    return dark, light


def _ink_waves(t, bg_t):
    """柔和墨浪: 多层正弦填充后整层高斯模糊, 晕染边缘(无密集圆点)。"""
    layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    draw = ImageDraw.Draw(layer)
    ink = _lerp(MIST_INK, DEEP_INK, bg_t)
    for base_y, amp, wave, speed, alpha in WAVES:
        pts = [(float(x), base_y + amp * math.sin(2 * math.pi * (x / wave + speed * t)))
               for x in range(-6, W + 12, 6)]
        pts += [(float(W + 12), float(H + 12)), (-6.0, float(H + 12))]
        draw.polygon(pts, fill=ink + (alpha,))
    return layer.filter(ImageFilter.GaussianBlur(6))


def _subtitles(cjk):
    """(文本, 起帧, 止帧): 止帧时整行到齐; 第二行落在背景翻转中段。"""
    if cjk:
        return (("无边框流式字幕", 6, 20), ("字色随背景自适应", 24, 42))
    return (("Borderless subtitles", 6, 20), ("Color adapts to background", 24, 42))


def _shown(text, f_start, f_end, f):
    """第 f 帧该行已浮现的字符数(线性推进, 首帧至少 1 字)。"""
    if f < f_start:
        return 0
    n = len(text)
    if f >= f_end:
        return n
    return min(n, 1 + (f - f_start) * (n - 1) // (f_end - f_start))


def _subtitle_layer(bg, f, lines, font):
    """无边框流式字幕: 逐字浮现 + 光标闪烁, 颜色按字幕带背景实测亮度适配。"""
    band = bg.crop((0, LINE_Y[0] - 28, W, LINE_Y[1] + 28)).convert("L")
    lum = ImageStat.Stat(band).mean[0] / 255.0
    u = _smoothstep((lum - 0.46) / 0.12)          # 深底->浅字, 浅底->深字
    color = _lerp(TEXT_ON_DARK, TEXT_ON_LIGHT, u)

    layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    draw = ImageDraw.Draw(layer)
    counts = [_shown(*line, f) for line in lines]
    typing = max((i for i, n in enumerate(counts) if n), default=-1)
    for i, (line, n) in enumerate(zip(lines, counts)):
        if not n:
            continue
        shown = line[0][:n]
        _text_center(draw, (W / 2, LINE_Y[i]), shown, font, color + (255,))
        if i == typing:                           # 光标跟在最新行尾闪烁
            half_w = _text_w(draw, shown, font) / 2
            pulse = int(255 * (0.40 + 0.60 * abs(math.sin(math.pi * f / 5.0))))
            x0 = W / 2 + half_w + 8
            draw.rectangle((x0, LINE_Y[i] - 12, x0 + 3, LINE_Y[i] + 12),
                           fill=color + (pulse,))
    return layer, color


def _watermark(color, mark, font):
    """左上角常驻模拟水印, 颜色随字幕同源适配。"""
    layer = Image.new("RGBA", (W, H), (0, 0, 0, 0))
    draw = ImageDraw.Draw(layer)
    try:
        draw.text((18, 16), mark, font=font, fill=color + (170,), anchor="la")
    except (AttributeError, TypeError, ValueError):
        draw.text((18, 16), mark, font=font, fill=color + (170,))
    return layer


def _build_frames():
    dark, light = _backgrounds()
    font, cjk = _load_font(FONT_SZ)
    mark_font, _ = _load_font(MARK_SZ)
    lines = _subtitles(cjk)
    mark = "模拟演示 · 非真实数据" if cjk else "SIMULATED DEMO"

    frames = []
    for f in range(FRAMES):
        t = f / (FRAMES - 1)
        bg_t = _smoothstep((t - BG_T0) / (BG_T1 - BG_T0))
        bg = Image.blend(dark, light, bg_t)

        frame = bg.convert("RGBA")
        frame = Image.alpha_composite(frame, _ink_waves(t, bg_t))
        text_layer, color = _subtitle_layer(bg, f, lines, font)
        frame = Image.alpha_composite(              # 同色柔焦衬底(非边框)
            frame, text_layer.filter(ImageFilter.GaussianBlur(4)))
        frame = Image.alpha_composite(frame, text_layer)
        frame = Image.alpha_composite(frame, _watermark(color, mark, mark_font))
        frames.append(frame.convert("RGB"))
    return frames


def _save_gif(frames, out_path):
    """抽样帧合成参考图统一 256 色调色板再量化: 避免逐帧调色抖动,
    且不做抖动噪声, 保持平滑渐变、无点状噪点。"""
    picks = sorted({*range(0, FRAMES, 5), FRAMES - 1})
    ref = Image.new("RGB", (W, H * len(picks)))
    for i, p in enumerate(picks):
        ref.paste(frames[p], (0, i * H))
    palette = ref.quantize(colors=256)

    def q(img):
        try:
            return img.quantize(palette=palette, dither=_DITHER_NONE)
        except TypeError:                          # 旧版 Pillow 无 dither 形参
            return img.quantize(palette=palette)

    gif = [q(fr) for fr in frames]
    out_path.parent.mkdir(parents=True, exist_ok=True)
    gif[0].save(out_path, format="GIF", save_all=True, append_images=gif[1:],
                duration=FRAME_MS, loop=0, disposal=2, optimize=False)


def main():
    if Image is None:
        print("缺 Pillow: 请先 pip install pillow", file=sys.stderr)
        return 1
    print("[demo] 离线合成 %d 帧(%.1fs), 不联网不调 Shell..." % (FRAMES, SECONDS))
    frames = _build_frames()
    _save_gif(frames, OUT_PATH)
    size_kib = OUT_PATH.stat().st_size / 1024.0
    print("[demo] OK -> %s" % OUT_PATH)
    print("[demo] %dx%d, %d 帧 x %dms = %.1fs, %.1f KiB(模拟演示, 非真实数据)"
          % (W, H, len(frames), FRAME_MS, len(frames) * FRAME_MS / 1000.0, size_kib))
    return 0


if __name__ == "__main__":
    sys.exit(main())
