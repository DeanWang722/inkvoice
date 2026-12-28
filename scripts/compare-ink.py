#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""compare-ink.py — 新旧 InkHud 水墨浮窗上下对照 GIF(Pillow 离屏, 无麦克风)。

用法: python3 scripts/compare-ink.py <旧版ink_hud.py路径> <输出GIF路径>
  上栏 = 旧版(参数给定路径), 下栏 = 新版(本仓库 ink_hud.py);
  栏标为简洁中文 "旧版/新版", 不带文件名。

- 两份源码各按文件路径加载为独立模块(伴随的 ink_background.py 取各自
  同目录副本; 缺失时注入桩模块, 离屏渲染不触达 X11 亮度采样); 加载
  新版前将 NEW_SRC.parent 插入 sys.path 头部, 供新版绝对导入。
- 两版 InkHud 以同一随机种子构造(show_window=False, 不建 GTK 窗口),
  同一时刻喂同一合成电平(音节串 speak_level, 无麦克风), 唯一变量即
  源码版本本身; 每帧只调 render_to_surface(252, 90, t) —— 252×90 为
  浮窗真实逻辑尺寸(scale=1, 同 GTK 窗口默认值), 不做任何放大缩小。
- 时间线: 说话(电平聚波形) -> 停顿(按住静默游离) -> 恢复(停顿后再
  说话 1s) -> 等待(松键 transcribing 散云) -> 完成(success 淡出);
  横幅含阶段说明、时间与两栏共用的输入电平条(同电平可视化)。
- 合成电平峰值约 0.17; 30fps(帧间隔 30/40/30ms 循环, 均值 33.3ms),
  无限循环; 关键帧墨迹像素数(coverage)自检并打印:
  新版不达标或输出异常退出 2, 导入/渲染/Pillow 异常退出 3, 通过 0;
  旧版关键帧不达标仅提示(行为差异正是对照要展示的内容, 人工看图判断)。
  argparse 用法错误自身退出 2。依赖: Pillow>=8(文本 anchor) +
  python3-gi-cairo/pycairo(经 ink_hud)。
"""

import argparse
import importlib.util
import math
import sys
import types
from pathlib import Path

try:
    from PIL import Image, ImageChops, ImageDraw, ImageFont
except ImportError:                               # 延迟到 main 给友好报错
    Image = None

REPO = Path(__file__).resolve().parent.parent
NEW_SRC = REPO / "ink_hud.py"

PANEL_W, PANEL_H = 252, 90                        # 浮窗真实逻辑尺寸(scale=1)
FPS = 30
SEED = 20261226                                   # 两版共用粒子随机种子
BG = (18, 19, 23)                                 # 深色底(dark 主题白墨)
LINE = (44, 46, 54)
TEXT_DIM = (166, 170, 180)
OLD_COLOR = (235, 176, 105)                       # 上栏旧版 = 琥珀
NEW_COLOR = (124, 182, 255)                       # 下栏新版 = 蓝
MARGIN, BANNER_H, STRIP_H, GAP = 8, 26, 20, 6
W = MARGIN * 2 + PANEL_W
H = MARGIN * 2 + BANNER_H + 2 * (STRIP_H + PANEL_H) + GAP

# (标注, 副注, 时长秒, 动作, 说话?)  动作: recording/hold/transcribing/success
# 恢复段不重调 recording: 真实场景松键前再说话, 相位保持录音, 仅电平回升。
STAGES = (
    ("说话", "音节电平聚成波形", 3.40, "recording", True),
    ("停顿", "按住静默墨粒游离", 1.30, "hold", False),
    ("恢复", "停顿后恢复说话", 1.00, "hold", True),
    ("等待", "松手散作云团漂浮", 2.20, "transcribing", False),
    ("完成", "成功淡出后隐藏", 1.40, "success", False),
)
STAGE_COLOR = {"说话": (124, 182, 255), "停顿": (176, 178, 188),
               "恢复": (124, 182, 255), "等待": (235, 176, 105),
               "完成": (140, 208, 130)}


# ------------------------------------------------------------------ 合成电平
def speak_level(u):
    """确定性音节串电平, 峰值约 0.17: 0.30s 一拍, 拍内前 62% 发声。

    f 余数先除以拍长 0.30 归一成拍内相位, 再取 62% 发声窗, 拍尾归零
    形成音节间静默(供节奏起音检测); 每 4 拍一次重音。
    """
    i, f = divmod(u, 0.30)
    i = int(i)
    frac = f / 0.30
    amp = 0.52 + 0.36 * ((i * 13 + 5) % 7) / 6.0
    if i % 4 == 3:
        amp = min(1.0, amp + 0.30)
    core = math.sin(math.pi * min(frac / 0.62, 1.0)) ** 0.8
    breath = 0.86 + 0.14 * math.sin(u * 1.9)
    return 0.17 * amp * core * breath


class SameLevel:
    """get_level 契约对象: 同一时刻两栏取到同一电平。

    说话窗口取自 STAGES 的"说话?"标记(说话/恢复两段), 其余恒静默;
    每段从段首重新起拍(恢复段开口即有新音节起音)。
    """

    def __init__(self):
        self.t = 0.0
        self._windows = []
        acc = 0.0
        for st in STAGES:
            if st[4]:
                self._windows.append((acc, acc + st[2]))
            acc += st[2]

    def __call__(self):
        t = self.t
        for lo, hi in self._windows:
            if lo <= t < hi:
                return speak_level(t - lo)
        return 0.0


# ------------------------------------------------------------------ 双版本加载
def _load_module(name, path):
    spec = importlib.util.spec_from_file_location(name, str(path))
    mod = importlib.util.module_from_spec(spec)
    sys.modules[name] = mod
    spec.loader.exec_module(mod)
    return mod


def load_ink_version(tag, src):
    """按文件路径加载一份 ink_hud; ink_background 绑定其同目录伴随副本。

    伴随文件缺失时注入桩(离屏渲染不触达 X11 采样), 保证旧版单文件也能
    导入; 加载完恢复 sys.modules 原状, 不污染调用方环境。
    """
    src = Path(src).resolve()
    if not src.is_file():
        raise FileNotFoundError("ink_hud 源码不存在: %s" % src)
    companion = src.parent / "ink_background.py"
    saved = sys.modules.get("ink_background")
    if companion.is_file():
        sys.modules["ink_background"] = _load_module("_cmp_bg_" + tag, companion)
    else:
        stub = types.ModuleType("_cmp_bg_stub_" + tag)
        stub.brightness = lambda *a, **k: None
        stub.theme_for = lambda *a, **k: "dark"
        sys.modules["ink_background"] = stub
    try:
        return _load_module("_cmp_ink_" + tag, src)
    finally:
        if saved is None:
            sys.modules.pop("ink_background", None)
        else:
            sys.modules["ink_background"] = saved


def build_hud(mod, get_level, seed):
    """以同一种子构造 InkHud: 两版初始粒子排布一致, 差异只来自算法。

    做法: 构造期临时把 random.Random 换成固定种子子类(仅 InkWave.__init__
    实例化它), 构造完立即还原; 模块未用标准 random 时按原样构造。
    """
    rng = getattr(mod, "random", None)
    base = getattr(rng, "Random", None) if rng is sys.modules.get("random") \
        else None
    if base is not None:
        class _Seeded(base):
            def __init__(self, *a):
                base.__init__(self, seed)
        rng.Random = _Seeded
    try:
        try:
            return mod.InkHud(get_level=get_level, show_window=False)
        except TypeError:
            return mod.InkHud(get_level)
    finally:
        if base is not None:
            rng.Random = base


# ------------------------------------------------------------------ 表面转换
def surface_to_rgb(surf):
    """cairo ARGB32(预乘 alpha) -> RGB: premul + 背景*(1-a) 合成到深色底。"""
    w, h = surf.get_width(), surf.get_height()
    stride = surf.get_stride()
    surf.flush()
    data = bytes(surf.get_data())
    raw = "BGRA" if sys.byteorder == "little" else "ARGB"
    img = Image.frombytes("RGBA", (w, h), data, "raw", raw, stride, 1)
    r, g, b, a = img.split()
    inv = a.point(lambda v: 255 - v)
    out = []
    for ch, base_v in ((r, BG[0]), (g, BG[1]), (b, BG[2])):
        plane = Image.new("L", (w, h), base_v)
        out.append(ImageChops.add(ImageChops.multiply(plane, inv), ch))
    return Image.merge("RGB", tuple(out))


def coverage(surf):
    """alpha>0 像素数(墨迹自检); 读不到像素返回 -1(仅诊断)。"""
    try:
        data = surf.get_data()
    except Exception:
        return -1
    n = 0
    for i in range(3, len(data), 4):
        if data[i]:
            n += 1
    return n


# ------------------------------------------------------------------ 中文字体
_FONT_CANDIDATES = (
    "/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc",
    "/usr/share/fonts/truetype/noto/NotoSansCJK-Regular.ttc",
    "/usr/share/fonts/truetype/noto-cjk/NotoSansCJK-Regular.ttc",
    "/usr/share/fonts/truetype/wqy/wqy-microhei.ttc",
    "/usr/share/fonts/truetype/wqy/wqy-zenhei.ttc",
    "/usr/share/fonts/truetype/droid/DroidSansFallbackFull.ttf",
    "/usr/share/fonts/truetype/arphic/uming.ttc",
)


def load_cjk_font(size):
    """取可用中文字体, 返回 (font, 路径); 优先 SC 索引, 找不到返回 (None, None)。"""
    paths = [Path(p) for p in _FONT_CANDIDATES if Path(p).is_file()]
    if not paths:
        keys = ("cjk", "wqy", "uming", "ukai", "droidsansfallback",
                "notosanssc", "sourcehansans")
        for root in ("/usr/share/fonts", "/usr/local/share/fonts",
                     str(Path.home() / ".fonts"),
                     str(Path.home() / ".local/share/fonts")):
            rp = Path(root)
            if not rp.is_dir():
                continue
            try:
                found = [p for p in rp.rglob("*")
                         if p.suffix.lower() in (".ttc", ".ttf", ".otf")
                         and any(k in p.name.lower() for k in keys)]
            except OSError:
                continue
            paths.extend(sorted(found))
            if paths:
                break
    for path in paths[:6]:
        first = None
        for idx in range(6):
            try:
                font = ImageFont.truetype(str(path), size, index=idx)
            except Exception:
                break
            if first is None:
                first = font
            if "SC" in " ".join(font.getname()):
                return font, path
        if first is not None:
            return first, path
    return None, None


# ------------------------------------------------------------------ 帧拼装
def _panel(d, img, font, rgb, y, title, phase, color):
    """一栏: 标注条(版本名 + 相位) + 252×90 真实尺寸渲染区 + 边框。"""
    cy = y - STRIP_H // 2
    d.text((MARGIN, cy), title, font=font, fill=color, anchor="lm")
    d.text((W - MARGIN, cy), phase, font=font, fill=TEXT_DIM, anchor="rm")
    img.paste(rgb, (MARGIN, y))
    d.rectangle([MARGIN - 1, y - 1, MARGIN + PANEL_W, y + PANEL_H],
                outline=LINE)


def compose_frame(font, zh, old_rgb, new_rgb, stage, t, level,
                  old_phase, new_phase):
    """拼一帧: 顶部横幅(阶段/时间/共用输入电平条) + 上旧版 + 下新版。"""
    img = Image.new("RGB", (W, H), BG)
    d = ImageDraw.Draw(img)
    if zh:
        left = "【%s】%s" % (stage[0], stage[1])
        old_t, new_t = "旧版", "新版"
    else:                                          # 无中文字体时退英文标注
        left = {"说话": "SPEAK", "停顿": "PAUSE", "恢复": "RESUME",
                "等待": "WAIT", "完成": "DONE"}[stage[0]]
        old_t, new_t = "OLD", "NEW"
    ty = MARGIN + BANNER_H // 2 - 2
    d.text((MARGIN, ty), left, font=font,
           fill=STAGE_COLOR.get(stage[0], (220, 220, 224)), anchor="lm")
    d.text((W - MARGIN, ty), "t=%.2fs" % t, font=font, fill=TEXT_DIM,
           anchor="rm")
    bar_y = MARGIN + BANNER_H - 5                  # 两栏共用的输入电平条
    d.rectangle([MARGIN, bar_y, W - MARGIN, bar_y + 2], fill=(56, 58, 66))
    lw = int((W - 2 * MARGIN) * min(max(level, 0.0), 1.0))
    if lw > 0:
        d.rectangle([MARGIN, bar_y, MARGIN + lw, bar_y + 2],
                    fill=(230, 232, 238))
    _panel(d, img, font, old_rgb, MARGIN + BANNER_H + STRIP_H,
           old_t, old_phase, OLD_COLOR)
    _panel(d, img, font, new_rgb,
           MARGIN + BANNER_H + STRIP_H + PANEL_H + GAP + STRIP_H,
           new_t, new_phase, NEW_COLOR)
    return img


def save_gif(frames, path):
    """共享调色板量化后落盘(异常退回原始帧, 由 Pillow 自行处理)。"""
    med = getattr(getattr(Image, "Quantize", Image), "MEDIANCUT", 0)
    nodither = getattr(getattr(Image, "Dither", Image), "NONE", 0)
    try:
        ref = frames[int(FPS * 2.0)].quantize(colors=255, method=med)
        seq = [f.quantize(palette=ref, dither=nodither) for f in frames]
    except Exception:
        seq = frames
    # 帧间隔 30/40/30ms 循环: GIF 百分之一秒粒度下均值 33.3ms = 30fps
    durations = [[30, 40, 30][k % 3] for k in range(len(seq))]
    try:
        seq[0].save(str(path), save_all=True, append_images=seq[1:],
                    duration=durations, loop=0, optimize=True)
    except TypeError:                              # 旧 Pillow 无逐帧时长
        seq[0].save(str(path), save_all=True, append_images=seq[1:],
                    duration=33, loop=0, optimize=True)


# ------------------------------------------------------------------ 主流程
def main():
    if Image is None:
        print("[compare-ink] 错误: 缺少 Pillow(apt install python3-pil)",
              file=sys.stderr)
        return 3
    ap = argparse.ArgumentParser(
        description="新旧 InkHud 水墨浮窗上下对照 GIF(同电平模拟, 无麦克风)")
    ap.add_argument("old_src", help="旧版 ink_hud.py 源码路径")
    ap.add_argument("out_gif", help="输出 GIF 路径")
    args = ap.parse_args()
    old_src = Path(args.old_src)
    out = Path(args.out_gif)
    if not old_src.is_file():
        ap.error("旧版源码不存在: %s" % old_src)
    if not NEW_SRC.is_file():
        ap.error("新版源码不存在: %s" % NEW_SRC)

    font, font_path = load_cjk_font(12)
    zh = font is not None
    print("[compare-ink] 中文字体: %s" % (font_path if zh else "未找到, 标注退英文"))

    try:
        old_mod = load_ink_version("old", old_src)
        if str(NEW_SRC.parent) not in sys.path:    # 供新版模块同目录导入
            sys.path.insert(0, str(NEW_SRC.parent))
        new_mod = load_ink_version("new", NEW_SRC)
        level = SameLevel()
        old_hud = build_hud(old_mod, level, SEED)
        new_hud = build_hud(new_mod, level, SEED)
        for hud in (old_hud, new_hud):
            try:
                hud.set_theme("dark")
            except Exception:
                pass
        huds = (old_hud, new_hud)
    except Exception as exc:
        print("[compare-ink] 导入/构造异常: %r" % exc, file=sys.stderr)
        return 3

    starts, acc = [], 0.0                          # 阶段边界与探针时刻
    for st in STAGES:
        starts.append(acc)
        acc += st[2]
    total = acc
    n_frames = int(round(total * FPS))
    probe_t = {"说话": starts[0] + 2.00, "停顿": starts[1] + 0.65,
               "恢复": starts[2] + 0.55, "等待": starts[3] + 1.10,
               "完成": starts[4] + 1.28}
    probes = {}
    frames = []
    cur = -1
    try:
        for k in range(n_frames):
            t = k / FPS
            si = 0
            for j in range(len(starts) - 1, -1, -1):
                if t + 1e-9 >= starts[j]:
                    si = j
                    break
            if si != cur:                          # 阶段切换: 两栏同拍动作
                cur = si
                action = STAGES[si][3]
                for hud in huds:
                    if action == "recording":
                        hud.recording()
                    elif action == "transcribing":
                        hud.transcribing()
                    elif action == "success":
                        hud.success()
                    # hold: 保持录音相位, 仅电平归零
            level.t = t
            lvl = level()
            covs, rgbs = [], []
            for hud in huds:                       # 同一 t, 同一电平
                surf = hud.render_to_surface(PANEL_W, PANEL_H, t)
                covs.append(coverage(surf))
                rgbs.append(surface_to_rgb(surf))
            name = STAGES[si][0]
            if name in probe_t and name not in probes \
                    and t + 1e-9 >= probe_t[name]:
                probes[name] = tuple(covs)
            frames.append(compose_frame(font, zh, rgbs[0], rgbs[1],
                                        STAGES[si], t, lvl,
                                        getattr(old_hud, "phase", "?"),
                                        getattr(new_hud, "phase", "?")))
    except Exception as exc:
        print("[compare-ink] 渲染异常: %r" % exc, file=sys.stderr)
        return 3

    try:
        out.parent.mkdir(parents=True, exist_ok=True)
        save_gif(frames, out)
    except Exception as exc:
        print("[compare-ink] GIF 写入异常: %r" % exc, file=sys.stderr)
        return 2

    problems, notes = [], []
    for name in STAGES:
        name = name[0]
        if name not in probes:
            problems.append("探针缺失: %s" % name)
            continue
        cov_old, cov_new = probes[name]
        print("[compare-ink] 探针 %-2s 旧=%-6d 新=%d" % (name, cov_old, cov_new))
        if name == "完成":
            if cov_new > 60:
                problems.append("新版完成阶段未淡尽 coverage=%d" % cov_new)
            if cov_old > 60:
                notes.append("旧版完成阶段仍有墨迹(淡出行为差异)")
        else:
            floor = 100 if name == "停顿" else 300
            if cov_new < floor:
                problems.append("新版%s阶段墨迹缺失 coverage=%d" % (name, cov_new))
            if cov_old < floor:
                notes.append("旧版%s阶段墨迹偏少 coverage=%d" % (name, cov_old))
    if not out.is_file() or out.stat().st_size == 0:
        problems.append("GIF 未生成: %s" % out)
    for note in notes:
        print("[compare-ink] 提示: " + note)
    size_kb = out.stat().st_size // 1024 if out.is_file() else 0
    print("[compare-ink] %d 帧 / %.2fs / 30/40/30ms(均30fps) / 面板 %dx%d"
          " / %s (%d KB)"
          % (len(frames), total, PANEL_W, PANEL_H, out, size_kb))
    print("[compare-ink] 终态: 旧=%s 新=%s"
          % (getattr(old_hud, "phase", "?"), getattr(new_hud, "phase", "?")))
    if problems:
        for p in problems:
            print("[compare-ink] FAIL " + p, file=sys.stderr)
        return 2
    print("[compare-ink] OK: 上下旧新对照 GIF -> %s" % out)
    return 0


if __name__ == "__main__":
    sys.exit(main())
