"""水墨粒子听写浮窗(GTK3 / Linux; 移植自 windows/VoiceHud.cs)。

水墨引擎 InkWave 独立维护于 ink_motion(视觉模型源自 windows/InkWave.cs):
420×150 画布缩放到 252×90 浮窗, 音节驱动局部峰谷与重音泼溅; 开口聚合、
停顿游离, 松手惯性散开, 成功后约 1.1 秒淡出 -> 隐藏,
粒子位置经弛豫插值恒连续。行为对齐 windows/README.md 第 16-17 行:
按住说话墨粒聚成波形, 声音强弱和音节间隔影响各处峰高;
松开后墨粒散开漂浮等待识别, 成功后淡出; 正常听写不显示秒数或文字。

InkHud 契约(全部在 GTK 主线程调用; 装饰性组件, 公开方法绝不外抛):
    hud = InkHud(get_level, position_store=None, show_window=True)
      get_level      Callable[[], float]: 每帧采样 0..1 原始峰值电平, 只过
                    噪声门(引擎自含动态, 不叠加显示增益; 异常按静默)
      position_store Callable: 无参调用返回 (x, y) 或 None(读);
                    传入 (x, y) 元组写入; 传入 None 表示恢复默认。
      show_window    False = 纯离屏模式(tools/ink_preview 与单元测试用,
                    绝不创建窗口, render_to_surface 照常工作)
    hud.recording()                # 墨粒聚成波形(重读落盘位置)
    hud.transcribing()             # 墨粒散开漂浮等待
    hud.success()                  # 淡出后隐藏(约 1.1s, 6s 兜底)
    hud.cancel() / hud.hide()      # 立即隐藏(幂等)
    hud.set_theme("auto"|"light"|"dark")  # auto 随底逐粒彩色, dark 白墨/light 黑墨
    hud.preview_window()           # 设置页用的自驱动合成音量预览控件(Gtk.Widget)
    hud.end_preview()              # 结束预览循环(设置页关闭时调用)
    hud.render_to_surface(w, h, t) # 离屏渲染一帧(单帧单次推进+盖印, ARGB32 透明)
    hud.phase                      # "hidden"/"recording"/"transcribing"/"fading"

窗口: Gtk POPUP + RGBA visual 透明背景(无合成器时使用对比色底),
不抢焦点, keep_above; 输入形状为墨迹区域(8px 粗粒度网格)加中心
2/3 宽×1/3 高保底拖动区(粒子间隙也可抓), 透明边缘自动完全穿透;
左键拖动移动窗口, 松手经
position_store 保存; 位置夹取到所在显示器工作区, 默认主屏工作区底部
居中(距底 18 逻辑像素)。帧驱动 GLib.timeout_add(16)(约 60fps), 隐藏
即停止计时器; 每拍只推进模型一次, 绘制路径只盖印不推进; 预览控件与
实录共用同一个 InkWave 实例。

节奏估计(RhythmTracker, 纯逻辑无 GTK): 门后原始电平过 0.12 门限计一次
音节起音, 起音间隔中值线性映射流速(0.15s -> 1.0, 0.65s -> 0.0, 区间
外维持原值); 起音强度驱动重音包络(指数释放), 供重音涌浪与飞墨泼溅。
预览不用它: 预览电平/节奏/重音为同源合成波(对齐 VoiceHud.cs 的
SamplePreview, 电平×0.27、每 3 秒于 2.18 秒后停顿)。

自动墨色(auto): 浮窗可见期间限频 10Hz 起后台线程, ink_background.
sample_grid 只读浮窗底下矩形并降样成 60×30 亮度 bytes(原始像素不出
该函数)。X11 的根窗采样可能把浮窗自身墨迹一并拍进: 被墨盖住
的格读出的是墨色而非底色, 直接采用墨色就会随自己的倒影翻来覆去
(白墨读成亮底翻黑/黑墨读成暗底翻白)。回投主线程先经 merge_background
按遮挡格合并再存为 _grid: 遮挡格取自最近绘制墨面(_composite 每帧经
_note_drawn_surface 入册)的 alpha 遮挡格 _ink_occlusion(与采样同位
6 探针, 任一探针墨 alpha>=16 即遮挡); 合并先判近纯底 —— 未遮挡格高
度一致(纯色/均匀底)时全格统一为未遮挡中值, 墨下与门下薄墨残噪一并
取纯值。分屏/花底按列判断，遮挡格优先参考同列一致的底色，否则
沿用旧背景(首采取本列未遮挡格均值)。重置(隐藏/手动墨色/拖动弃格)
后再采即首采; 无墨或无入册墨面则原样采用(预览与离屏 render_to_
surface 不入册, 行为同旧)。_tick 每拍先 frame 再按新落点
wave.colorize(grid, now) 逐粒定黑/白墨, 有格即 paint(..., local=True)
直接合成彩色表面; 仅在丢格那一拍清一次底色(此后无格帧不再逐帧清空),
手动墨色或隐藏即弃格回整幅单色, 拖动丢弃旧位置结果。内嵌预览在
auto 下改以黑白分屏模拟, 只读渲染, 不动真实浮窗。

依赖: 系统 PyGObject(Gtk/Gdk/GLib) + cairo(python3-gi-cairo / pycairo)
+ ink_motion(水墨引擎 InkWave); 无任何 pip 新增依赖; 缺 GTK 时自动退化
为纯离屏, 缺 cairo 时仅 render_to_surface 显式报错。
"""

from __future__ import annotations

import math
import sys
import time
import threading
import ink_background
from collections import deque

from ink_motion import InkWave

__all__ = ["InkHud", "InkWave", "RhythmTracker", "merge_background",
           "clamp_into_workarea", "bottom_center_pos", "resolve_position"]

# ------------------------------------------------------------------ GTK/cairo
_GTK_OK = True
try:
    import gi
    # 用户级安装可附带与系统 PyGObject 同版本的 Ubuntu Cairo 桥接模块。
    from pathlib import Path
    bridge = Path(__file__).resolve().parent / "vendor" / "gi"
    if bridge.is_dir():
        gi.__path__.append(str(bridge))
    gi.require_version("Gtk", "3.0")
    gi.require_version("Gdk", "3.0")
    from gi.repository import Gdk, GLib, Gtk
except Exception:                                     # 无 PyGObject: 纯离屏
    _GTK_OK = False
    Gdk = GLib = Gtk = None

try:
    import cairo as _cairo
except Exception:
    _cairo = None
    try:
        from gi.repository import cairo as _cairo     # gir1.2-cairo 兜底
    except Exception:
        _cairo = None

# ------------------------------------------------------------------ 几何常量
CANVAS_W = 420.0                       # 画布(96dpi 逻辑像素, 同 InkWave.cs)
CANVAS_H = 150.0
_HUD_W, _HUD_H = 252, 90
_TWO_PI = 2.0 * math.pi                # 预览合成电平用

# HUD 相位
_HIDDEN = "hidden"
_RECORDING = "recording"
_TRANSCRIBING = "transcribing"
_FADING_P = "fading"

_FRAME_MS = 16                         # 约 60fps
_BOTTOM_MARGIN = 18                    # 默认定位距工作区底部(逻辑像素)
_FADE_FALLBACK_SEC = 6.0               # 成功淡出兜底上限(防 Finished 卡死)
_LEVEL_GATE = 0.004                    # 电平噪声门 ≈ -48dBFS
_PREVIEW_LISTEN = 4.0                  # 预览循环节拍(秒)
_PREVIEW_THINK = 2.2
_PREVIEW_FADE_MAX = 5.0
_PREVIEW_REST = 0.9
_BG_SAMPLE_SEC = 0.10                 # auto 背景采样限频(异步, 上限 10Hz)
_BG_GRID_W, _BG_GRID_H = 60, 30       # 亮度格尺寸(同 ink_background/ink_motion)
_BG_GRID_CELLS = _BG_GRID_W * _BG_GRID_H
_OCC_ALPHA = 16                       # 探针墨迹遮挡阈值
_PURE_TOL = 20                        # 去掉离群值后的亮度范围上限
_PURE_MIN = 60                        # 近纯底最少未遮挡格数(不足不统一)

# 墨迹命中网格(输入形状的粗粒度来源)
_HIT_BLOCK = 8
_GRID_W = (int(CANVAS_W) + _HIT_BLOCK - 1) // _HIT_BLOCK
_GRID_H = (int(CANVAS_H) + _HIT_BLOCK - 1) // _HIT_BLOCK
_ZERO_GRID = bytes(_GRID_W * _GRID_H)


# ------------------------------------------------------------------ 纯函数
def _clamp01(v):
    if v != v or v < 0.0:               # NaN/负 -> 0
        return 0.0
    if v > 1.0:
        return 1.0
    return v


def _smooth(t):
    return t * t * (3.0 - 2.0 * t)


def clamp_into_workarea(x, y, w, h, workarea):
    """把 (x, y) 尺寸 (w, h) 的窗口夹取进工作区 (wx, wy, ww, wh) 内。"""
    wx, wy, ww, wh = workarea
    x = int(x)
    y = int(y)
    if w >= ww:
        x = wx
    else:
        lo, hi = wx, wx + ww - w
        x = lo if x < lo else (hi if x > hi else x)
    if h >= wh:
        y = wy
    else:
        lo, hi = wy, wy + wh - h
        y = lo if y < lo else (hi if y > hi else y)
    return (x, y)


def bottom_center_pos(workarea, w, h, margin=_BOTTOM_MARGIN):
    """工作区底部居中(距底 margin 逻辑像素), 再夹回工作区。"""
    wx, wy, ww, wh = workarea
    x = wx + (ww - int(w)) // 2
    y = wy + wh - int(h) - int(margin)
    return clamp_into_workarea(x, y, w, h, workarea)


def resolve_position(stored, w, h, workarea):
    """自定义位置优先(夹回工作区), None = 底部居中默认。"""
    if stored is None:
        return bottom_center_pos(workarea, w, h)
    return clamp_into_workarea(stored[0], stored[1], w, h, workarea)


def merge_background(sample, old, occ):
    """X11 自采墨迹遮挡合并(纯函数): 返回去自墨污染的 60×30 背景格。

    X11 下, 采样矩形里浮窗自身墨迹可能与底色一同入镜: 被墨盖
    住的格读出的是墨色而非底色, 直接采用会让墨色随自己的倒影翻来覆
    去(白墨被读成亮底 -> 翻黑, 黑墨被读成暗底 -> 翻白); 门下薄墨与自
    采中值还会在纯灰底上留下少量残错格。按遮挡格 occ(60×30 行主序,
    真值 = 最近绘制墨面该格有墨, 由 InkHud._ink_occlusion 以与
    ink_background.sample_grid 同位的 6 探针量 alpha 得出)合并, 近纯
    底优先:
        * 近纯底: 未遮挡格 >= _PURE_MIN 且去掉两端各 2.5% 后值域 <= _PURE_TOL(高度一
          致, 纯色/均匀底) -> 全格统一为未遮挡中值 —— 遮挡格与门下
          薄墨残噪一并取纯值, 均匀换底即时全格跟上, 残错归零; 值域
          宽(分屏/花底)不触发, 判色仍逐格各自成片(保护分屏);
        * 非纯底: 未遮挡格照常采用 sample(换底在无墨处即时跟随),
          遮挡格优先采用同列一致的中值，否则 old 非 None 沿用旧底色(墨挪开/淡出前维持原
          判, 墨让开后下一采即跟上); old=None(首采/弃格重置后再采)
          取本列未遮挡格均值(波形横贯中部, 同列上下通常同底), 全列
          遮挡退全格中值;
        * occ 为 None(无入册墨面)原样采用; 全格遮挡时近纯底无从判
          定, 有 old 整格沿用、无 old 原样采用。
    sample/old 为 1800 字节亮度格(bytes/bytearray, 值 0..255), occ 为
    同长 0/1 真值格; 长度不符抛 ValueError(old 只要给出即校验)。返回
    新建 bytes, 不改入参。
    """
    n = _BG_GRID_CELLS
    if len(sample) != n:
        raise ValueError("merge_background: sample 须为 %d 字节(60×30)"
                         "亮度格, 实长 %d" % (n, len(sample)))
    if occ is None:
        return bytes(sample)
    if len(occ) != n:
        raise ValueError("merge_background: occ 须为 %d 字节遮挡格或 "
                         "None, 实长 %d" % (n, len(occ)))
    if old is not None and len(old) != n:
        raise ValueError("merge_background: old 须为 %d 字节或 None, "
                         "实长 %d" % (n, len(old)))
    clean = sorted(sample[i] for i in range(n) if not occ[i])
    if not clean:                       # 全遮挡: 近纯底无从判定
        return bytes(old) if old is not None else bytes(sample)
    mid = clean[len(clean) // 2]
    # X11 回读与绘制可能相差一帧，忽略两端少量残墨。
    trim = len(clean) // 40
    if len(clean) >= _PURE_MIN and clean[-1-trim] - clean[trim] <= _PURE_TOL:
        return bytes([mid]) * n         # 近纯底: 全格统一为未遮挡中值
    out = bytearray(sample)
    # 分屏切换时，墨迹下方也要跟随同列中一致的新底色。
    for col in range(_BG_GRID_W):
        indices = range(col, n, _BG_GRID_W)
        values = sorted(sample[i] for i in indices if not occ[i])
        count = len(values)
        solid = count >= 8 and values[-2] - values[1] <= _PURE_TOL
        estimate = (sum(values) + count // 2) // count if count else mid
        for i in indices:
            if occ[i]:
                if solid:
                    out[i] = values[count // 2]
                else:
                    out[i] = old[i] if old is not None else estimate
    return bytes(out)


# ------------------------------------------------------------------ 节奏估计
class RhythmTracker:
    """音节起音间隔 -> 流速(0..1) + 重音包络(0..1); 纯逻辑, 无 GTK。

    输入为 HUD 采样后的门后原始电平(0..1): 越过 ONSET_ON 视为一次音节起音,
    跌破 ONSET_OFF 才允许下一次起音(滞回, 电平抖动不重复计数)。起音
    间隔中值线性映射: 0.15s -> 1.0(快语速), 0.65s -> 0.0(慢语速);
    无有效间隔时维持原值(初值 0.35, 同引擎默认流速)。
    """

    ONSET_ON = 0.12
    ONSET_OFF = 0.05
    MIN_INTERVAL = 0.12
    MAX_INTERVAL = 2.0
    DEFAULT_RHYTHM = 0.35
    _INTERVAL_FAST = 0.15
    _INTERVAL_SLOW = 0.65
    _ACCENT_TAU = 0.20

    def __init__(self):
        self._above = False
        self._peak = 0.0
        self._valley = 0.0
        self._last_onset = None
        self._intervals = deque(maxlen=6)
        self._rhythm = self.DEFAULT_RHYTHM
        self._accent = 0.0
        self._last_t = None
        self.onset_count = 0

    @property
    def rhythm(self):
        return self._rhythm

    @property
    def accent(self):
        return self._accent

    def update(self, t, level):
        """喂入 t 时刻的电平, 返回 (rhythm, accent)。"""
        level = _clamp01(level)
        if self._last_t is None:
            dt = 0.0
        else:
            dt = t - self._last_t
            if dt < 0.0:
                dt = 0.0
            elif dt > 0.5:
                dt = 0.5
        self._last_t = t
        if self._accent > 0.0:
            self._accent *= math.exp(-dt / self._ACCENT_TAU)
            if self._accent < 0.004:
                self._accent = 0.0
        # 连读时电平未必回到静音。检测相对峰值的回落及下一次明显上升。
        self._peak = max(level, self._peak * math.exp(-dt / 0.55))
        if self._above and level <= max(self.ONSET_OFF, self._peak * 0.69):
            self._above = False
            self._valley = level
        self._valley = min(self._valley, level)
        if (not self._above and level >= self.ONSET_ON
                and level >= self._valley + 0.075
                and (self._last_onset is None or t - self._last_onset >= self.MIN_INTERVAL)):
            self._above = True
            self._peak = level
            self._onset(t, level)
        return self._rhythm, self._accent

    def _onset(self, t, level):
        self.onset_count += 1
        last = self._last_onset
        self._last_onset = t
        strength = (level - self.ONSET_ON) / (1.0 - self.ONSET_ON)
        accent = 0.45 + 0.55 * _clamp01(strength)
        self._accent = accent
        if last is not None:
            interval = t - last
            if self.MIN_INTERVAL <= interval <= self.MAX_INTERVAL:
                self._intervals.append(interval)
                if len(self._intervals) >= 2:
                    ordered = sorted(self._intervals)
                    mid = ordered[len(ordered) // 2]
                    span = self._INTERVAL_SLOW - self._INTERVAL_FAST
                    self._rhythm = _clamp01(
                        (self._INTERVAL_SLOW - mid) / span)


# ------------------------------------------------------------------ 浮窗
class InkHud:
    """听写过程水墨浮窗: 录音聚波形 / 识别散云团 / 成功淡出, 可拖动定位。

    纯逻辑内核(相位机 + ink_motion.InkWave + RhythmTracker)与 GTK 外壳
    分离: show_window=False 或无显示环境时外壳整体不启用, render_to_surface
    仍以显式时间 t 驱动完整管线(采样 -> 节奏 -> 模型 -> 盖印), 每拍只
    推进模型一次; 预览与实录共用同一 InkWave 实例。
    """

    def __init__(self, get_level=None, position_store=None, show_window=True):
        self._get_level = get_level
        self._store = position_store
        self._window_enabled = bool(show_window) and _GTK_OK
        self._theme = "dark"
        self.ink_mode = "dark"
        self._sample_id = 0
        self._pending = False
        self._next_sample = 0.0
        self._shade = self._from_shade = 1.0
        self._switch_at = 0.0
        self._grid = None              # auto 最新 60×30 背景亮度格(bytes)
        self._tinted = False           # 波内是否已带逐粒底色(丢格清一次的判据)
        self._ink_surf = None          # 最近绘制墨面(X11 自采遮挡合并数据源)
        self._ink_geo = None           # 其 画布->表面像素 映射(ox, oy, scale)
        self._wave = InkWave()
        self._tracker = RhythmTracker()
        self._phase = _HIDDEN
        self._stored_pos = None
        self._t_now = None
        self._fade_deadline = None
        self._lvl = 0.0
        self._rhythm = 0.0
        self._accent = 0.0
        self._hits = bytearray(len(_ZERO_GRID))
        # GTK 外壳(全部惰性)
        self._win = None
        self._area = None
        self._tick_id = None
        self._in_timeout = False
        self._gtk_dead = False
        self._opaque = True
        self._drag_off = None
        self._frame_no = 0
        self._shape_force = True
        self._shape_surf = None
        self._shape_w = 0
        self._shape_h = 0
        # 预览
        self._pv_area = None
        self._pv_tick_id = None
        self._pv_t0 = 0.0
        self._preview = None

    # ------------------------------------------------------------ 只读状态
    @property
    def phase(self):
        return self._phase

    @property
    def theme(self):
        return self._theme

    # ------------------------------------------------------------ 公开契约
    def recording(self):
        """录音中: 重读落盘位置, 墨粒聚成波形, 随 get_level 起伏。

        不显示任何秒数或文字; 音节间隔经 RhythmTracker 估节奏调流速。
        可重入(重入即从当前位置重新聚合)。
        """
        try:
            self._stored_pos = self._store_read()
            self._tracker = RhythmTracker()
            self._fade_deadline = None
            self._phase = _RECORDING
            self._wave.begin(None)
            self._show()
        except Exception:
            pass

    def transcribing(self):
        """识别等待中: 墨粒从当前波形沿惯性散开漂浮。"""
        try:
            if self._wave.state == "idle":
                self._wave.begin(None)     # 未经录音直接等待: 也给一团墨
            self._wave.scatter(None)
            self._phase = _TRANSCRIBING
            self._show()
        except Exception:
            pass

    def success(self):
        """成功: 淡出(约 1.1s)后隐藏; 6 秒兜底防挂。幂等方向见 cancel。"""
        try:
            if self._wave.state == "idle":
                self._phase = _HIDDEN      # 本就无墨: 直接隐藏
                self._hide_gtk()
                return
            self._wave.fade(None)
            self._phase = _FADING_P
            self._fade_deadline = self._now() + _FADE_FALLBACK_SEC
            self._show()
        except Exception:
            pass

    def cancel(self):
        """立即隐藏(取消录音/Esc 丢弃/会话收尾); 幂等。"""
        self._dismiss()

    def hide(self):
        """立即隐藏; 与 cancel() 等价。"""
        self._dismiss()

    def set_theme(self, theme):
        """auto follows the desktop; light/dark select black/white ink."""
        if theme not in ("auto", "light", "dark"):
            return
        self._sample_id += 1
        self._next_sample = 0
        self.ink_mode = theme
        if theme != "auto":
            # 手动墨色: 弃采样格并清逐粒底色(在途结果随 token 一并作废)。
            self._grid = None
            self._tinted = False
            self._wave.colorize(None, self._now())
            self._change_color(theme)

    def _change_color(self, theme):
        if theme != self._theme:
            self._from_shade = self._shade
            self._switch_at = time.monotonic() if self._phase != _HIDDEN else 0
            self._theme = theme

    # ------------------------------------------------------------ 内部: 自采遮挡
    def _note_drawn_surface(self, surf, ox, oy, scale):
        """入册最近绘制墨面与其 画布->表面像素 映射(遮挡合并数据源)。

        _composite 每帧盖印完成后调用: 表面像素 = 画布坐标 (ox + x*scale,
        oy + y*scale)。只持引用供 _ink_occlusion 只读 alpha, 不改表面;
        隐藏即弃(_hide_gtk); 离屏 render_to_surface 与内嵌预览不入册
        (无 X11 自采即无需遮挡合并, 行为同旧)。
        """
        self._ink_surf = surf
        self._ink_geo = (float(ox), float(oy), float(scale))

    def _ink_occlusion(self):
        """最近绘制墨面的 alpha 遮挡格(60×30 bytearray, 1=有墨遮挡)。

        与 ink_background.sample_grid 同位的 6 探针(格内横向 1/4、2/4、
        3/4, 纵向 1/3、2/3; 画布格 7×5 逻辑像素)读入册墨面的 alpha, 任
        一探针 >= _OCC_ALPHA 即该格记遮挡 —— 该格的自采值可能是墨色而
        非底色; 门下薄墨至多把格中值拖 ~4, 翻不动 105/143/124 判阈,
        不算遮挡(纯底上的这点残差由 merge_background 近纯底统一吸
        收)。无入册/几何异常/读不出像素一律返回 None(合并退原样采
        用)。全部主线程调用(入册在 draw, 读取在采样回投 idle)。
        """
        surf = self._ink_surf
        geo = self._ink_geo
        if surf is None or geo is None:
            return None
        try:
            ox, oy, scale = geo
            if scale != scale or scale <= 0.0:
                return None
            surf.flush()
            buf = surf.get_data()
            stride = surf.get_stride()
            w_px = surf.get_width()
            h_px = surf.get_height()
            if buf is None or stride <= 0 or w_px <= 0 or h_px <= 0:
                return None
            a_off = 3 if sys.byteorder == "little" else 0
            occ = bytearray(_BG_GRID_CELLS)
            for row in range(_BG_GRID_H):
                y0 = 5.0 * row
                for col in range(_BG_GRID_W):
                    x0 = 7.0 * col
                    for dy in (5.0 / 3.0, 10.0 / 3.0):
                        iy = int(oy + (y0 + dy) * scale)
                        if iy < 0 or iy >= h_px:
                            continue
                        base = iy * stride + a_off
                        for dx in (1.75, 3.5, 5.25):
                            ix = int(ox + (x0 + dx) * scale)
                            if ix < 0 or ix >= w_px:
                                continue
                            if buf[base + 4 * ix] >= _OCC_ALPHA:
                                occ[row * _BG_GRID_W + col] = 1
                                break
                        if occ[row * _BG_GRID_W + col]:
                            break
            return occ
        except Exception:
            return None

    def _check_background(self):
        now = time.monotonic()
        if (self.ink_mode != "auto" or self._pending or self._opaque
                or self._win is None or now < self._next_sample):
            return
        self._next_sample = now + _BG_SAMPLE_SEC
        try:
            root = Gdk.get_default_root_window()
            if root.get_visual().get_depth() not in (24, 32):
                return
            factor = root.get_scale_factor()
            x, y = self._win.get_position()
            args = (root.get_xid(), x*factor, y*factor, _HUD_W*factor, _HUD_H*factor)
            token = self._sample_id
            def sample():
                value = None
                try:
                    value = ink_background.sample_grid(*args)
                except (OSError, AttributeError):
                    pass
                finally:
                    GLib.idle_add(self._apply_background, token, value)
            self._pending = True
            threading.Thread(target=sample, daemon=True, name="ink-bg").start()
        except (AttributeError, RuntimeError, TypeError):
            self._pending = False

    def _apply_background(self, token, value):
        """采样回投(主线程): bytes=60×30 亮度格先按最近绘制墨面的 alpha
        遮挡格 merge_background 合并(遮挡格沿用旧背景/首采取列内未遮挡
        均值, 未遮挡格照常更新 —— X11 自采拍进的自身墨迹不再拖翻墨色),
        再存 _grid 供逐粒着色; 数值=旧版均值, 仍走 theme_for 整幅换墨
        色。均要求仍处 auto 且未过期。"""
        self._pending = False
        if self.ink_mode != "auto" or token != self._sample_id \
                or value is None:
            return False
        if isinstance(value, (bytes, bytearray)):
            if len(value) != _BG_GRID_CELLS:
                return False
            grid = merge_background(value, self._grid,
                                    self._ink_occlusion())
            self._grid = grid
            # 全格均值维持兜底主题(无格回退/不透明底色随环境自适应)。
            self._change_color(ink_background.theme_for(
                sum(grid) / len(grid), self._theme))
            return False
        try:
            mean = float(value)
        except (TypeError, ValueError):
            return False
        self._change_color(ink_background.theme_for(mean, self._theme))
        return False

    def render_to_surface(self, width, height, t):
        """离屏渲染一帧(ARGB32 全透明 ImageSurface), 供 ink_preview 使用。

        以显式时间 t(秒)驱动完整管线(电平采样/节奏估计/模型推进/盖印),
        与窗口模式共用同一状态; 返回新建的 cairo 表面(调用方负责落盘)。
        """
        if _cairo is None:
            raise RuntimeError("cairo 不可用, 无法离屏渲染 (python3-gi-cairo)")
        self._tick(float(t))
        w = int(width)
        h = int(height)
        surf = _cairo.ImageSurface(_cairo.FORMAT_ARGB32, w, h)
        cr = _cairo.Context(surf)
        s = min(w / CANVAS_W, h / CANVAS_H)
        if s <= 0.0:
            s = 1.0
        cr.save()
        cr.translate((w - CANVAS_W * s) / 2.0, (h - CANVAS_H * s) / 2.0)
        cr.scale(s, s)
        if self.ink_mode == "auto" and self._grid is not None:
            # auto 且有采样格: 与窗口模式一致, 直接盖彩色成品(墨色逐粒)。
            self._wave.paint(cr, self._theme == "dark", s, local=True)
        else:
            self._wave.paint(cr, self._theme == "dark", s)
        cr.restore()
        return surf

    def preview_window(self):
        """设置页"浮窗位置"预览: 返回自驱动合成音量的模拟波形控件。

        控件(Gtk.DrawingArea, 252×90)内嵌进设置窗口, 内部以 16ms 计时
        循环演示 录音(4s) -> 识别(2.2s) -> 成功淡出(约 1.1s) -> 静默
        (0.9s) 复播; 合成电平/节奏/重音同源自 VoiceHud.cs SamplePreview
        (×0.27、每 3s 于 2.18s 后停顿), 与实录共用同一 InkWave 实例;
        同时浮窗本体以真实尺寸/真实拖动手感显示在同一位置。控件或浮窗
        上按住左键拖动即可重新定位, 松手经 position_store 保存; 设置页
        关闭时调用 end_preview()。ink_mode=auto 时控件改以黑白分屏模拟
        两种墨色(只读渲染, 不动真实浮窗的采样着色)。无 GTK 环境返回 None。
        """
        if not _GTK_OK:
            return None
        try:
            if self._pv_area is None:
                area = Gtk.DrawingArea()
                area.set_size_request(_HUD_W, _HUD_H)
                area.set_app_paintable(True)
                area.set_can_focus(False)
                try:
                    area.add_events(
                        Gdk.EventMask.BUTTON_PRESS_MASK
                        | Gdk.EventMask.BUTTON_RELEASE_MASK
                        | Gdk.EventMask.BUTTON_MOTION_MASK
                        | Gdk.EventMask.POINTER_MOTION_MASK)
                except Exception:
                    pass
                area.connect("draw", self._on_pv_draw)
                area.connect("button-press-event", self._on_press)
                area.connect("motion-notify-event", self._on_motion)
                area.connect("button-release-event", self._on_release)
                area.connect("map", self._on_pv_map)
                area.connect("unmap", self._on_pv_unmap)
                self._pv_area = area
            self._begin_preview()
        except Exception:
            return None
        return self._pv_area

    def end_preview(self):
        """结束预览循环并隐藏浮窗(不改动已保存的位置)。"""
        try:
            self._stop_pv_timer()
            self._preview = None
            self._phase = _HIDDEN
            self._hide_gtk()
        except Exception:
            pass

    # ------------------------------------------------------------ 内部: 时间与采样
    def _now(self):
        t = self._t_now
        return time.monotonic() if t is None else t

    def _tick(self, t):
        """一拍: 采样 -> 模型推进 -> 相位收尾; 返回是否继续动画。"""
        self._t_now = t
        phase = self._phase
        if phase == _HIDDEN:
            return False
        if phase == _RECORDING:
            self._sample(t)
            self._wave.frame(t, self._lvl, self._rhythm, self._accent,
                             self._hits)
        else:
            self._wave.frame(t, 0.0, 0.0, 0.0, self._hits)
            if phase == _FADING_P and (
                    self._wave.finished(t) or (
                        self._fade_deadline is not None
                        and t >= self._fade_deadline)):
                self._phase = _HIDDEN
                self._hide_gtk()
                return False
        # 各阶段统一先推进后着色: 按本帧新落点取色, 消除一帧滞后;
        # 无格不再逐帧清空全体粒子, 仅在丢格那一拍清一次(_tinted 判据)。
        grid = self._grid if self.ink_mode == "auto" else None
        if grid is not None:
            self._tinted = True
            self._wave.colorize(grid, t)
        elif self._tinted:
            self._tinted = False
            self._wave.colorize(None, t)
        return True

    def _sample(self, t):
        """一拍采样: 预览用同源合成波, 实录用门后原始峰值(不叠加增益)。

        预览电平/节奏/重音逐式对齐 windows/VoiceHud.cs SamplePreview:
        包络×音节脉冲×0.27, 每 3 秒于 2.18 秒后停顿; 节奏/重音为同源
        慢波, 重音与音节波同相(上升沿), 不经 RhythmTracker。实录电平
        只过噪声门, 原始峰值直送引擎(InkWave 自含动态扩展, 再乘显示
        增益会重复压扩)。
        """
        if self._preview is not None:
            tt = t - self._pv_t0
            breath = 0.45 + 0.35 * math.sin(_TWO_PI * 0.45 * tt)
            syl = 0.5 + 0.5 * math.sin(_TWO_PI * 2.1 * tt + 1.1)
            raw = breath * syl * 0.27
            if raw < _LEVEL_GATE or tt % 3.0 > 2.18:
                raw = 0.0
            self._lvl = _clamp01(raw)
            self._rhythm = _clamp01(
                0.5 + 0.5 * math.sin(_TWO_PI * 0.32 * tt + 0.7))
            if raw > 0.0 and syl > 0.4 \
                    and math.cos(_TWO_PI * 2.1 * tt + 1.1) > 0.0:
                self._accent = 0.42 + 0.58 * breath
            else:
                self._accent = 0.0
            return
        if self._get_level is not None:
            try:
                raw = float(self._get_level())
            except Exception:
                raw = 0.0
            if math.isnan(raw) or math.isinf(raw):
                raw = 0.0
        else:
            raw = 0.0
        raw = _clamp01(raw)
        if raw < _LEVEL_GATE:
            raw = 0.0
        # 原始峰值直送: 显示动态由引擎内部处理, 这里不再压扩。
        self._lvl = raw
        self._rhythm, self._accent = self._tracker.update(t, self._lvl)

    # ------------------------------------------------------------ 内部: 位置
    def _store_read(self):
        if self._store is None:
            return None
        try:
            val = self._store()
        except Exception:
            return None
        if val is None:
            return None
        try:
            x, y = val
            return (int(x), int(y))
        except Exception:
            return None

    def _store_write(self, pos):
        if self._store is None:
            return
        try:
            self._store(pos)
        except Exception:
            pass

    def _workarea_for(self, pos):
        """取 pos 所在显示器(缺省主屏)的工作区; 无显示环境用兜底值。"""
        fallback = (0, 0, 1920, 1040)
        if not _GTK_OK:
            return fallback
        try:
            disp = self._win.get_display() if self._win is not None \
                else Gdk.Display.get_default()
            if disp is None:
                return fallback
            mon = None
            if pos is not None:
                try:
                    mon = disp.get_monitor_at_point(
                        int(pos[0]) + int(CANVAS_W) // 2,
                        int(pos[1]) + int(CANVAS_H) // 2)
                except Exception:
                    mon = None
            if mon is None:
                mon = disp.get_primary_monitor()
            if mon is None:
                mon = disp.get_monitor(0)
            if mon is None:
                return fallback
            r = mon.get_workarea()
            return (r.x, r.y, r.width, r.height)
        except Exception:
            return fallback

    def _effective_position(self):
        wa = self._workarea_for(self._stored_pos)
        return resolve_position(self._stored_pos, _HUD_W, _HUD_H, wa)

    # ------------------------------------------------------------ 内部: GTK 外壳
    def _dismiss(self):
        try:
            self._phase = _HIDDEN
            self._drag_off = None
            self._hide_gtk()
        except Exception:
            pass

    def _ensure_window(self):
        if self._win is not None or not self._window_enabled:
            return
        try:
            win = Gtk.Window(type=Gtk.WindowType.POPUP)
            win.set_decorated(False)
            win.set_resizable(False)
            win.set_accept_focus(False)
            win.set_skip_taskbar_hint(True)
            try:
                win.set_skip_pager_hint(True)
            except AttributeError:
                pass
            win.set_keep_above(True)
            win.set_app_paintable(True)
            self._opaque = True
            try:
                screen = win.get_screen()
                visual = screen.get_rgba_visual()
                if visual is not None and screen.is_composited():
                    win.set_visual(visual)
                    self._opaque = False
            except Exception:
                pass
            area = Gtk.DrawingArea()
            area.set_size_request(_HUD_W, _HUD_H)
            area.set_app_paintable(True)
            area.set_can_focus(False)
            try:
                area.add_events(
                    Gdk.EventMask.BUTTON_PRESS_MASK
                    | Gdk.EventMask.BUTTON_RELEASE_MASK
                    | Gdk.EventMask.BUTTON_MOTION_MASK
                    | Gdk.EventMask.POINTER_MOTION_MASK)
            except Exception:
                pass
            area.connect("draw", self._on_area_draw)
            area.connect("button-press-event", self._on_press)
            area.connect("motion-notify-event", self._on_motion)
            area.connect("button-release-event", self._on_release)
            win.add(area)
            win.set_default_size(_HUD_W, _HUD_H)
            self._win = win
            self._area = area
        except Exception:
            # 无显示环境/GTK 故障: 外壳永久停用, 纯逻辑继续可用
            self._win = None
            self._area = None
            self._gtk_dead = True

    def _show(self):
        if not self._window_enabled or self._gtk_dead:
            return
        try:
            self._ensure_window()
            if self._win is None:
                return
            x, y = self._effective_position()
            self._win.move(x, y)
            self._win.show_all()
            self._shape_force = True
            self._tick(time.monotonic())     # 首拍先行, 开窗即有墨
            if self._area is not None:
                self._area.queue_draw()
            if self._preview is None:
                self._start_timer()
        except Exception:
            pass

    def _hide_gtk(self):
        self._sample_id += 1
        self._next_sample = 0
        self._grid = None              # 隐藏即弃格: 重开时位置/底色都可能已变
        self._ink_surf = None          # 连最近墨面入册一并弃(重采即首采)
        self._ink_geo = None
        self._tinted = False
        self._wave.colorize(None, self._now())
        self._stop_timer()
        try:
            if self._win is not None:
                self._win.hide()
        except Exception:
            pass

    def _start_timer(self):
        if self._tick_id is None and _GTK_OK:
            try:
                self._tick_id = GLib.timeout_add(_FRAME_MS, self._on_timeout)
            except Exception:
                self._tick_id = None

    def _stop_timer(self):
        if self._tick_id is not None and not self._in_timeout:
            try:
                GLib.source_remove(self._tick_id)
            except Exception:
                pass
        self._tick_id = None

    def _on_timeout(self):
        """16ms 一拍: 推进模型并请求重绘; 返回 False 即停(隐藏)。"""
        self._in_timeout = True
        keep = False
        try:
            keep = self._tick(time.monotonic())
            if keep and self._area is not None and self._win is not None \
                    and self._win.get_visible():
                self._area.queue_draw()
        except Exception:
            keep = self._phase != _HIDDEN
        finally:
            self._in_timeout = False
        if not keep:
            self._tick_id = None
        return bool(keep)

    def _composite(self, area, cr):
        # 在内存里合成整帧，再一次提交给 X11，避免每个粒子都跨进程绘制。
        factor = area.get_scale_factor()
        w, h = area.get_allocated_width(), area.get_allocated_height()
        scale = min(w / CANVAS_W, h / CANVAS_H) * factor
        surface = _cairo.ImageSurface(_cairo.FORMAT_ARGB32, w * factor, h * factor)
        ctx = _cairo.Context(surface)
        ox = (w * factor - CANVAS_W * scale) / 2
        oy = (h * factor - CANVAS_H * scale) / 2
        ctx.translate(ox, oy)
        ctx.scale(scale, scale)
        if self.ink_mode == "auto" and self._grid is not None:
            # auto 且有采样格: colorize 已逐粒定色, local=True 直接盖出
            # 彩色成品, 表面原样提交, 不再整幅单色盖印。
            self._wave.paint(ctx, self._theme == "dark", scale, local=True)
            # 盖印完成即入册最近绘制墨面(X11 自采遮挡合并数据源)。
            self._note_drawn_surface(surface, ox, oy, scale)
            surface.set_device_scale(factor, factor)
            cr.set_source_surface(surface, 0, 0)
            cr.paint()
            return
        self._wave.paint(ctx, self._theme == "dark", scale)
        self._note_drawn_surface(surface, ox, oy, scale)
        surface.set_device_scale(factor, factor)
        target = 1.0 if self._theme == "dark" else 0.025
        # 墨色渐变约 0.05s: 只混合遮蔽色, 不触碰引擎精灵/形状表面等已有缓存。
        k = _smooth(min(1.0, (time.monotonic() - self._switch_at) / .05))
        self._shade = self._from_shade + (target - self._from_shade) * k
        cr.set_source_rgb(self._shade, self._shade, self._shade)
        cr.mask_surface(surface, 0, 0)

    def _on_area_draw(self, area, cr):
        try:
            if self._opaque:
                bg = 0.09 if self._theme == "dark" else 0.96
                cr.set_source_rgb(bg, bg, bg)
                cr.paint()
            elif _cairo is not None:
                cr.set_source_rgba(0.0, 0.0, 0.0, 0.0)
                cr.set_operator(_cairo.OPERATOR_CLEAR)
                cr.paint()
                cr.set_operator(_cairo.OPERATOR_OVER)
            self._check_background()
            self._composite(area, cr)
            self._frame_no += 1
            if self._shape_force or (self._frame_no & 7) == 0:
                self._shape_force = False
                self._apply_input_shape()
        except Exception:
            pass
        return True

    def _apply_input_shape(self):
        """按墨迹命中网格更新输入形状: 墨迹+中心保底区可点, 其余穿透。"""
        if not _GTK_OK or _cairo is None:
            return
        try:
            gdkwin = self._win.get_window() if self._win is not None else None
            if gdkwin is None:
                return
            w, h = _HUD_W, _HUD_H
            if self._shape_surf is None or self._shape_w != w \
                    or self._shape_h != h:
                self._shape_surf = _cairo.ImageSurface(
                    _cairo.FORMAT_ARGB32, w, h)
                self._shape_w = w
                self._shape_h = h
            cc = _cairo.Context(self._shape_surf)
            cc.set_operator(_cairo.OPERATOR_CLEAR)
            cc.paint()
            cc.set_operator(_cairo.OPERATOR_OVER)
            cc.set_source_rgb(1.0, 1.0, 1.0)
            block = _HIT_BLOCK * _HUD_W / CANVAS_W
            hits = self._hits
            for cy in range(_GRID_H):
                base = cy * _GRID_W
                cx = 0
                while cx < _GRID_W:
                    if hits[base + cx]:
                        run = 1
                        while cx + run < _GRID_W and hits[base + cx + run]:
                            run += 1
                        cc.rectangle(cx * block, cy * block,
                                     run * block, block)
                        cx += run
                    else:
                        cx += 1
            # 中心 2/3 宽 × 1/3 高保底可拖(粒子间隙也可抓取), 透明边缘
            # 依旧完全穿透(对齐 VoiceHud.cs BlitPremultiplied 的中心区);
            # 形状表面按尺寸复用, 不随帧重建。
            cc.rectangle(w / 6.0, h / 3.0, w * 2.0 / 3.0, h / 3.0)
            cc.fill()
            region = Gdk.cairo_region_from_surface(self._shape_surf)
            gdkwin.input_shape_combine_region(region, 0, 0)
        except Exception:
            # 任何形状故障只丢本次更新(整窗可点退路), 绝不影响主流程
            pass

    # ------------------------------------------------------------ 内部: 拖动
    def _on_press(self, widget, ev):
        try:
            if ev.button == 1 and self._win is not None:
                wx, wy = self._win.get_position()
                self._drag_off = (ev.x_root - wx, ev.y_root - wy)
                return True
        except Exception:
            self._drag_off = None
        return False

    def _on_motion(self, widget, ev):
        off = self._drag_off
        if off is None:
            return False
        try:
            x = int(ev.x_root - off[0])
            y = int(ev.y_root - off[1])
            wa = self._workarea_for((x, y))
            x, y = clamp_into_workarea(x, y, _HUD_W, _HUD_H,
                                       wa)
            self._win.move(x, y)
            # 已挪位: 旧位置的采样格与在途结果全部作废, 新位置立即重采;
            # 底色不在事件里清, 留待下一拍丢格分支只清一次。
            self._grid = None
            self._sample_id += 1
            self._next_sample = 0
        except Exception:
            pass
        return True

    def _on_release(self, widget, ev):
        off = self._drag_off
        if off is None:
            return False
        self._drag_off = None
        try:
            if ev.button == 1 and self._win is not None:
                x, y = self._win.get_position()
                self._stored_pos = (int(x), int(y))
                self._store_write(self._stored_pos)
                self._sample_id += 1
                self._next_sample = 0
        except Exception:
            pass
        return True

    # ------------------------------------------------------------ 内部: 预览
    def _begin_preview(self):
        now = time.monotonic()
        self._pv_t0 = now
        self._stored_pos = self._store_read()
        self._preview = {"stage": 0, "deadline": now + _PREVIEW_LISTEN}
        self._fade_deadline = None
        self._phase = _RECORDING
        self._wave.begin(None)
        self._show()

    def _on_pv_map(self, *args):
        self._start_pv_timer()
        return False

    def _on_pv_unmap(self, *args):
        self._stop_pv_timer()
        if self._preview is not None:
            self.end_preview()
        return False

    def _start_pv_timer(self):
        if self._pv_tick_id is None and _GTK_OK:
            try:
                self._pv_tick_id = GLib.timeout_add(_FRAME_MS,
                                                    self._on_pv_timeout)
            except Exception:
                self._pv_tick_id = None

    def _stop_pv_timer(self):
        if self._pv_tick_id is not None:
            try:
                GLib.source_remove(self._pv_tick_id)
            except Exception:
                pass
        self._pv_tick_id = None

    def _on_pv_timeout(self):
        """预览循环一拍: 录音 -> 识别 -> 淡出 -> 静默 复播(拖动中不停)。"""
        if self._preview is None:
            self._pv_tick_id = None
            return False
        try:
            now = time.monotonic()
            p = self._preview
            stage = p["stage"]
            if stage == 0:
                if now >= p["deadline"]:
                    self.transcribing()
                    p["stage"] = 1
                    p["deadline"] = now + _PREVIEW_THINK
                else:
                    self._tick(now)
            elif stage == 1:
                if now >= p["deadline"]:
                    self.success()
                    p["stage"] = 2
                    p["deadline"] = now + _PREVIEW_FADE_MAX
                else:
                    self._tick(now)
            elif stage == 2:
                if self._phase == _HIDDEN or now >= p["deadline"]:
                    if self._phase != _HIDDEN:
                        self._phase = _HIDDEN
                        self._hide_gtk()
                    p["stage"] = 3
                    p["deadline"] = now + _PREVIEW_REST
                else:
                    self._tick(now)
            else:
                if now >= p["deadline"]:
                    # 静默期满: 整轮重启(重读落盘位置, 跟随用户刚拖好的点);
                    # _pv_t0 不重置, 合成电平时基跨轮连续(同 VoiceHud._animClock)
                    self.recording()
                    self._preview = {"stage": 0,
                                     "deadline": now + _PREVIEW_LISTEN}
            if self._win is not None and self._win.get_visible() \
                    and self._area is not None:
                self._area.queue_draw()
            if self._pv_area is not None and self._pv_area.get_visible():
                self._pv_area.queue_draw()
        except Exception:
            pass
        return True

    def _on_pv_draw(self, area, cr):
        try:
            if _cairo is None:
                return True
            if self.ink_mode == "auto":
                # auto: 黑白分屏模拟两种墨色, 只读渲染, 不动真实浮窗。
                self._pv_split(area, cr)
                return True
            bg = 0.09 if self._theme == "dark" else 0.96
            cr.set_source_rgb(bg, bg, bg)
            cr.paint()
            self._composite(area, cr)
        except Exception:
            pass
        return True

    def _pv_split(self, area, cr):
        """auto 的内嵌预览分屏: 左暗底白墨 / 右亮底黑墨(演示两种档位)。

        同一帧波形只盖印一次, 两半各以整幅单色遮蔽取 alpha 二次着色;
        不触碰 _grid/_theme/引擎着色状态, 真实浮窗照常按采样格彩色渲染。
        """
        factor = area.get_scale_factor()
        w, h = area.get_allocated_width(), area.get_allocated_height()
        if w <= 0 or h <= 0:
            return
        cr.set_source_rgb(0.09, 0.09, 0.09)
        cr.rectangle(0.0, 0.0, w * 0.5, h)
        cr.fill()
        cr.set_source_rgb(0.96, 0.96, 0.96)
        cr.rectangle(w * 0.5, 0.0, w * 0.5, h)
        cr.fill()
        scale = min(w / CANVAS_W, h / CANVAS_H) * factor
        if scale <= 0.0:
            return
        surface = _cairo.ImageSurface(_cairo.FORMAT_ARGB32,
                                      w * factor, h * factor)
        ctx = _cairo.Context(surface)
        ctx.translate((w * factor - CANVAS_W * scale) / 2,
                      (h * factor - CANVAS_H * scale) / 2)
        ctx.scale(scale, scale)
        self._wave.paint(ctx, True, scale)   # 遮蔽只取 alpha, 墨色无关
        surface.set_device_scale(factor, factor)
        for half, shade in ((0.0, 1.0), (0.5, 0.025)):
            cr.save()
            cr.rectangle(w * half, 0.0, w * 0.5, h)
            cr.clip()
            cr.set_source_rgb(shade, shade, shade)
            cr.mask_surface(surface, 0, 0)
            cr.restore()
