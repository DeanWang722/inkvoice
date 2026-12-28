"""InkHud 自动取色 / InkWave.colorize 本地定色验收测试(本文件即验收规范)。

InkWave.colorize(grid, now) —— grid 为 60×30 行主序亮度 bytes(长 1800,
值 0..255)覆盖 420×150 画布, 每格 7×5 逻辑像素(列 cx 覆盖
x∈[7cx, 7cx+7), 行 cy 覆盖 y∈[5cy, 5cy+5), idx = cy*60+cx):
    * 判定阈同 ink_background.theme_for: 格值 <105 暗底取白墨、>143 亮底
      取黑墨、105..143 迟滞带内维持原目标色(双向粘滞, 含两端);
    * 目标按"格"迟滞归一(同底统一): 状态存于 60×30 格而非粒子 ——
      同格粒子统一同目标(p.shade_target 镜像该格目标), 同值异历史
      的两格带内各自粘滞(同底 124 可左白右黑共存); 首次(或
      grid=None / begin 重录后)落点按中点 124 折中立即定色;
    * 内区(1..58 列 × 1..28 行)孤立单格亮/暗噪点被 8 邻中值吸收,
      覆盖粒子不翻色; 边界一圈(0/59 列, 0/29 行)不抑制, 原值照判;
      多格宽的真实亮/暗带是结构, 照常翻色;
    * 去噪与迟滞按 grid 内容缓存: 同内容帧间直接复用, 内容变化才重算;
    * 翻色为指数平滑渐变, 速率 60/s: 单帧 1/60s 完成 1-exp(-1)≈63.2%,
      三帧(50ms)完成 95%(余 exp(-3)≈5%) —— "50ms" 即 95% 完成时间的
      定义, 逐帧单调逼近, 绝非"50ms 去抖后瞬间跳变";
    * 越界落点夹到最近边缘格取色(左右夹列 0/59, 上下夹行 0/29),
      不悬置、不撇下原色;
    * 在飞飞墨(fade_span>0)逐滴同规取色; 新生滴不带旧色, 待下次
      colorize 立即定色; grid=None 重置全部 shade(含在飞滴)为 None,
      长度不符抛 ValueError。

墨粒编制 —— 较 C# V4 密度(density 1.70 = 2584)增粒约 20%:
3101 = 主峰 1300 + 副带 554+332+221 + 薄雾 694, 飞墨池仍 48;
各带比例与运动行为不变。

InkHud 自动主题 —— set_theme("auto") 只切模式不动全局色; _apply_background
(token, grid) 收 60×30 亮度网格(过期 token / grid=None / 手动模式一律忽略,
返回 False 并清 _pending), 之后离屏 render_to_surface 逐帧按帧钟推进
colorize 渐变并逐粒盖印: 暗底白墨、亮底黑墨, 分屏背景即分屏反色;
set_theme("light"/"dark") 手动覆盖一切背景, 重新 set_theme("auto") 恢复跟随。
翻色中间态在 9 档灰度下落 exp(-1)≈37% 对应档(首帧均 R≈96±12)。

不需要显示器、麦克风、网络与 GTK 窗口: InkHud 全部以 show_window=False
纯离屏构造; cairo 缺失时像素类检查整类跳过, 模型类检查照常运行。
"""
import math
import unittest

import ink_hud
from ink_hud import InkHud, InkWave

STEP = 1.0 / 60.0                    # 60fps 帧距
W, H = 420, 150                      # 离屏画布(与逻辑画布 1:1)
COLS, ROWS = 60, 30                  # 亮度网格
CELLS = COLS * ROWS
DARK, BRIGHT, MID = 30, 225, 124     # 背景亮度档: 暗 / 亮 / 迟滞带内

GRID_DARK = bytes([DARK]) * CELLS
GRID_BRIGHT = bytes([BRIGHT]) * CELLS
GRID_MID = bytes([MID]) * CELLS
GRID_SPLIT = (bytes([DARK]) * (COLS // 2)
              + bytes([BRIGHT]) * (COLS // 2)) * ROWS   # 左暗右亮


def grid_of(bright_cols=(), bright_rows=(), base=DARK):
    """全 base 底、指定列/行置亮的 60×30 行主序网格。"""
    g = bytearray(bytes([base]) * CELLS)
    for cy in bright_rows:
        g[cy * COLS:(cy + 1) * COLS] = bytes([BRIGHT]) * COLS
    for cx in bright_cols:
        for cy in range(ROWS):
            g[cy * COLS + cx] = BRIGHT
    return bytes(g)


# ------------------------------------------------------------------ 模型
class ColorizeModelTest(unittest.TestCase):
    """InkWave.colorize: 首取/迟滞/指数平滑/越界夹边/飞墨(纯逻辑)。"""

    def test_first_color_immediate_and_reset(self):
        w = InkWave()
        w.begin(0.0)
        w.colorize(GRID_DARK, 1.0)                 # 暗底: 首取立即白
        for p in w.particles:
            self.assertIsNotNone(p.shade)
            self.assertGreaterEqual(p.shade, 0.999)
        w.colorize(None)                           # 重置: 全部回 None
        for p in w.particles:
            self.assertIsNone(p.shade)
        w.colorize(GRID_BRIGHT, 1.1)               # 亮底: 首取立即黑
        for p in w.particles:
            self.assertLessEqual(p.shade, 0.001)

    def test_first_color_midpoint_124(self):
        w = InkWave()
        w.begin(0.0)
        w.colorize(bytes([120]) * CELLS, 1.0)      # <124: 白
        self.assertGreaterEqual(w.particles[0].shade, 0.999)
        w.colorize(None)
        w.colorize(bytes([128]) * CELLS, 1.0)      # >=124: 黑
        self.assertLessEqual(w.particles[0].shade, 0.001)

    def _run(self, w, grid, steps, t):
        """帧进 + 取色 steps 拍(帧钟递增), 返回 (新 t, 主带首粒 shade)。"""
        for _ in range(steps):
            t += STEP
            w.frame(t, 0.6, 0.35, 0.0)
            w.colorize(grid, t)
        return t, w.particles[0].shade

    def _tint_run(self, w, grid, steps, t):
        """只取色 steps 拍(不动粒子位置, 钉位粒子用), 返回新 t。"""
        for _ in range(steps):
            t += STEP
            w.colorize(grid, t)
        return t

    def test_shared_target_after_crossing_and_uniform_gray(self):
        w = InkWave()
        w.begin(0.0)
        self.assertEqual(len(w.particles), 3101)
        a, b = w.particles[:2]
        a.x, b.x = 90, 330
        a.y = b.y = 75
        w.colorize(GRID_SPLIT, 0)
        self.assertEqual((a.shade_target, b.shade_target), (1, 0))
        b.x = a.x
        t = self._tint_run(w, GRID_SPLIT, 10, 0)
        self.assertGreater(b.shade, .999)
        b.x = 330
        self._tint_run(w, GRID_MID, 10, t)
        self.assertEqual(a.shade_target, b.shade_target)

    def test_isolated_noise_and_real_strip(self):
        w = InkWave()
        w.begin(0)
        p = w.particles[0]
        p.x, p.y = 213, 77
        for base, noise, target in ((GRID_DARK, BRIGHT, 1), (GRID_BRIGHT, DARK, 0)):
            grid = bytearray(base)
            grid[15 * COLS + 30] = noise
            w.colorize(grid)
            self.assertEqual(p.shade_target, target)
            grid[30::COLS] = bytes([noise]) * 30
            w.colorize(grid)
            self.assertEqual(p.shade_target, 1 - target)

    def test_flip_eases_with_50ms_smoothing(self):
        # 翻色速率 60/s: 首帧(1/60s)完成 1-exp(-1), 三帧(50ms)完成 95%
        # (余 exp(-3)) —— "50ms" 即 95% 完成时间。白 -> 黑 与 黑 -> 白
        # 双向同律, 逐帧单调; 瞬跳与"50ms 去抖后跳变"都被拒绝。
        w = InkWave()
        w.begin(0.0)
        t, shade = self._run(w, GRID_DARK, 1, 0.0)
        self.assertGreaterEqual(shade, 0.999)      # 首取白
        seq = []
        for _ in range(30):                        # 翻向亮底黑墨
            t, shade = self._run(w, GRID_BRIGHT, 1, t)
            seq.append(shade)
        self.assertAlmostEqual(seq[0], math.exp(-1.0), places=4,
                                msg=f"白->黑首帧应余 exp(-1)≈0.368, "
                                    f"实为 {seq[0]:.6f}")
        self.assertAlmostEqual(seq[2], math.exp(-3.0), places=4,
                                msg=f"白->黑三帧应余 exp(-3)≈0.050 "
                                    f"(50ms 完成 95%), 实为 {seq[2]:.6f}")
        for a, b in zip(seq, seq[1:]):
            self.assertLess(b, a)                  # 单调逼近无回摆
        self.assertLess(seq[-1], 1e-6)             # 30 帧后近零
        back = []                                  # 黑 -> 白 反向同律
        for _ in range(30):
            t, shade = self._run(w, GRID_DARK, 1, t)
            back.append(shade)
        self.assertAlmostEqual(back[0], 1.0 - math.exp(-1.0), places=4,
                                msg=f"黑->白首帧应完成 1-exp(-1)≈0.632, "
                                    f"实为 {back[0]:.6f}")
        self.assertAlmostEqual(back[2], 1.0 - math.exp(-3.0), places=4,
                                msg=f"黑->白三帧应完成 1-exp(-3)≈0.950, "
                                    f"实为 {back[2]:.6f}")
        self.assertGreater(back[-1], 1.0 - 1e-6)

    def test_deadband_sticky_and_threshold_edges(self):
        # 105..143(含两端)迟滞带双向粘滞; 104/144 越阈翻色。
        w = InkWave()
        w.begin(0.0)
        t, shade = self._run(w, GRID_BRIGHT, 24, 0.0)
        self.assertLessEqual(shade, 0.001)         # 先收敛黑
        for v in (105, 124, 143):                  # 带内维持黑
            t, shade = self._run(w, bytes([v]) * CELLS, 12, t)
            self.assertLessEqual(shade, 0.02, "带内 %d 应回维持黑" % v)
        t, shade = self._run(w, bytes([104]) * CELLS, 16, t)
        self.assertGreaterEqual(shade, 0.95)       # 暗阈下翻白
        for v in (105, 124, 143):                  # 带内维持白
            t, shade = self._run(w, bytes([v]) * CELLS, 12, t)
            self.assertGreaterEqual(shade, 0.95, "带内 %d 应回维持白" % v)
        t, shade = self._run(w, bytes([144]) * CELLS, 16, t)
        self.assertLessEqual(shade, 0.05)          # 亮阈上翻黑

    def test_out_of_bounds_clamps_to_edge_cells(self):
        # 越界夹边: 左/右/上/下出界分别夹列 0/59、行 0/29 取色。
        w = InkWave()
        w.begin(0.0)
        g = grid_of(bright_cols=(0, 59), bright_rows=(0, 29))
        w.particles[0].x, w.particles[0].y = -50.0, 75.0    # 左出界->列0(亮)
        w.particles[1].x, w.particles[1].y = 500.0, 75.0    # 右出界->列59(亮)
        w.particles[2].x, w.particles[2].y = 100.0, -30.0   # 上出界->行0(亮)
        w.particles[3].x, w.particles[3].y = 100.0, 300.0    # 下出界->行29(亮)
        w.particles[4].x, w.particles[4].y = 100.0, 75.0    # 界内对照(暗)
        w.colorize(g, 1.0)
        for i in range(4):
            self.assertIsNotNone(w.particles[i].shade)
            self.assertLessEqual(w.particles[i].shade, 0.001,
                                 "越界粒 %d 应夹边缘格取黑" % i)
        self.assertGreaterEqual(w.particles[4].shade, 0.999)

    def test_spray_colorized_in_flight_and_newborn(self):
        # 在飞飞墨逐滴取色; 新生滴不带旧色, 下次 colorize 立即定色。
        w = InkWave()
        w.begin(0.0)
        w._burst(1.0, 0.9)                        # 真实泼溅路径占位飞墨
        live = [s for s in w.spray if s.fade_span > 0.0]
        self.assertGreater(len(live), 0, "重音泼溅应产生在飞墨滴")
        w.colorize(GRID_DARK, 1.0)
        for s in live:
            self.assertIsNotNone(s.shade)
            self.assertGreaterEqual(s.shade, 0.999)
        w._burst(1.05, 0.9)                        # 再泼: 新生滴不带旧色
        fresh = [s for s in w.spray
                 if s.fade_span > 0.0 and s.shade is None]
        self.assertGreater(len(fresh), 0, "新生飞墨滴应待下次取色")
        w.colorize(GRID_DARK, 1.1)
        for s in fresh:
            self.assertIsNotNone(s.shade)
            self.assertGreaterEqual(s.shade, 0.999)

    def test_spray_out_of_bounds_clamps_to_bottom_row(self):
        w = InkWave()
        w.begin(0.0)
        g = grid_of(bright_rows=(29,))             # 底行亮, 其余暗
        a = w.spray[0]
        a.fade_span, a.x, a.y = 0.45, 210.0, 100.0     # 界内暗行->白
        b = w.spray[1]
        b.fade_span, b.x, b.y = 0.45, 210.0, 400.0     # 下出界->夹行29(亮)->黑
        w.colorize(g, 1.0)
        self.assertGreaterEqual(a.shade, 0.999)
        self.assertLessEqual(b.shade, 0.001)

    def test_grid_length_contract(self):
        w = InkWave()
        w.begin(0.0)
        w._burst(1.0, 0.9)
        w.colorize(GRID_BRIGHT, 1.0)
        for bad in (CELLS - 1, CELLS + 1, 0):
            with self.assertRaises(ValueError):
                w.colorize(bytes(bad), 1.1)
        w.colorize(None)
        for p in w.particles:
            self.assertIsNone(p.shade)
        for s in w.spray:                          # 在飞滴一并重置
            self.assertIsNone(s.shade)


# ------------------------------------------------------------------ HUD
@unittest.skipIf(ink_hud._cairo is None, "需要 Cairo")
class HudAutoInkTest(unittest.TestCase):
    """InkHud auto 主题: 分屏反色像素/平滑渐变/迟滞/手动覆盖/过期结果。"""

    LEFT = (90, 190)                   # 左半采样列域(暗底->白墨)
    RIGHT = (230, 330)                 # 右半采样列域(亮底->黑墨)

    def setUp(self):
        self.hud = InkHud(get_level=lambda: 0.7, show_window=False)
        self.hud.recording()
        self.t = 0.05
        self.drive(40)                            # ~0.67s 成形

    def drive(self, frames):
        surf = None
        for _ in range(frames):
            self.t += STEP
            surf = self.hud.render_to_surface(W, H, self.t)
        return surf

    @staticmethod
    def ink_stats(surf, x0, x1):
        """列域 [x0,x1) 内可见像素(A>30)数与反预乘平均 R(BGRA 小端)。"""
        data = bytes(surf.get_data())
        stride = surf.get_stride()
        n = total = 0
        for y in range(surf.get_height()):
            base = y * stride + 4 * x0 + 3
            for x in range(x1 - x0):
                a = data[base + 4 * x]
                if a > 30:
                    n += 1
                    total += data[base + 4 * x - 1] * 255 // a
        return n, (total / n if n else -1.0)

    def sides(self, surf):
        nl, rl = self.ink_stats(surf, *self.LEFT)
        nr, rr = self.ink_stats(surf, *self.RIGHT)
        return (nl, rl), (nr, rr)

    def auto_on(self):
        self.hud.set_theme("auto")
        return self.hud._sample_id

    def test_split_screen_inversion_gradient_and_hysteresis(self):
        hud = self.hud
        token = self.auto_on()
        self.assertEqual(hud.ink_mode, "auto")
        self.assertEqual(hud.theme, "dark")       # auto 不立即改全局色
        self.assertIs(hud._apply_background(token, GRID_SPLIT), False)
        surf = self.drive(24)                     # ~0.4s 定色
        (nl, rl), (nr, rr) = self.sides(surf)
        self.assertGreater(nl, 300)
        self.assertGreater(nr, 300)
        self.assertGreater(rl, 200, "左半暗底应反色为白墨")
        self.assertLess(rr, 60, "右半亮底应反色为黑墨")
        # 渐变中间态: 全亮格翻转左半, 恰一帧后 9 档灰度落 exp(-1)≈37%
        # 对应档(均 R 96±12), 既非瞬跳到黑也非原地不动。
        hud._apply_background(token, GRID_BRIGHT)
        surf = self.drive(1)
        _, rl_mid = self.ink_stats(surf, *self.LEFT)
        self.assertTrue(84 < rl_mid < 108,
                        f"翻色首帧 9 档灰度均 R 应为 96±12, "
                        f"实为 {rl_mid:.0f}")
        surf = self.drive(24)                     # 收敛: 左半也转黑
        (nl, rl), (nr, rr) = self.sides(surf)
        self.assertLess(rl, 60)
        self.assertLess(rr, 60)
        # 迟滞带端到端: 中点格不动已定色(黑)。
        hud._apply_background(token, GRID_MID)
        surf = self.drive(12)
        _, rl = self.ink_stats(surf, *self.LEFT)
        _, rr = self.ink_stats(surf, *self.RIGHT)
        self.assertLess(rl, 60, "带内应维持黑墨")
        self.assertLess(rr, 60)
        hud._apply_background(token, GRID_DARK)   # 翻回全暗: 双白
        surf = self.drive(24)
        _, rl = self.ink_stats(surf, *self.LEFT)
        _, rr = self.ink_stats(surf, *self.RIGHT)
        self.assertGreater(rl, 200)
        self.assertGreater(rr, 200)
        hud._apply_background(token, GRID_MID)   # 带内维持白
        surf = self.drive(12)
        _, rl = self.ink_stats(surf, *self.LEFT)
        _, rr = self.ink_stats(surf, *self.RIGHT)
        self.assertGreater(rl, 200, "带内应维持白墨")
        self.assertGreater(rr, 200)

    def test_manual_override_beats_background(self):
        hud = self.hud
        token = self.auto_on()
        hud._apply_background(token, GRID_SPLIT)
        self.drive(24)
        hud.set_theme("light")                   # 手动覆盖: 全黑
        self.assertEqual(hud.ink_mode, "light")
        self.assertEqual(hud.theme, "light")
        surf = self.drive(12)
        (_, rl), (_, rr) = self.sides(surf)
        self.assertLess(rl, 60, "手动 light 应全画布黑墨")
        self.assertLess(rr, 60)
        hud._apply_background(hud._sample_id, GRID_DARK)   # 手动模式忽略背景
        surf = self.drive(24)
        (_, rl), (_, rr) = self.sides(surf)
        self.assertLess(rl, 60)
        self.assertLess(rr, 60)
        hud.set_theme("dark")                    # 手动 dark: 全白
        surf = self.drive(12)
        (_, rl), (_, rr) = self.sides(surf)
        self.assertGreater(rl, 200)
        self.assertGreater(rr, 200)

    def test_stale_token_result_ignored(self):
        hud = self.hud
        token = self.auto_on()
        hud._apply_background(token, GRID_DARK)
        surf = self.drive(24)
        (_, rl), _ = self.sides(surf)
        self.assertGreater(rl, 200)               # 全白
        hud.set_theme("auto")                    # 重臂: token 递增仍 auto
        self.assertGreater(hud._sample_id, token)
        hud._apply_background(token, GRID_BRIGHT)         # 过期结果: 忽略
        surf = self.drive(24)
        (_, rl), _ = self.sides(surf)
        self.assertGreater(rl, 200, "过期 token 的采样结果不得生效")
        hud._apply_background(hud._sample_id, GRID_BRIGHT)
        surf = self.drive(24)
        (_, rl), _ = self.sides(surf)
        self.assertLess(rl, 60)                   # 现行 token: 生效翻黑

    def test_failed_sample_none_keeps_ink(self):
        hud = self.hud
        token = self.auto_on()
        hud._apply_background(token, GRID_DARK)
        self.drive(24)
        hud._pending = True
        self.assertIs(hud._apply_background(token, None), False)
        self.assertFalse(hud._pending)           # GLib idle 停表 + 清旗
        surf = self.drive(12)
        (_, rl), _ = self.sides(surf)
        self.assertGreater(rl, 200, "采样失败(None)不得改动已定墨色")
        sid, mode = hud._sample_id, hud.ink_mode
        hud.set_theme("blue")                    # 非法主题串: 无操作
        self.assertEqual(hud._sample_id, sid)
        self.assertEqual(hud.ink_mode, mode)


if __name__ == "__main__":
    unittest.main()
