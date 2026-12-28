#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""preview-auto.py — 单个 InkHud 覆盖黑白交界, 一张 auto-split.gif。
用法: python3 scripts/preview-auto.py [输出GIF路径], 缺省 /tmp/opencode/ink-auto.gif(只新建/覆盖)。
真实离屏: 单个 InkHud(show_window=False)+set_theme("auto"), 每 0.1s 以
hud._apply_background(hud._sample_id, grid) 喂 60×30 普通 bytes 亮度格(前
int(f*60) 列暗 30, 其余亮 225)。12s: 静止(0-3.5, 边界居中) -> 边界来回
(3.5-7.5, 正弦 0.05..0.95) -> 等待(7.5, transcribing 散云) -> 淡出(10.5,
success 约 1.1s 淡尽); 电平为同源合成波(置 _pv_t0/_preview, 同
tools/ink_preview.py); 420×150 画布原生, 30fps=[30,40,30]*120, 禁抖动。
自检"同帧左右反色": 1~2s 每帧验反预乘原始墨色(墨=alpha>=80), 两侧各
>=50 个, 左均>220(白墨)/右均<35(黑墨); 末帧相位须 hidden。退码 0/2/3。
"""
import math, sys
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from ink_hud import InkHud                      # noqa: E402

W, H, FPS, DARK, BRIGHT = 420, 150, 30, 30, 225

def frac(t):
    """暗侧列占比: 3.5s 前静止半分; 之后 4s 一回合正弦来回 0.05..0.95。"""
    return 0.5 if t < 3.5 else 0.5 + 0.45 * math.sin(math.tau * (t - 3.5) / 4)

def grid(f):
    """60×30 行主序普通 bytes: 前 int(f*60) 列暗 30, 其余亮 225。"""
    dark = int(f * 60)
    return (bytes([DARK]) * dark + bytes([BRIGHT]) * (60 - dark)) * 30

def frame(surf, f):
    """cairo ARGB32 预乘盖到 f 边界灰度底上, 返回 RGB 帧(GIF 用)。"""
    surf.flush()
    img = Image.frombytes("RGBA", (W, H), bytes(surf.get_data()), "raw",
                          "BGRA" if sys.byteorder == "little" else "ARGB",
                          surf.get_stride(), 1)
    r, g, b, a = img.split()
    bg = Image.frombytes("L", (60, 30), grid(f)).resize((W, H), Image.NEAREST)
    inv = a.point(lambda v: 255 - v)
    return Image.merge("RGB", tuple(ImageChops.add(
        ImageChops.multiply(bg, inv), c) for c in (r, g, b)))

def ink_stats(surf):
    """反预乘原始墨色统计: (左数, 左亮度和, 右数, 右亮度和); 墨=alpha>=80。"""
    surf.flush()
    data, st = bytes(surf.get_data()), surf.get_stride()
    (ao, ro), n, s = (3, 2) if sys.byteorder == "little" else (0, 1), [0, 0], [0, 0]
    for y in range(H):
        base = y * st
        for x in range(W):
            p = base + 4 * x; a = data[p + ao]
            if a >= 80:
                i = x >= W // 2; n[i] += 1; s[i] += data[p + ro] * 255 // a
    return n[0], s[0], n[1], s[1]

def main():
    global Image, ImageChops
    from PIL import Image, ImageChops
    out = Path(sys.argv[1] if len(sys.argv) > 1 else "/tmp/opencode/ink-auto.gif")
    hud = InkHud(show_window=False)
    hud._pv_t0, hud._preview = 0.0, {"stage": 0, "deadline": None}
    hud.set_theme("auto")
    hud.recording()
    frames, acted, nxt, bad, checked, last = [], 0, 0.0, None, 0, None
    for k in range(360):                        # 12.0s * 30fps
        t = k / FPS
        while nxt <= t + 1e-9:                  # 0.1s 节拍喂普通 bytes 格
            hud._apply_background(hud._sample_id, grid(frac(nxt)))
            nxt += 0.1
        if acted == 0 and t >= 7.5:
            hud.transcribing(); acted = 1        # 等待: 散云漂浮
        elif acted == 1 and t >= 10.5:
            hud.success(); acted = 2             # 淡出: 淡尽后隐藏
        surf = hud.render_to_surface(W, H, t)
        if 1.0 <= t < 2.0:                      # 1~2s 每帧验左右取色
            ln, ls, rn, rs = ink_stats(surf)
            checked += 1; last = (ln, ls, rn, rs)
            if ln < 50 or rn < 50 or ls <= 220 * ln or rs >= 35 * rn:
                bad = bad or (t, ln, ls, rn, rs)
        frames.append(frame(surf, frac(t)))
    out.parent.mkdir(parents=True, exist_ok=True)
    nod = getattr(getattr(Image, "Dither", Image), "NONE", 0)
    ref = frames[60].quantize(colors=255)
    seq = [f.quantize(palette=ref, dither=nod) for f in frames]
    seq[0].save(str(out), save_all=True, append_images=seq[1:],
                duration=[30, 40, 30] * 120, loop=0, optimize=True)
    if (bad is not None or checked != 30 or hud.phase != "hidden"
            or not out.is_file() or not out.stat().st_size):
        print("[preview-auto] FAIL 坏帧=%s 通过=%d/30 终态=%s gif=%s" % (bad, checked, hud.phase, out), file=sys.stderr)
        return 2
    print("[preview-auto] 同帧左右反色 30/30 通过; 末帧 左%d均%.0f 右%d均%.0f / %d帧 -> %s"
          % (last[0], last[1] / max(last[0], 1), last[2],
             last[3] / max(last[2], 1), len(frames), out))
    return 0

if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as exc:
        print("[preview-auto] 异常: %r" % exc, file=sys.stderr); sys.exit(3)
