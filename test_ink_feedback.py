"""InkHud X11 自采墨迹遮挡合并验收测试(本文件即验收规范)。

场景: 无合成器 X11 下 ink_background.sample_grid 从根窗读浮窗底下
矩形, 浮窗自身墨迹也一并入镜 —— 被墨盖住的格读出的是墨色而非底色:
白墨(暗底)被读成亮底 -> 该处墨翻黑, 黑墨(亮底)被读成暗底 -> 翻白,
墨色随自己的倒影翻来覆去(反色反馈); 门下薄墨与自采中值还会在纯灰
底上留下残错格(实测纯灰 100/155 与 120/130 均有残余)。修复契约
(ink_hud):

merge_background(sample, old, occ) —— 纯函数, 60×30 行主序亮度格:
    * occ=None(无入册墨面): 原样采用 sample(同旧行为, 预览/离屏兼容);
    * 近纯底: 未遮挡格 >= 60 且值域 <= 20(高度一致, 纯色/均匀底) ->
      全格统一为未遮挡中值 —— 遮挡格与门下薄墨残噪一并取纯值, 均匀
      换底即时全格跟上, 残错归零;
    * 非纯底(值域宽, 分屏/花底不统一以保护分屏): 未遮挡格照常采用
      sample; 遮挡格 old 非 None 沿用 old 旧底色, old=None(首采/弃格
      重置后再采)取本列未遮挡格均值, 全列遮挡退全格中值;
    * 全格遮挡: 有 old 整格沿用, 无 old 原样采用;
    * 长度不符抛 ValueError(old 只要给出即校验); 不改入参, 返回新建
      bytes。

InkHud._ink_occlusion() —— 最近入册墨面(_note_drawn_surface; 由
_composite 每帧盖印后调用, 离屏 render_to_surface/内嵌预览不入册)
按与 sample_grid 同位的 6 探针(格内横向 1/4、2/4、3/4, 纵向 1/3、
2/3; 画布格 7×5 逻辑像素)量 alpha, 任一探针墨 alpha>=16 即该格遮挡;
无入册/几何异常/读不出像素返回 None。

InkHud._apply_background(token, 采样) 在 auto 下走上述合并(遮挡格取
自调用一刻的最近墨面); 兜底主题按合并后均值判; 隐藏(_hide_gtk)连格
带墨面入册一并重置, 手动墨色/拖动弃格后再采即首采。

测试全部改用确定性墨面(band_stamp 盖出的已知矩形墨带: 画布行 12..17
× 列 8..51)推演遮挡与自采, 不依赖波形的随机落墨, 也不假设任何行无
墨; x11_view() 把墨面逐探针 source-over 合成到指定灰底(int 均匀底
或 (左, 右) 分屏底), 按 sample_grid 同式中值降样 60×30 —— 污染值是
真实算出来的。纯灰底 100/155/120/130 的自采(白/黑墨带)合并后整格
等于真底, 残错 0。不需要显示器/麦克风/网络/GTK 窗口: InkHud 全部
show_window=False 纯离屏构造; cairo 缺失时像素类检查整类跳过, 纯
函数类照常运行。
"""
import unittest

import ink_hud
from ink_hud import InkHud, merge_background

STEP = 1.0 / 60.0                    # 60fps 帧距
W, H = 420, 150                      # 离屏画布(与逻辑画布 1:1)
COLS, ROWS = 60, 30                  # 亮度/遮挡网格
CELLS = COLS * ROWS
DARK, BRIGHT = 30, 225               # 底色档: 暗灰 / 亮灰(纯灰即亮度值)
GRAYS = (100, 155, 120, 130)         # 验收灰档: 暗侧 / 亮侧 / 迟滞带内

BAND_ROWS = range(12, 18)            # 确定性墨带覆盖行
BAND_COLS = range(8, 52)             # 确定性墨带覆盖列


def occ_grid(cols=(), rows=(), cells=()):
    """遮挡格: 整行 rows、整列 cols、散点 cells((row, col))置 1。"""
    g = bytearray(CELLS)
    for r in rows:
        g[r * COLS:(r + 1) * COLS] = bytes([1]) * COLS
    for c in cols:
        for r in range(ROWS):
            g[r * COLS + c] = 1
    for r, c in cells:
        g[r * COLS + c] = 1
    return bytes(g)


def split_grid():
    """左暗右亮分屏底。"""
    return (bytes([DARK]) * (COLS // 2)
            + bytes([BRIGHT]) * (COLS // 2)) * ROWS


def uniform(v):
    """均匀底。"""
    return bytes([v]) * CELLS


def stamp_rect(w, h, x, y, sw, sh, alpha, rgb=(1.0, 1.0, 1.0)):
    """w×h 透明表面上盖一块矩形墨(cairo 整数矩形 + 关抗锯齿, 像素确定)。"""
    surf = ink_hud._cairo.ImageSurface(
        ink_hud._cairo.FORMAT_ARGB32, w, h)
    cc = ink_hud._cairo.Context(surf)
    try:
        cc.set_antialias(ink_hud._cairo.ANTIALIAS_NONE)
    except Exception:
        pass
    cc.set_source_rgba(rgb[0], rgb[1], rgb[2], alpha)
    cc.rectangle(x, y, sw, sh)
    cc.fill()
    return surf


def band_stamp(alpha=1.0, rgb=(1.0, 1.0, 1.0)):
    """确定性墨带: 画布行 12..17 × 列 8..51, 即 x[56,364) × y[60,90)。

    带内格 6 探针全落带内、带外格探针全落带外 —— 遮挡格集合恰为
    BAND_ROWS × BAND_COLS, 与波形随机落墨无关, 也不假设任何行无墨。
    """
    x0, x1 = 7 * BAND_COLS.start, 7 * BAND_COLS.stop
    y0, y1 = 5 * BAND_ROWS.start, 5 * BAND_ROWS.stop
    return stamp_rect(W, H, x0, y0, x1 - x0, y1 - y0, alpha, rgb)


def band_cells():
    """墨带遮挡格下标集合。"""
    return {r * COLS + c for r in BAND_ROWS for c in BAND_COLS}


# ------------------------------------------------------------------ 纯函数
class MergeBackgroundTest(unittest.TestCase):
    """merge_background: 近纯底统一/沿用旧底/首采列估计/退化/契约。"""

    def test_occ_none_adopts_sample_verbatim(self):
        # 无入册墨面: 原样采用(旧行为, 预览/离屏链路不受影响); occ 全空
        # 时不改样(分屏照常逐格)。
        self.assertEqual(merge_background(split_grid(), None, None),
                         split_grid())
        self.assertEqual(merge_background(split_grid(), uniform(DARK),
                                          bytes(CELLS)), split_grid())
        self.assertEqual(merge_background(uniform(200), uniform(DARK), None),
                         uniform(200))

    def test_near_pure_unifies_whole_grid_with_pollution(self):
        # 近纯底: 未遮挡高度一致 -> 全格统一为中值, 遮挡污染格(255)与
        # 门下薄墨残噪格(108)一并取纯值; 有旧格也统一(均匀换底即时全
        # 格跟上), 复采稳态保持。
        occ = occ_grid(rows=BAND_ROWS)
        sample = bytearray(uniform(100))
        for i in range(CELLS):
            if occ[i]:
                sample[i] = 255             # 自墨污染
            elif i % 7 == 0:
                sample[i] = 108             # 门下薄墨/自采残噪
        sample = bytes(sample)
        merged = merge_background(sample, uniform(DARK), occ)
        self.assertEqual(merged, uniform(100))
        self.assertEqual(merge_background(sample, merged, occ),
                         uniform(100))

    def test_first_sample_column_estimate_beats_pollution(self):
        # 首采分屏: 波带整行被自墨污染成 255, 列内未遮挡均值按列还原
        # 左暗右亮 —— 分屏判色不被倒影冲垮。
        occ = occ_grid(rows=BAND_ROWS)
        polluted = bytearray(split_grid())
        for i in range(CELLS):
            if occ[i]:
                polluted[i] = 255
        self.assertEqual(merge_background(bytes(polluted), None, occ),
                         split_grid(),
                         "首采遮挡格应取列内未遮挡均值(左暗/右亮)")

    def test_split_carry_old_not_unified(self):
        # 分屏复采: 值域宽不统一(保护分屏), 未遮挡照常采用、遮挡沿用
        # 旧底 —— 全程整格等于分屏真底。
        occ = occ_grid(rows=BAND_ROWS)
        polluted = bytearray(split_grid())
        for i in range(CELLS):
            if occ[i]:
                polluted[i] = 255
        old = split_grid()
        self.assertEqual(merge_background(bytes(polluted), old, occ),
                         split_grid(), "分屏不得被近纯底统一冲平")

    def test_pure_min_guard_keeps_per_column(self):
        # 未遮挡不足 60 格: 不统一, 走逐格 —— 列内有未遮挡取列均值,
        # 全列遮挡退全格中值。
        occ = occ_grid(rows=range(3, 30), cols=range(10, 60))
        sample = bytearray(uniform(180))
        for r in range(3):
            for c in range(10):              # 行 0..2 × 列 0..9 共 30 格
                sample[r * COLS + c] = 100 + c
        for i in range(CELLS):
            if occ[i]:
                sample[i] = 255
        merged = merge_background(bytes(sample), None, occ)
        clean = sorted(sample[i] for i in range(CELLS) if not occ[i])
        mid = clean[len(clean) // 2]
        for r in range(ROWS):
            for c in range(COLS):
                if occ[r * COLS + c]:
                    if c < 10:
                        col = [sample[rr * COLS + c] for rr in range(3)]
                        self.assertEqual(merged[r * COLS + c],
                                         (sum(col) + 1) // 3,
                                         "列内未遮挡取列均值")
                    else:
                        self.assertEqual(merged[r * COLS + c], mid,
                                         "全列遮挡退全格中值")

    def test_all_occluded_degenerate(self):
        # 全格遮挡: 近纯底无从判定 —— 有旧格整格沿用, 无旧格原样采用。
        occ = bytes([1]) * CELLS
        self.assertEqual(merge_background(uniform(180), None, occ),
                         uniform(180))
        self.assertEqual(merge_background(uniform(180), split_grid(), occ),
                         split_grid())

    def test_length_contract_and_no_mutation(self):
        for bad in (CELLS - 1, CELLS + 1, 0):
            with self.assertRaises(ValueError):
                merge_background(bytes(bad), None, None)
            with self.assertRaises(ValueError):
                merge_background(uniform(DARK), bytes(bad),
                                 occ_grid(rows=(12,)))
            with self.assertRaises(ValueError):
                merge_background(uniform(DARK), None, bytes(bad))
        # old 只要给出即校验(即使未遮挡高度一致会走统一也先报长度)。
        with self.assertRaises(ValueError):
            merge_background(uniform(100), bytes(CELLS - 1),
                             occ_grid(rows=BAND_ROWS))
        occ = bytearray(occ_grid(rows=BAND_ROWS))
        sample = bytearray(uniform(100))
        old = bytearray(split_grid())
        merged = merge_background(sample, old, occ)
        self.assertIsInstance(merged, bytes)
        self.assertEqual(bytes(sample), uniform(100))
        self.assertEqual(bytes(old), split_grid())
        self.assertEqual(bytes(occ), occ_grid(rows=BAND_ROWS))


# ------------------------------------------------------------------ 遮挡格
@unittest.skipIf(ink_hud._cairo is None, "需要 Cairo")
class OcclusionGridTest(unittest.TestCase):
    """_ink_occlusion: 探针几何/门槛/缩放映射/确定性墨带(读表面 alpha)。"""

    @staticmethod
    def cell(row, col):
        return row * COLS + col

    @staticmethod
    def noted_occ(surf, ox=0.0, oy=0.0, scale=1.0):
        hud = InkHud(show_window=False)
        hud._note_drawn_surface(surf, ox, oy, scale)
        return hud._ink_occlusion()

    def test_no_surface_noted_returns_none(self):
        self.assertIsNone(InkHud(show_window=False)._ink_occlusion())

    def test_probe_geometry_marks_exactly_one_cell(self):
        # 画布格(行7,列10) = x[70,77)×y[35,40): 整格盖墨只遮挡它自己
        # (6 探针同位落格内, 邻格探针全落格外)。
        occ = self.noted_occ(
            stamp_rect(W, H, 70.0, 35.0, 7.0, 5.0, 1.0))
        self.assertEqual([i for i, v in enumerate(occ) if v],
                         [self.cell(7, 10)])

    def test_alpha_threshold_band(self):
        # 门 16: 门下薄墨不算遮挡, 过门即遮挡。
        for alpha, want in ((0.02, 0), (15 / 255, 0),
                            (17 / 255, 1), (0.5, 1)):
            occ = self.noted_occ(
                stamp_rect(W, H, 70.0, 35.0, 7.0, 5.0, alpha))
            self.assertEqual(occ[self.cell(7, 10)], want,
                             "alpha=%r 应遮挡=%d" % (alpha, want))

    def test_scaled_window_geometry_maps_same_canvas_cell(self):
        # 窗口几何(252×90, 画布×0.6): 画布格(7,10)的设备矩形
        # (42,21,4.2,3.0) 盖墨, 遮挡仍落在同一画布格。
        surf = stamp_rect(252, 90, 42.0, 21.0, 4.2, 3.0, 1.0)
        occ = self.noted_occ(surf, 0.0, 0.0, 252.0 / 420.0)
        self.assertEqual([i for i, v in enumerate(occ) if v],
                         [self.cell(7, 10)])

    def test_deterministic_band_occlusion_set(self):
        # 确定性墨带恰好遮挡 行12..17×列8..51, 一格不多一格不少。
        occ = self.noted_occ(band_stamp())
        self.assertEqual({i for i, v in enumerate(occ) if v}, band_cells())

    def test_real_wave_noted_has_occlusion(self):
        # 真实波形入册后应有遮挡格(只断言存在, 不假设遮挡落点, 也不
        # 假设任何远端行无墨)。
        hud = InkHud(get_level=lambda: 0.7, show_window=False)
        hud.recording()
        t = 0.05
        surf = None
        for _ in range(60):                     # ~1s 成形
            t += STEP
            surf = hud.render_to_surface(W, H, t)
        hud._note_drawn_surface(surf, 0.0, 0.0, 1.0)
        self.assertTrue(any(hud._ink_occlusion()),
                        "成形波面入册后应有遮挡格")


# ------------------------------------------------------------------ HUD 端到端
@unittest.skipIf(ink_hud._cairo is None, "需要 Cairo")
class HudFeedbackTest(unittest.TestCase):
    """InkHud auto 自采反馈: 残错归零/分屏保护/换底/重置/墨色(确定性)。"""

    def setUp(self):
        self.hud = InkHud(get_level=lambda: 0.7, show_window=False)
        self.hud.recording()
        self.t = 0.05
        self.drive(40)                  # 波形成形(无格不入色, 与随机性无关)

    def drive(self, frames):
        for _ in range(frames):
            self.t += STEP
            self.hud.render_to_surface(W, H, self.t)

    def note(self, surf):
        # 同 _composite 的入册(离屏渲染不入册: 无 X11 自采即无需合并;
        # 420×150 与画布 1:1, 故 ox=oy=0, scale=1)。
        self.hud._note_drawn_surface(surf, 0.0, 0.0, 1.0)

    @staticmethod
    def x11_view(surf, bg):
        """模拟 X11 根窗自采: 墨面(420×150, 画布 1:1)逐探针 source-over
        合成到灰底 bg(int 均匀底, 或 (左, 右) 分屏底), 按 sample_grid
        同位 6 探针中值降样 60×30。"""
        data = bytes(surf.get_data())
        stride = surf.get_stride()
        w, h = surf.get_width(), surf.get_height()
        if (w, h) != (W, H):
            raise ValueError("x11_view 须为 420×150 画布 1:1 墨面")
        grid = bytearray(CELLS)
        for row in range(ROWS):
            for col in range(COLS):
                bgv = bg[col >= COLS // 2] if isinstance(bg, tuple) else bg
                probes = []
                for m in (1, 2):
                    base = ((3 * row + m) * h // 90) * stride
                    for k in (1, 2, 3):
                        i = base + 4 * ((4 * col + k) * w // 240)
                        a = data[i + 3]
                        cover = bgv * (255.0 - a) / 255.0
                        r = data[i + 2] + cover
                        g = data[i + 1] + cover
                        b = data[i] + cover
                        probes.append(int((54.0 * r + 183.0 * g
                                           + 19.0 * b) / 256.0))
                probes.sort()
                grid[row * COLS + col] = (probes[2] + probes[3]) >> 1
        return bytes(grid)

    def apply(self, surf, bg):
        """入册确定性墨面 + 模拟自采 + 回投合并, 返回合并格。"""
        self.note(surf)
        self.assertIs(self.hud._apply_background(
            self.hud._sample_id, self.x11_view(surf, bg)), False)
        return self.hud._grid

    def test_no_noted_surface_adopts_sample_verbatim(self):
        # 未入册墨面(首帧/预览链路): 无从遮挡, 原样采用(旧行为不变)。
        hud = self.hud
        hud.set_theme("auto")
        self.assertIs(hud._apply_background(hud._sample_id, uniform(77)),
                      False)
        self.assertEqual(hud._grid, uniform(77))
        self.assertEqual(hud.theme, "dark")     # 77<105: 兜底判暗

    def test_uniform_gray_self_capture_zero_residual(self):
        # 纯灰底(暗侧100/亮侧155/迟滞带120/130)上自采(白/黑墨带污染),
        # 近纯底统一后整格等于真底 —— 残错 0; 复采稳态不变。
        hud = self.hud
        hud.set_theme("auto")
        white = band_stamp()                     # 白墨带
        black = band_stamp(rgb=(6 / 255.0,) * 3)  # 黑墨带
        sample = self.x11_view(white, 100)
        self.assertEqual(max(sample), 255,
                         "场景前提: 墨带格自采被污染成墨色")
        self.assertEqual(min(sample), 100, "场景前提: 带外格自采为真底")
        for bg in GRAYS:
            for surf in (white, black):
                self.assertEqual(self.apply(surf, bg), uniform(bg),
                                 "纯灰底 %d 自采合并后须整格等于真底"
                                 % bg)
                self.assertEqual(self.apply(surf, bg), uniform(bg),
                                 "复采稳态须保持")
        self.assertEqual(hud.theme, "light")     # 155 后兜底判亮并维持

    def test_below_gate_thin_ink_absorbed_by_pure_unify(self):
        # 门下薄墨(探针 alpha 12<16, 不算遮挡)在纯底上只造成 <=6 的自
        # 采残噪, 近纯底统一一并吸收 —— 残错仍为 0。
        hud = self.hud
        hud.set_theme("auto")
        thin = band_stamp(alpha=12 / 255.0)
        for bg in (120, 130):
            self.assertEqual(self.apply(thin, bg), uniform(bg),
                             "门下薄墨残噪须被近纯底统一吸收")

    def test_split_bg_first_sample_carry_and_uniform_change(self):
        # 分屏底不统一(保护分屏): 首采遮挡格按列估计还原分屏; 复采遮
        # 挡格沿用旧底, 未遮挡照常 —— 全程整格等于分屏真底; 再换均匀
        # 亮底时近纯底统一, 墨下即时跟上。
        hud = self.hud
        hud.set_theme("auto")
        white = band_stamp()
        self.assertEqual(self.apply(white, (DARK, BRIGHT)), split_grid(),
                         "首采列估计须还原分屏")
        self.assertEqual(self.apply(white, (DARK, BRIGHT)), split_grid(),
                         "复采遮挡格须沿用旧底")
        self.assertEqual(self.apply(white, BRIGHT), uniform(BRIGHT),
                         "均匀换底须全格即时跟上(含墨下)")

    def test_hide_and_manual_reset_resample_as_first(self):
        # 重置: 成功淡出隐藏连格带墨面入册一并弃; 手动墨色弃格。再采
        # 均按首采合并, 不复活旧格。
        hud = self.hud
        hud.set_theme("auto")
        white = band_stamp()
        self.apply(white, BRIGHT)                # 旧格: 全亮
        hud.success()
        self.drive(90)                           # ~1.5s 淡出+收尾
        self.assertEqual(hud.phase, "hidden")
        self.assertIsNone(hud._grid, "隐藏即弃格(重置)")
        self.assertIsNone(hud._ink_surf, "隐藏连带弃墨面入册(重置)")
        hud.recording()                          # 重录: 再采为首采
        self.assertEqual(self.apply(white, DARK), uniform(DARK),
                         "重置后再采须按首采(近纯底统一), 不复活旧亮格")
        hud.set_theme("light")                   # 手动墨色弃格
        self.assertIsNone(hud._grid)
        hud.set_theme("auto")
        self.assertEqual(self.apply(white, DARK), uniform(DARK),
                         "手动弃格后再采仍为首采")

    def test_ink_color_follows_merged_grid(self):
        # 反色症状端到端: 纯灰暗底自采(白墨带污染)合并后整格判暗 ->
        # 全体白墨; 均匀换亮底即时全格跟上 -> 全体黑墨; 分屏底两侧
        # 各自黑白(远离分界取样, 与波形随机落墨无关)。
        hud = self.hud
        hud.set_theme("auto")
        white = band_stamp()
        self.apply(white, 100)                   # 暗侧灰: 整格判暗
        self.drive(24)
        for p in hud._wave.particles:
            self.assertIsNotNone(p.shade)
            self.assertGreaterEqual(p.shade, 0.99, "暗底须全体白墨")
        self.apply(white, 155)                   # 均匀换亮底: 全格跟上
        self.drive(24)
        for p in hud._wave.particles:
            self.assertLessEqual(p.shade, 0.01, "亮底须全体黑墨")
        self.apply(white, (DARK, BRIGHT))        # 分屏: 两侧各自判色
        self.drive(24)
        # 移动中的粒子可在画布两端回绕；先验证当帧目标，再固定位置验渐变。
        for p in hud._wave.particles:
            self.assertEqual(p.shade_target, int(p.x < W / 2))
        for _ in range(6):
            self.t += STEP
            hud._wave.colorize(hud._grid, self.t)
        for p in hud._wave.particles:
            if p.x < 140:
                self.assertGreaterEqual(p.shade, 0.99, "分屏左暗须白墨")
            elif p.x > 280:
                self.assertLessEqual(p.shade, 0.01, "分屏右亮须黑墨")


if __name__ == "__main__":
    unittest.main()
