#!/usr/bin/env python3
"""check-split.py — InkHud auto 逐粒取色(黑白分屏)在屏验收, 只读内存判定。
临时 GTK 分屏底窗(左黑右白, 用后即毁); 真实 InkHud 浮窗(auto 墨色, 合成正弦
电平, 禁麦克风)由 hud._win.move 骑分屏中线, 靠浮窗自身 auto 机制取色: 后台
限频 sample_grid 只读浮窗底下矩形 -> _tick 每拍 wave.colorize 逐粒定色(暗底
格白墨 shade->1 / 亮底格黑墨 shade->0)。判定只读内存 hud._wave.particles[]
.shade(1 白 0 黑): 左黑右白时左区均值应 >=0.9、右区 <=0.1, 连续 5 帧后交换
左右, 两区均值须翻转并再稳定 5 帧(中线两侧留 14 画布像素裕量, 飞墨不判)。
红线: 禁麦克风/禁设置(独立实例, 不触服务与配置)/禁存屏(零文件写入)/禁
再委派。退出码: 0 通过; 2 判据失败; 3 环境或版本错误。
"""
import sys, time, math
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
import gi
gi.require_version("Gtk", "3.0")
from gi.repository import Gtk, Gdk, GdkX11, GLib
import ink_hud
W, H, GOOD, STEP = 640, 320, 5, 0.30          # 底窗尺寸/每轮稳定帧数/帧间隔
LO, HI, MARGIN, MIN_N = 0.90, 0.10, 14.0, 80  # 白黑均值阈/边界裕量/每侧最少样本
def die(code, msg):
    print("FAIL", msg, file=sys.stderr, flush=True)
    sys.exit(code)
disp = Gdk.Display.get_default()
if disp is None or not isinstance(disp, GdkX11.X11Display): die(3, "需 X11/XWayland 显示会话")
wa = (disp.get_primary_monitor() or disp.get_monitor(0)).get_workarea()
if wa.width < W + 40 or wa.height < H + 40: die(3, "工作区过小 %dx%d" % (wa.width, wa.height))
st = {"swap": False, "round": 0, "good": 0, "next": 0.0, "rt0": 0.0, "hb": 0.0,
      "bnd": 210.0, "code": None, "msg": ""}
win = Gtk.Window(title="check-split 分屏验收(临时)")
win.set_decorated(False); win.set_resizable(False); win.set_default_size(W, H)
win.move(wa.x + (wa.width - W) // 2, wa.y + (wa.height - H) // 2)
area = Gtk.DrawingArea(); win.add(area)
def on_draw(w, cr):
    m, h = w.get_allocated_width() // 2, w.get_allocated_height()
    l, r = ((1, 1, 1), (0, 0, 0)) if st["swap"] else ((0, 0, 0), (1, 1, 1))
    cr.set_source_rgb(*l); cr.rectangle(0, 0, m, h); cr.fill()
    cr.set_source_rgb(*r); cr.rectangle(m, 0, w.get_allocated_width() - m, h); cr.fill()
    return True
area.connect_after("draw", on_draw)
win.connect("delete-event", lambda *a: True)
win.show_all()
t0 = time.monotonic()
hud = ink_hud.InkHud(get_level=lambda: 0.28 + 0.14 * math.sin(time.monotonic() * 2.0),
                     position_store=lambda *a: None, show_window=True)
if not hasattr(hud._wave, "colorize") or not hasattr(hud._wave.particles[0], "shade"):
    die(3, "ink_motion 版本不符: 需逐粒取色引擎(colorize/shade)")
hud.set_theme("auto"); hud.recording()
if hud._win is None or getattr(hud, "_opaque", True): die(3, "浮窗未创建或无合成器(auto 采样被禁用)")
def means():
    lo, hi = st["bnd"] - MARGIN, st["bnd"] + MARGIN
    ls = rs = ln = rn = un = 0
    for p in hud._wave.particles:
        s = p.shade
        if s is None: un += 1
        elif p.x < lo: ls += s; ln += 1
        elif p.x > hi: rs += s; rn += 1
    return (ls / ln if ln else -1.0), (rs / rn if rn else -1.0), un, ln, rn
def end(code, msg):
    try:
        hud.cancel(); win.destroy()
    except Exception: pass
    st.update(code=code, msg=msg); Gtk.main_quit()
def tick():
    now = time.monotonic()
    if now - t0 > 90: end(2, "总超时 90s"); return False
    try:
        gw = win.get_window(); bx, by = gw.get_origin(); bw, bh = gw.get_width(), gw.get_height()
    except Exception:
        bx, by = win.get_position(); bw, bh = win.get_size()
    hx, hy = hud._win.get_position()
    if now >= t0 + 0.6: hud._win.move(bx + bw // 2 - 126, by + bh // 2 - 45)
    st["bnd"] = (bx + bw // 2 - hx) * 420.0 / 252.0
    if now < st["next"]: return True
    st["next"] = now + STEP
    lm, rm, un, ln, rn = means()
    good = un == 0 and ln >= MIN_N and rn >= MIN_N and (
        (lm >= LO and rm <= HI) if st["round"] == 0 else (lm <= HI and rm >= LO))
    st["good"] = st["good"] + 1 if good else 0
    if good:
        print("[check-split] 轮%d 稳定 %d/%d: 左均值 %.3f 右均值 %.3f" % (st["round"] + 1, st["good"], GOOD, lm, rm), flush=True)
        if st["good"] >= GOOD:
            if st["round"] == 0:
                st.update(swap=True, round=1, rt0=now, good=0); area.queue_draw()
                print("[check-split] 交换左右(左白右黑)重测", flush=True)
            else:
                end(0, ""); return False
    elif now >= st["hb"]:
        st["hb"] = now + 2.0
        print("[check-split] 轮%d 等待/未达标: 左 %.3f(样本%d) 右 %.3f(样本%d) 未取色 %d" % (st["round"] + 1, lm, ln, rm, rn, un), flush=True)
    if st["good"] == 0 and now - (st["rt0"] or t0) > 12:
        end(2, "轮%d 12s 未稳定: 左均值 %.3f(样本%d) 右均值 %.3f(样本%d) 未取色 %d" % (st["round"] + 1, lm, ln, rm, rn, un)); return False
    return True
GLib.timeout_add(100, tick)
Gtk.main()
if st["code"] in (None, 0):
    print("PASS: 两轮各稳定 %d 帧: 左黑右白->左区白(1)右区黑(0), 交换后翻转; 无麦克风/无设置/无存屏" % GOOD, flush=True)
    sys.exit(0)
print("FAIL " + (st["msg"] or "判据未达"), file=sys.stderr, flush=True)
sys.exit(st["code"] or 2)
