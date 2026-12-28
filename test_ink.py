"""InkHud / InkWave / RhythmTracker / Recorder.level 纯逻辑单元测试。

行为基准: windows/InkWave.cs(V4: 主波+三组次波恒速行进, 整带 1.18 倍
公转, 停顿<=0.22s 保持转速/更久缓降回落, 松手沿各自航向惯性滑行,
渐隐 1.10s 自 fade 起算)与 windows/tests/InkMotion.cs(逐条移植其检查)。
旧版"成形后先散 500ms 再淡出 320ms"等时序断言与 V4 矛盾, 已按
InkMotion.cs 整体替换。

InkWave 移植契约(ink_motion.InkWave + ink_ridge.Ridge, 未满足时以明确
断言报错):
    frame(now, level=0., rhythm=0., accent=0., hits=None)
        level 为未压缩 0..1 峰值(同 C# Draw; 显示压缩在模型内完成);
        显式绝对秒, begin/scatter/fade 的 now=None 表示下一帧锚定,
        帧间 dt 夹取到 0.10s。
    particles 元素含 x/y/alpha/u/kind 字段(kind 0=主带, 4=薄雾; 惯性
        方向/平均不透明度/共转检查直接读取)。
    ridge.curves 四组各 193 点载体曲线(主波+三组次波), curves[0]=主波,
        两端包络归零贴基线 75; ridge.roll 为整带公转相位。
    渐隐     fade() 内含散开并立即计时, finished(now) 在锚点+1.10s 后
        为真; 期间粒子沿释放航向滑行、只变暗不增亮。

不需要显示器、麦克风、网络与 GTK 窗口: InkHud 全部以 show_window=False
构造(纯离屏, 绝不建窗), Recorder 用 object.__new__ 绕过 parec 启动;
cairo 缺失时仅像素类检查跳过, 数值类检查照常运行。另含 audio.level
电平语义、节奏估计与位置夹取到屏幕工作区内。
"""
import math
import threading
import time
import unittest
from unittest.mock import patch

import ink_background
from audio import Recorder
import ink_hud
from ink_hud import (InkHud, InkWave, RhythmTracker,
                     bottom_center_pos, clamp_into_workarea, resolve_position)

STEP = 1.0 / 60.0
FLOOR = 75.0                       # InkWave.cs Floor 基线(静水面)


# ------------------------------------------------------------------ 驱动
def drive(tracker, t0, t1, level_at, dt=STEP):
    """按 dt 步进把 level_at(t) 喂给 tracker, 从 t0 推进到 t1。"""
    t = t0
    while t < t1 - 1e-9:
        tracker.update(t, level_at(t))
        t += dt
    return t


def pulse_train(rate, high=0.8, low=0.02, width=0.12):
    """合成音节脉冲: 每 1/rate 秒一个 width 秒的高电平段。"""
    period = 1.0 / rate

    def level_at(t):
        return high if (t % period) < width else low

    return level_at


class MotionDriver:
    """InkMotion.cs run() 的等价物: 每帧 t += 1/60 后推进一拍。

    只推进模型不盖印(盖印对模型状态无副作用), 需要像素时另用
    paint_wave 取当时一帧, 与 C# 每帧 g.Clear+Draw 等价。
    accent=None 复刻 InkMotion: 仅首个有声帧给 0.8 重音。
    """

    def __init__(self, wave, t0=0.0):
        self.wave = wave
        self.t = float(t0)

    def run(self, frames, level, rhythm=0.4, accent=None):
        wave, t = self.wave, self.t
        for i in range(frames):
            t += STEP
            if accent is None:
                acc = 0.8 if (i == 0 and level > 0) else 0.0
            else:
                acc = accent
            wave.frame(t, level, rhythm, acc)
        self.t = t
        return t


# ------------------------------------------------------------------ 契约访问
def wave_curves(wave):
    """ridge.curves 四组各 193 点的深拷贝快照, curves[0]=主波。"""
    out = [list(c) for c in wave.ridge.curves]
    if len(out) != 4 or any(len(c) != 193 for c in out):
        raise AssertionError(
            "InkWave.ridge.curves 契约: 四组各 193 点(主波+三组次波), "
            "实际 %d 组 %r" % (len(out), [len(c) for c in out]))
    return out


def particle_positions(wave):
    return [(p.x, p.y) for p in wave.particles]


def mean_alpha(wave):
    return sum(p.alpha for p in wave.particles) / len(wave.particles)


def curve_range(curve, lo=0, hi=None):
    """InkMotion.cs Range: [lo, hi) 内最大减最小, 默认全曲线。"""
    seg = curve if hi is None else curve[lo:hi]
    return max(seg) - min(seg)


def assert_coasting(testcase, prev, start, end):
    """InkMotion.cs CheckCoasting: 渐隐沿释放时刻的各自航向滑行。"""
    moving = aligned = 0
    for (px, py), (sx, sy), (ex, ey) in zip(prev, start, end):
        dx, dy = sx - px, sy - py
        ex_, ey_ = ex - sx, ey - sy
        speed = math.hypot(dx, dy)
        if speed < 0.015:
            continue
        moving += 1
        travel = math.hypot(ex_, ey_)
        if travel > 0.01 and dx * ex_ + dy * ey_ > 0.96 * speed * travel:
            aligned += 1
    testcase.assertGreater(moving, 100, "释放时在动的粒子应过百")
    testcase.assertGreater(aligned, 0.9 * moving,
                           "渐隐须沿各自释放航向惯性滑行(方向保持)")


# ------------------------------------------------------------------ 像素
def paint_wave(wave, dark, width=252, height=90, scale=0.6):
    """InkMotion.cs 的 252x90 位图等价: 盖印一帧返回 ARGB32 透明表面。"""
    if ink_hud._cairo is None:
        raise RuntimeError("cairo 不可用")
    surf = ink_hud._cairo.ImageSurface(ink_hud._cairo.FORMAT_ARGB32,
                                      width, height)
    cr = ink_hud._cairo.Context(surf)
    cr.scale(scale, scale)                  # 用户空间 = 420x150 画布
    wave.paint(cr, dark, scale)
    surf.flush()
    return surf


def visible_pixels(surf, white, row_lo=None, row_hi=None):
    """InkMotion.cs Visible/Band: A>20 且墨色匹配(反预乘后比较)。

    BGRA 小端预乘存储, R 反预乘 = R_premul*255//A。
    """
    data = bytes(surf.get_data())
    stride = surf.get_stride()
    w, h = surf.get_width(), surf.get_height()
    lo = 0 if row_lo is None else max(0, row_lo)
    hi = h if row_hi is None else min(h, row_hi)
    n = 0
    for y in range(lo, hi):
        base = y * stride + 3
        for x in range(w):
            i = base + 4 * x
            a = data[i]
            if a <= 20:
                continue
            r = data[i - 1] * 255 // a
            if (r > 210 if white else r < 45):
                n += 1
    return n


# ------------------------------------------------------------------ 节奏
class RhythmTest(unittest.TestCase):
    """音节间隔估节奏(RhythmTracker): 快语速高流速、慢语速归零、静默保持。"""

    def test_fast_speech_high_rhythm(self):
        tr = RhythmTracker()
        drive(tr, 0.0, 3.0, pulse_train(3.0))          # 3 音节/秒
        self.assertGreaterEqual(tr.onset_count, 8)
        self.assertGreater(tr.rhythm, 0.5)

    def test_slow_speech_zero_rhythm(self):
        tr = RhythmTracker()
        drive(tr, 0.0, 2.5, pulse_train(1.0))          # 1 音节/秒
        self.assertGreaterEqual(tr.onset_count, 2)
        self.assertAlmostEqual(tr.rhythm, 0.0)

    def test_silence_keeps_estimate_and_decays_accent(self):
        tr = RhythmTracker()
        # 在最后一次起音后采样，避免把脉冲间的静默算成重音。
        end = drive(tr, 0.0, 3.05, pulse_train(3.0))
        held = tr.rhythm
        self.assertGreater(tr.accent, 0.4)
        drive(tr, end, end + 2.0, lambda t: 0.0)
        self.assertEqual(tr.rhythm, held)
        self.assertLess(tr.accent, 0.05)

    def test_no_onset_below_gate(self):
        tr = RhythmTracker()
        drive(tr, 0.0, 2.0, lambda t: 0.08)            # 门限下恒压
        self.assertEqual(tr.onset_count, 0)
        self.assertEqual(tr.rhythm, RhythmTracker.DEFAULT_RHYTHM)


# ------------------------------------------------------------------ 状态机
class InkWaveLifecycleTest(unittest.TestCase):
    """InkWave 状态机与 1.10s 渐隐窗(对齐 InkWave.cs, 取代旧 320ms 断言)。"""

    def test_idle_live_scatter_fade_states(self):
        w = InkWave()
        self.assertEqual(w.state, "idle")
        self.assertTrue(w.finished(0.0))
        w.begin(0.0)
        self.assertEqual(w.state, "live")
        self.assertFalse(w.finished(0.05))
        d = MotionDriver(w, 0.0)
        d.run(36, 0.14)
        self.assertEqual(w.state, "live")
        self.assertGreater(curve_range(wave_curves(w)[0]), 8.0)  # 成形
        w.scatter()
        d.run(2, 0.0)
        self.assertEqual(w.state, "scattered")
        self.assertFalse(w.finished(d.t))
        w.fade()
        self.assertEqual(w.state, "fading")
        d.run(12, 0.0)
        self.assertEqual(w.state, "fading")            # 0.2s < 1.1s
        self.assertFalse(w.finished(d.t))
        d.run(45, 0.0)                                  # 0.95s < 1.1s
        self.assertEqual(w.state, "fading")
        self.assertFalse(w.finished(d.t))
        d.run(15, 0.0)                                  # 1.2s >= 1.1s
        self.assertEqual(w.state, "idle")
        self.assertTrue(w.finished(d.t + 0.01))

    def test_fade_from_live_starts_clock_immediately(self):
        # 旧模型: 成形后 fade 先散开 500ms 才淡出(V4 矛盾点)。
        # InkWave.cs: Fade() 内含 Scatter(), 1.10s 从 fade 锚点起算。
        w = InkWave()
        w.begin(0.0)
        d = MotionDriver(w, 0.0)
        d.run(36, 0.14)
        w.fade()
        self.assertEqual(w.state, "fading")
        d.run(64, 0.0)                                  # ~1.07s < 1.1s
        self.assertEqual(w.state, "fading")
        self.assertFalse(w.finished(d.t))
        d.run(8, 0.0)                                   # ~1.2s >= 1.1s
        self.assertEqual(w.state, "idle")
        self.assertTrue(w.finished(d.t))

    def test_begin_interrupts_fade(self):
        w = InkWave()
        w.begin(0.0)
        d = MotionDriver(w, 0.0)
        d.run(30, 0.6)
        w.fade()
        self.assertEqual(w.state, "fading")
        w.begin()                                       # 重入: 重新聚合
        self.assertEqual(w.state, "live")
        d.run(30, 0.5)
        self.assertEqual(w.state, "live")
        self.assertGreater(curve_range(wave_curves(w)[0]), 8.0)

    def test_scatter_fade_noop_when_idle(self):
        w = InkWave()
        w.scatter()
        w.fade()
        self.assertEqual(w.state, "idle")
        self.assertTrue(w.finished(0.0))

    def test_pending_and_explicit_clock_anchor(self):
        w = InkWave()
        w.begin()                                       # now=None: 下一帧锚定
        w.frame(5.0, 0.6, 0.4, 0.0)
        self.assertEqual(w.state, "live")                # 首帧 dt=0, 不炸
        w.frame(5.5, 0.6, 0.4, 0.0)
        self.assertEqual(w.state, "live")
        w2 = InkWave()
        w2.begin(0.0)
        w2.frame(100.0, 0.6, 0.4, 0.0)                  # 大跳变: dt 夹取
        self.assertEqual(w2.state, "live")
        w2.frame(100.2, 0.0, 0.0, 0.0)
        self.assertEqual(w2.state, "live")


# ------------------------------------------------------------------ InkMotion
class InkMotionPortTest(unittest.TestCase):
    """windows/tests/InkMotion.cs 逐条移植(合成电平, 无麦克风/显示器)。

    覆盖: 明暗对比滞回; 轻声可见 -> 重音增强 -> 两端收拢锚定 -> 静音
    回落; 结果期快速淡出/重录重启/等待漂浮 -> 惯性方向与渐隐平缓 ->
    1.10s 归空; 大音量与静音释放同样只沿航向变暗; 语音历史驱动主波;
    交替音量块间平滑行进; 四条波编织行进; 中带共转; 稳态转速与停顿缓降。
    """

    def test_background_contrast_hysteresis(self):
        # InkMotion: UseWhite(30,false)/UseWhite(225,true)/125 滞回。
        self.assertEqual(ink_background.theme_for(30, "light"), "dark")
        self.assertEqual(ink_background.theme_for(225, "dark"), "light")
        self.assertEqual(ink_background.theme_for(125, "dark"), "dark")
        self.assertEqual(ink_background.theme_for(125, "light"), "light")

    def test_soft_speech_then_accent_swells_ridge(self):
        w = InkWave()
        w.begin(0.0)
        d = MotionDriver(w, 0.0)
        d.run(36, 0.014)                        # 轻声 0.6s: 波形可见
        ridge = wave_curves(w)[0]
        soft = curve_range(ridge)
        self.assertGreater(soft, 8.0)           # InkMotion "soft"
        d.run(36, 0.14)                         # 提高音量: 峰谷明显更高
        ridge = wave_curves(w)[0]
        self.assertGreater(curve_range(ridge), soft * 1.4)      # "accent"
        # 行波包络向两端收拢, 两端锚在基线。
        body = curve_range(ridge, 39, 154)
        left = curve_range(ridge, 0, 39)
        right = curve_range(ridge, 154, 193)
        self.assertGreater(left, 1.0)
        self.assertGreater(right, 1.0)
        self.assertLess(left, body)             # "tapered edges"
        self.assertLess(right, body)
        self.assertLess(abs(ridge[0] - FLOOR), 1.0)            # "anchored tips"
        self.assertLess(abs(ridge[192] - FLOOR), 1.0)
        d.run(60, 0.0)                          # 静音 1s: 回落到近水平
        self.assertLess(curve_range(wave_curves(w)[0]), 3.0)   # "pause"

    @unittest.skipIf(ink_hud._cairo is None, "需要 Cairo")
    def test_soft_black_accent_white_pixels_and_pause(self):
        w = InkWave()
        w.begin(0.0)
        d = MotionDriver(w, 0.0)
        d.run(36, 0.014)
        surf = paint_wave(w, dark=False)                 # 黑墨
        self.assertGreater(visible_pixels(surf, False), 80)   # "soft/black"
        d.run(36, 0.14)
        surf = paint_wave(w, dark=True)                 # 换白墨重盖整帧
        self.assertGreater(visible_pixels(surf, True), 100)  # "white"
        data = bytes(surf.get_data())
        self.assertEqual(data[3], 0)                    # 画布角落透明
        d.run(60, 0.0)
        surf = paint_wave(w, dark=True)
        self.assertGreater(visible_pixels(surf, True), 30)    # 暂停仍有墨

    def test_four_curves_braided_with_dominant_main(self):
        w = InkWave()
        w.begin(0.0)
        d = MotionDriver(w, 0.0)
        d.run(60, 0.14)
        before = wave_curves(w)                  # 契约: 四组各 193 点
        ranges = [curve_range(c) for c in before]
        for i, r in enumerate(ranges):
            self.assertGreater(r, 5.0, "第 %d 条波应可见起伏" % i)
        for i, r in enumerate(ranges[1:]):
            self.assertGreater(ranges[0], r,
                               "主波应始终主导(次波 %d)" % (i + 1))
        d.run(30, 0.14)
        after = wave_curves(w)
        for i, (b, a) in enumerate(zip(before, after)):
            moved = sum(abs(x - y) for x, y in zip(b, a)) / 193.0
            self.assertGreater(moved, 2.0, "第 %d 条波 0.5s 内应行进" % i)
        for i in (1, 2, 3):                      # 编织而非重叠
            braid = sum(abs(x - y) for x, y in zip(after[0], after[i])) / 193.0
            self.assertGreater(braid, 3.0, "次波 %d 应与主波错开" % i)
        braid = sum(abs(x - y) for x, y in zip(after[1], after[2])) / 193.0
        self.assertGreater(braid, 2.0, "相邻次波应彼此错开")

    def test_speech_history_drives_motion(self):
        # 同一时钟与终末音量: 先说话再轻声 vs 先静默再轻声, 波位不同。
        w = InkWave()
        d = MotionDriver(w, 0.0)
        start = d.t
        w.begin()
        d.run(120, 0.13)
        d.run(30, 0.09)
        spoken = wave_curves(w)[0]
        d.t = start                               # 时钟回卷复跑
        w.begin()
        d.run(120, 0.0)
        d.run(30, 0.09)
        ridge = wave_curves(w)[0]
        delta = sum(abs(a - b) for a, b in zip(spoken, ridge)) / len(ridge)
        self.assertGreater(delta, 1.0)           # "speech history drives motion"

    def test_alternating_blocks_travel_smoothly(self):
        # 交替大小声块: 主波持续行进(多处峰谷), 速度变化远小于位移。
        w = InkWave()
        w.begin(0.0)
        d = MotionDriver(w, 0.0)
        last = [0.0] * 193
        spd = [0.0] * 193
        distance = change = 0.0
        turns = 0
        for f in range(150):
            d.run(1, 0.035 if f % 4 < 2 else 0.18, rhythm=0.5, accent=0.0)
            ridge = wave_curves(w)[0]
            for j in range(1, 192):
                v = ridge[j] - last[j]
                if f >= 30:
                    distance += abs(v)
                    change += abs(v - spd[j])
                    if abs(ridge[j] - FLOOR) > 4.0 \
                            and (ridge[j] - ridge[j - 1]) \
                            * (ridge[j + 1] - ridge[j]) < 0:
                        turns += 1
                spd[j] = v
                last[j] = ridge[j]
        self.assertGreaterEqual(turns, 6 * 120)   # 峰谷持续行进
        self.assertGreater(distance, 100.0)
        self.assertLess(change, distance * 0.65)  # 块间平滑

    def test_adjacent_grains_share_the_rotation(self):
        # InkMotion: 中带主粒的集体绕转(共享 roll), 幅度可见。
        w = InkWave()
        w.begin(0.0)
        d = MotionDriver(w, 0.0)
        d.run(60, 0.16)                           # 先进入稳定行进态
        lo = hi = None
        for _ in range(32):
            d.run(4, 0.16)
            shift = 0.0
            grains = 0
            for p in w.particles:
                if p.kind != 0:
                    continue
                u = p.u
                if abs(u - 0.5) > 0.025:
                    continue
                shift += p.x - (55.0 + 310.0 * u)
                grains += 1
            self.assertGreater(grains, 10)       # "main ribbon populated"
            shift /= grains
            lo = shift if lo is None else min(lo, shift)
            hi = shift if hi is None else max(hi, shift)
        self.assertGreater(0.6 * (hi - lo), 8.0)  # "visible shared rotation"

    def test_speech_roll_rate_steady_and_pause_eases(self):
        # 连续说话: 转速恒定(2.1*1.18 rad/s), 音量/重音摆动不扰速;
        # 100ms 停顿只缓降不停滞。
        w = InkWave()
        w.begin(0.0)
        d = MotionDriver(w, 0.0)
        prev = w.ridge.roll
        speeds = []
        for t in range(210):
            loud = t % 10 < 5
            d.run(1, 0.18 if loud else 0.05, rhythm=0.5,
                  accent=0.9 if loud else 0.0)
            now_roll = w.ridge.roll
            if t >= 90:
                speeds.append(now_roll - prev)
            prev = now_roll
        mean = sum(speeds) / len(speeds)
        spread = max(speeds) - min(speeds)
        expected = 2.1 * 1.18 / 60.0
        self.assertLess(abs(mean - expected), 0.01 * expected,
                        "稳态转速应为 2.1*1.18 rad/s")
        self.assertLessEqual(spread, 0.10 * mean)
        pause_vel = 0.0
        for _ in range(6):
            d.run(1, 0.0)
            now_roll = w.ridge.roll
            pause_vel = now_roll - prev
            prev = now_roll
        self.assertGreater(pause_vel, 0.75 * mean)   # 停顿缓降不停

    @unittest.skipIf(ink_hud._cairo is None, "需要 Cairo")
    def test_result_lifecycle_pixels_coasting_and_fade(self):
        w = InkWave()
        w.begin(0.0)
        d = MotionDriver(w, 0.0)
        d.run(22, 0.15)                          # 短促说话后立刻出结果
        w.scatter()
        w.fade()
        d.run(12, 0.0)
        self.assertFalse(w.finished(d.t))        # 0.2s: 渐隐刚起步
        surf = paint_wave(w, dark=True)
        self.assertGreater(visible_pixels(surf, True), 40)   # "fast result"
        w.begin()                                # 结果期重录: 重新聚合
        d.run(30, 0.05)
        self.assertFalse(w.finished(d.t))
        surf = paint_wave(w, dark=True)
        self.assertGreater(visible_pixels(surf, True), 80)    # "restart"
        w.scatter()
        d.run(89, 0.0)
        prev = particle_positions(w)
        d.run(1, 0.0)
        start = particle_positions(w)
        self.assertFalse(w.finished(d.t))
        surf = paint_wave(w, dark=True)
        self.assertGreater(visible_pixels(surf, True), 30)   # "waiting"
        dim = mean_alpha(w)
        w.fade()
        d.run(27, 0.0)                           # 0.45s: 仍在渐隐窗内
        assert_coasting(self, prev, start, particle_positions(w))
        dimmed = mean_alpha(w)
        self.assertGreater(dimmed, 0.04 * dim)   # 渐隐平缓
        self.assertLess(dimmed, 0.95 * dim)
        surf = paint_wave(w, dark=True)
        self.assertGreater(
            visible_pixels(surf, True, surf.get_height() // 3,
                           surf.get_height() * 2 // 3),
            10)                                 # "no hollow centre"
        d.run(48, 0.0)                           # 1.25s >= 1.10s
        self.assertTrue(w.finished(d.t))
        surf = paint_wave(w, dark=True)
        self.assertEqual(visible_pixels(surf, True), 0)      # "fade"

    def test_high_velocity_release_keeps_each_heading(self):
        # InkMotion: 大音量释放后的渐隐也要沿各自航向滑行。
        w = InkWave()
        w.begin(0.0)
        d = MotionDriver(w, 0.0)
        d.run(50, 0.17)
        w.scatter()
        d.run(10, 0.0)
        prev = particle_positions(w)
        d.run(1, 0.0)
        start = particle_positions(w)
        w.fade()
        d.run(27, 0.0)
        assert_coasting(self, prev, start, particle_positions(w))

    def test_silent_release_fade_never_brightens(self):
        # 静音直入 Fade(): 渐隐只许变暗, 不许把暗粒抬回等待态墨色。
        w = InkWave()
        w.begin(0.0)
        d = MotionDriver(w, 0.0)
        d.run(48, 0.0)
        w.fade()
        dim0 = mean_alpha(w)
        d.run(18, 0.0)
        self.assertLess(mean_alpha(w), dim0)     # "fade never brightens"


# ------------------------------------------------------------------ HUD 相位
class HudStateTest(unittest.TestCase):
    """InkHud 相位机: 录音/识别/成功渐隐/取消, 纯离屏驱动(render_to_surface)。"""

    @staticmethod
    def make(level=None, store=None):
        return InkHud(get_level=level, position_store=store,
                      show_window=False)

    def test_lifecycle_hidden_to_faded(self):
        hud = self.make(level=lambda: 0.7)
        self.assertEqual(hud.phase, "hidden")
        hud.recording()
        self.assertEqual(hud.phase, "recording")
        hud.render_to_surface(420, 150, 0.05)
        hud.render_to_surface(420, 150, 0.9)
        self.assertEqual(hud.phase, "recording")
        hud.transcribing()
        self.assertEqual(hud.phase, "transcribing")
        hud.render_to_surface(420, 150, 2.2)
        hud.render_to_surface(420, 150, 3.0)
        self.assertEqual(hud.phase, "transcribing")
        hud.success()
        self.assertEqual(hud.phase, "fading")
        hud.render_to_surface(420, 150, 3.5)           # 渐隐窗内(1.10s)
        self.assertEqual(hud.phase, "fading")
        hud.render_to_surface(420, 150, 4.05)          # 未满 1.10s
        self.assertEqual(hud.phase, "fading")
        hud.render_to_surface(420, 150, 4.7)           # 渐隐完成自动隐藏
        self.assertEqual(hud.phase, "hidden")

    def test_cancel_and_hide_immediately(self):
        hud = self.make(level=lambda: 0.6)
        hud.recording()
        hud.cancel()
        self.assertEqual(hud.phase, "hidden")
        hud.recording()
        hud.hide()
        self.assertEqual(hud.phase, "hidden")
        hud.cancel()                                   # 幂等
        self.assertEqual(hud.phase, "hidden")

    def test_recording_interrupts_fade(self):
        hud = self.make(level=lambda: 0.5)
        hud.recording()
        hud.render_to_surface(420, 150, 0.5)
        hud.success()
        self.assertEqual(hud.phase, "fading")
        hud.recording()                                # 打断渐隐重新聚合
        self.assertEqual(hud.phase, "recording")
        hud.render_to_surface(420, 150, 0.7)
        self.assertEqual(hud.phase, "recording")

    def test_fade_deadline_fallback(self):
        hud = self.make(level=lambda: 0.5)
        hud.recording()
        hud.render_to_surface(420, 150, 0.5)
        hud.success()                                  # 兜底 = 0.5 + 6.0
        with patch.object(hud._wave, "finished", return_value=False):
            hud.render_to_surface(420, 150, 0.9)
            self.assertEqual(hud.phase, "fading")
            hud.render_to_surface(420, 150, 6.4)       # 未到兜底
            self.assertEqual(hud.phase, "fading")
            hud.render_to_surface(420, 150, 7.0)       # 超过兜底强制隐藏
            self.assertEqual(hud.phase, "hidden")

    def test_position_store_read_on_recording(self):
        box = {"pos": (12, 34), "read": 0, "written": None}

        def store(*args):
            if not args:
                box["read"] += 1
                return box["pos"]
            box["written"] = args[0]

        hud = self.make(store=store)
        hud.recording()                                # 每次开录重读落盘位置
        self.assertEqual(box["read"], 1)
        hud.transcribing()
        self.assertEqual(box["read"], 1)               # 识别不重读

    def test_theme_switch(self):
        hud = self.make()
        self.assertEqual(hud.theme, "dark")
        hud.set_theme("light")
        self.assertEqual(hud.theme, "light")
        hud.set_theme("dark")
        self.assertEqual(hud.theme, "dark")

    def test_auto_contrast_and_stale_result(self):
        hud = self.make()
        hud.set_theme("auto")
        token = hud._sample_id
        for value, expected in [(230, "light"), (118, "light"), (28, "dark"),
                                (130, "dark"), (None, "dark")]:
            hud._apply_background(token, value)
            self.assertEqual(hud.theme, expected)
        hud.set_theme("light")
        hud._apply_background(token, 0)
        self.assertEqual(hud.theme, "light")


# ------------------------------------------------------------------ 位置
class PositionTest(unittest.TestCase):
    """位置夹取到屏幕工作区内 + 默认底部居中。"""

    WA = (100, 50, 800, 600)

    def test_clamp_into_workarea(self):
        self.assertEqual(clamp_into_workarea(0, 0, 420, 150, self.WA),
                         (100, 50))
        self.assertEqual(
            clamp_into_workarea(10000, 10000, 420, 150, self.WA),
            (480, 500))
        self.assertEqual(clamp_into_workarea(300, 200, 420, 150, self.WA),
                         (300, 200))                   # 区内原样保留

    def test_clamp_oversized_window(self):
        self.assertEqual(clamp_into_workarea(400, 300, 900, 700, self.WA),
                         (100, 50))                    # 窗大于工作区贴左上

    def test_bottom_center_default(self):
        self.assertEqual(bottom_center_pos((0, 0, 1920, 1040), 420, 150),
                         ((1920 - 420) // 2, 1040 - 150 - 18))

    def test_bottom_center_narrow_screen(self):
        self.assertEqual(bottom_center_pos((0, 0, 300, 200), 420, 150),
                         (0, 32))                      # 窄屏夹回左缘

    def test_resolve_position(self):
        wa = (0, 0, 1920, 1040)
        self.assertEqual(resolve_position(None, 420, 150, wa),
                         bottom_center_pos(wa, 420, 150))
        self.assertEqual(resolve_position((-100, 9999), 420, 150, wa),
                         (0, 890))                     # 自定义位置夹回工作区


# ------------------------------------------------------------------ 电平
class RecorderLevelTest(unittest.TestCase):
    """Recorder.level: 最近 ~50ms RMS 归一化; 停录/停更>150ms 归零。"""

    @staticmethod
    def make(pcm=b"", done=False, stale=0.0):
        rec = object.__new__(Recorder)                 # 不启动 parec
        rec._done = threading.Event()
        if done:
            rec._done.set()
        rec._lock = threading.Lock()
        rec._buf = bytearray(pcm)
        rec._last_pcm = time.monotonic() - stale if stale else \
            time.monotonic()
        return rec

    def test_zero_when_stopped(self):
        rec = self.make(pcm=b"\x00\x40" * 800, done=True)
        self.assertEqual(rec.level, 0.0)

    def test_zero_when_stale(self):
        rec = self.make(pcm=b"\x00\x40" * 800, stale=0.3)   # >150ms 无更新
        self.assertEqual(rec.level, 0.0)

    def test_zero_without_data(self):
        rec = self.make(pcm=b"")
        self.assertEqual(rec.level, 0.0)

    def test_peak_normalization(self):
        rec = self.make(pcm=b"\x00\x00" * 799 + b"\x00\x80")
        self.assertEqual(rec.level, 1.0)
        rec = self.make(pcm=b"\x00\x40" * 800)         # +16384 恒幅 -> 0.5
        self.assertAlmostEqual(rec.level, 0.5, delta=0.01)
        rec = self.make(pcm=b"\xff\x7f" * 800)         # +32767 恒幅 -> ~1.0
        self.assertGreaterEqual(rec.level, 0.999)
        rec = self.make(pcm=b"\x00\x00" * 800)         # 纯静音 -> 0
        self.assertEqual(rec.level, 0.0)

    @unittest.skipIf(ink_hud._cairo is None, "需要 Cairo")
    def test_pcm_controls_rendered_height(self):
        rec = self.make()
        hud = InkHud(get_level=lambda: rec.level, show_window=False)
        hud.recording()
        heights = []
        for phase, sample in enumerate((0, 700, 6200, 0)):
            rec._buf = bytearray(sample.to_bytes(2, "little") * 800)
            for frame in range(60):                    # 每相位 1s @ 60fps
                rec._last_pcm = time.monotonic()
                hud._tick(phase + frame / 60.0)
            surf = hud.render_to_surface(504, 180, phase + 0.999)
            alpha = bytes(surf.get_data())[3::4]
            # 每列最深的点代表主线；用分位数排除少量飞墨。
            ridge = sorted(max(range(180), key=alpha[x::504].__getitem__)
                           for x in range(102, 402))
            heights.append(ridge[270] - ridge[30])
        silent, quiet, loud, released = heights
        self.assertLess(max(silent, released), 8)      # 静音/释放后回落
        self.assertGreater(quiet, 10)
        self.assertGreater(loud, quiet + 10)

    def test_window_uses_only_recent_tail(self):
        loud = b"\x00\x40" * 800                       # 各 50ms
        quiet = b"\x00\x00" * 800
        rec = self.make(pcm=loud + quiet)              # 最近 50ms 静音
        self.assertLess(rec.level, 0.02)
        rec = self.make(pcm=quiet + loud)              # 最近 50ms 半幅
        self.assertGreater(rec.level, 0.45)


# ------------------------------------------------------------------ 冒烟
class OffscreenRenderTest(unittest.TestCase):
    """离屏渲染冒烟: 透明背景 + 墨迹可见 + 渐隐归空(需 cairo, 无需显示)。"""

    @staticmethod
    def pixels(surf):
        data = surf.get_data()
        return sum(1 for i in range(3, len(data), 4) if data[i])

    def test_render_pipeline_transparent(self):
        if ink_hud._cairo is None:
            self.skipTest("cairo 不可用")
        hud = InkHud(get_level=lambda: 0.8, position_store=None,
                     show_window=False)
        hud.recording()
        surf = hud.render_to_surface(420, 150, 0.05)
        self.assertEqual((surf.get_width(), surf.get_height()), (420, 150))
        surf = hud.render_to_surface(420, 150, 0.9)    # 成形波形
        try:
            n = self.pixels(surf)
        except Exception:
            self.skipTest("无法读取 surface 像素")
        self.assertGreater(n, 2000)
        self.assertGreater(self.pixels(hud.render_to_surface(840, 300, 0.91)), 2000)
        data = surf.get_data()
        self.assertEqual(data[(2 * 420 + 2) * 4 + 3], 0)   # 画布角落透明
        hud.transcribing()
        hud.render_to_surface(420, 150, 2.2)
        surf = hud.render_to_surface(420, 150, 3.0)    # 云团漂浮
        self.assertGreater(self.pixels(surf), 2000)
        hud.success()
        surf = hud.render_to_surface(420, 150, 3.5)    # 渐隐中仍可见
        self.assertEqual(hud.phase, "fading")
        self.assertGreater(self.pixels(surf), 0)
        surf = hud.render_to_surface(420, 150, 4.7)    # 1.10s 后全透明
        self.assertEqual(hud.phase, "hidden")
        self.assertEqual(self.pixels(surf), 0)


if __name__ == "__main__":
    unittest.main()
