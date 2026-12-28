"""水墨粒子运动与生命周期(windows/InkWave.cs V4 粒子层的 Python 移植)。

C# 原版按主会话约定的接口拆成三块协作:
    ink_ridge.Ridge    曲线族与相位率(对应 C# UpdateRidge):
                       curves[0..3] 各 193 点(主峰 + 三条副带), 字段
                       omega/flow/roll/vol/gather/crest;
                       update(now, dt, peak, accent) 推进并返回是否 Burst
                       (含重音门 accent >= .55)。
    ink_motion (本文件) 粒子编制与生命周期(对应 C# Move/Burst/Begin/
                       Scatter/Fade/Finished): 3101 墨粒(较 C# V4 密度 +20%:
                       主峰 1300 / 副带 554+332+221 / 薄雾 694) + 48 飞墨池; 载波平流、椭圆
                       滚转投影、散开惯性漂移、淡出缓动与状态机。
    ink_paint.paint    盖印(对应 C# Stamp + Draw 位图段):
                       paint(cr, dark, pixel_scale, particles, spray, blend)
                       只读元素属性 x/y/alpha(软点半径、画布边缘羽化与墨色
                       归该层; blend 即散开混合, 控制主粒子的盖印半径)。

公开 API 与旧 ink_hud.InkWave 同面, InkHud 现行调用可直接换用:
    state("idle"/"live"/"scattered"/"fading") / form(0 波形 .. 1 散墨) /
    visible_count / begin(now=None) / scatter(now=None) / fade(now=None) /
    finished(now) / frame(now, level, rhythm, accent, hits=None, *,
    peak=None) / paint(cr, dark, pixel_scale=1.0, local=False); 另按 C# 补
    dispose()。扩展面(旧 InkHud 不用): colorize(grid, now=None) 按背景
    亮度网格逐粒定色(p.shade 0 黑 .. 1 白连续渐变; 目标按 60×30 格
    迟滞归一并抑制内区孤立亮暗噪点, grid=None 或 begin 重录时重置),
    paint 的 local=True 透传 ink_paint 逐粒取色。
时间语义同旧版: 显式绝对秒, now=None 在下一帧锚定(首帧 dt=0)。
frame 的电平按 C# Draw 语义取"未压缩 PCM 峰值": peak= 优先, 缺省用 level
本身; rhythm 仅保留签名(V4 相位率恒定, 同 C# UpdateRidge 忽略 rhythm)。
begin() 重建 self.ridge 以获得 C# Begin 的全零动态(接口未提供重置方法,
故要求 Ridge() 构造即零态: curves=Floor, omega/flow/roll/vol/gather=0,
crest=.5); 跨 begin() 缓存 ridge 引用的调用方需重新读取 wave.ridge。
"""

from __future__ import annotations

import math
import random

from ink_ridge import Ridge
import ink_paint

__all__ = ["InkWave", "Particle", "CANVAS_W", "CANVAS_H"]

# ---------------------------------------------------------------- 几何(同 InkWave.cs)
CANVAS_W = 420.0
CANVAS_H = 150.0
_FLOOR = 75.0                       # 静水面基线(Floor)
_CORE_LEFT = 55.0                   # 波形核心区 55..365
_CORE_W = 310.0
_TWO_PI = 2.0 * math.pi

# ---------------------------------------------------------------- 生命周期时序(秒)
_DETACH = 0.50                      # 散开混合窗(Detach)
_FADE_SEC = 1.10                    # 淡出窗(FadeTime)
_SPRAY_LIFE = 0.60                  # 飞墨寿命(SprayLife)
_SPRAY_IN = 0.10                    # 飞墨淡入(SprayIn)

# ---------------------------------------------------------------- 粒子设计参数
_DIFFUSE = 2.00                    # 散开/离带扩散(Diffuse)
_SWAY_GAIN = 0.65                   # 载波平流增益(SwayGain)
_SUB_ALPHA = 1.20                   # 副带墨量(SubAlpha)
_SPRAY_GRAVITY = 320.0              # 飞墨重力(C# Move 内 320*dt)

# ---------------------------------------------------------------- 本地取色(colorize)
# 亮度网格 60×30 覆盖 420×150(每格 7×5 逻辑像素, 行主序, 契约同
# ink_background.sample_grid / ink_hud._apply_background)。目标 0/1
# 按"格"迟滞归一(同底统一): 判定阈同 ink_background.theme_for ——
# <105 暗底取白墨, >143 亮底取黑墨, 105..143 带内维持原判(双向粘滞,
# 含两端), 首次(或重置后)按中点 124 折中。迟滞状态存于 60×30 格而非
# 粒子。同格粒子统一同目标；若分屏变成统一的中灰底，按中点重新判色。
# 内区(整窗在界的 3×3, 即
# 1..58 列 × 1..28 行)孤立单格亮/暗噪点先被 8 邻中值吸收; 边界一圈
# (0/59 列, 0/29 行)不抑制(保边界, 原值照判)。去噪与迟滞按 grid 内容
# 缓存, 同内容帧间直接复用。显示值 shade(0..1 连续)再按 dt 指数
# 插值连续逼向所在格目标, 无延时跳变, 约 50ms 渐变窗内完成 ~95%
# 过渡。落点越界/NaN 夹到边缘格取色; grid=None / begin() 重置全部
# 取色状态。
_LUMA_COLS = 60                     # 网格列数
_LUMA_ROWS = 30                     # 网格行数
_LUMA_CELLS = _LUMA_COLS * _LUMA_ROWS
_LUMA_CW = int(CANVAS_W) // _LUMA_COLS   # 每格宽 7px(整除)
_LUMA_CH = int(CANVAS_H) // _LUMA_ROWS   # 每格高 5px(整除)
_LUMA_LO = 105
_LUMA_HI = 143
_LUMA_MID = 124                     # (105+143)//2: 首次定色折中阈
_SHADE_SPAN = 0.05                  # 渐变窗: ~50ms 内完成 ~95% 黑白过渡
_SHADE_RATE = 3.0 / _SHADE_SPAN     # 指数插值率(1/s): k = 1-e^(-rate*dt)
_CELL_UNSET = 255                   # 格未定目标标记(按格迟滞状态字节)

# 载波波数(弧度/单位 u)与副带相位倍率: 平流速率 = dir*travel*omega/carrier。
# 与 ink_ridge 的曲线载波共享同一组物理常量(2π×周期 4.6/6.9/9.2/11.5)。
_MAIN_WAVE = _TWO_PI * 4.6
_SUB1_WAVE = _TWO_PI * 6.9
_SUB2_WAVE = _TWO_PI * 9.2
_SUB3_WAVE = _TWO_PI * 11.5
_SUB1_RATE, _SUB2_RATE, _SUB3_RATE = 1.00, 1.20, 1.35

# ------------------------------------------ 粒子编制(较 C# V4 密度 +20%: 2584 -> 3101)
_MAIN_COUNT = 1300                  # 主峰墨粒(1083×1.2)
_SUB1_COUNT = 554                   # 副带一(反向行进, 462×1.2)
_SUB2_COUNT = 332                   # 副带二(277×1.2)
_SUB3_COUNT = 221                   # 副带三(反向行进, 184×1.2)
_MIST_COUNT = 694                   # 薄雾(578×1.2)
_WAVE_COUNT = _MAIN_COUNT + _SUB1_COUNT + _SUB2_COUNT + _SUB3_COUNT
_TOTAL_COUNT = _WAVE_COUNT + _MIST_COUNT
_SPRAY_COUNT = 48                   # 重音飞墨池(池复用)

_KIND_START = (0, _MAIN_COUNT, _MAIN_COUNT + _SUB1_COUNT,
               _MAIN_COUNT + _SUB1_COUNT + _SUB2_COUNT, _WAVE_COUNT)
_KIND_SPAN = (_MAIN_COUNT, _SUB1_COUNT, _SUB2_COUNT, _SUB3_COUNT, _MIST_COUNT)

# 按 kind 的常量表(0 主峰, 1-3 副带, 4 薄雾):
#   adv_base  平流方向×行程/载波(帧内乘 SwayGain*1.4*omega*dt)
#   stagger   椭圆滚转相位错开(0 / +π/2 / +π / -π/2 / 0)
#   off_scale 离带偏移基数(主峰 4.5, 副带 3.1; 薄雾走独立分支)
#   sub_mul   副带墨量(SubAlpha×.90 / ×.54; 薄雾分支不乘)
#   curve_ix  采样曲线序号(curves[0] 主峰; 薄雾也贴主峰, 同 C#)
_KIND_ADV_BASE = (1.00 / _MAIN_WAVE, -_SUB1_RATE / _SUB1_WAVE,
                  _SUB2_RATE / _SUB2_WAVE, -_SUB3_RATE / _SUB3_WAVE,
                  0.35 / _MAIN_WAVE)
_KIND_STAGGER = (0.0, 0.5 * math.pi, math.pi, -0.5 * math.pi, 0.0)
_KIND_OFF_SCALE = (4.5, 3.1, 3.1, 3.1, 0.0)
_KIND_SUB_MUL = (1.0, _SUB_ALPHA * 0.90, _SUB_ALPHA * 0.54,
                 _SUB_ALPHA * 0.54, 1.0)
_KIND_CURVE = (0, 1, 2, 3, 0)

# ---------------------------------------------------------------- 状态与杂项
_IDLE, _LIVE, _SCATTERED, _FADING = 0, 1, 2, 3
_STATE_NAMES = ("idle", "live", "scattered", "fading")
_VIS_MIN = 0.016                    # visible_count/命中网格的 alpha 门(同旧)
_HIT_BLOCK = 8                      # 命中网格粒度(输入形状, 同旧 ink_hud)
_GRID_W = (int(CANVAS_W) + _HIT_BLOCK - 1) // _HIT_BLOCK
_GRID_H = (int(CANVAS_H) + _HIT_BLOCK - 1) // _HIT_BLOCK


def _unit(v):
    """NaN -> 0, 夹取 0..1(C# Unit)。"""
    if v != v:
        return 0.0
    if v < 0.0:
        return 0.0
    if v > 1.0:
        return 1.0
    return v


def _smooth(t):
    """smoothstep(C# 各处 3t²-2t³ 缓动)。"""
    return t * t * (3.0 - 2.0 * t)


def _sample(curve, u):
    """193 点曲线线性采样(C# Sample; curve 长度须为 193)。"""
    x = 192.0 * _unit(u)
    i = int(x)
    if i > 191:
        i = 191
    return curve[i] + (curve[i + 1] - curve[i]) * (x - i)


# ------------------------------------------------------------ 取色去噪(内区孤点)
def _suppress_specks(src):
    """内区孤立单格噪点抑制(仅整窗在界的 3×3 内区, 边界一圈不动)。

    候选: 值 <105(暗)或 >143(亮), 且 8 邻全部异侧(全亮/全暗)的格;
    命中即改取 8 邻中值(上下中位), 孤点被邻域吸收。读原值写副本,
    相邻噪点互不连锁; 真实亮/暗带(有任何同侧邻)不受影响。
    """
    out = bytearray(src)
    lo = _LUMA_LO
    hi = _LUMA_HI
    cols = _LUMA_COLS
    for cy in range(1, _LUMA_ROWS - 1):
        b = cy * cols
        u = b - cols
        d = b + cols
        for cx in range(1, cols - 1):
            i = b + cx
            v = src[i]
            if v > hi:
                # 8 邻全暗(<105)才判孤立亮点
                if (src[u + cx - 1] < lo and src[u + cx] < lo
                        and src[u + cx + 1] < lo
                        and src[b + cx - 1] < lo and src[b + cx + 1] < lo
                        and src[d + cx - 1] < lo and src[d + cx] < lo
                        and src[d + cx + 1] < lo):
                    w = sorted((src[u + cx - 1], src[u + cx], src[u + cx + 1],
                                src[b + cx - 1], src[b + cx + 1],
                                src[d + cx - 1], src[d + cx], src[d + cx + 1]))
                    out[i] = (w[3] + w[4]) >> 1
            elif v < lo:
                # 8 邻全亮(>143)才判孤立暗点
                if (src[u + cx - 1] > hi and src[u + cx] > hi
                        and src[u + cx + 1] > hi
                        and src[b + cx - 1] > hi and src[b + cx + 1] > hi
                        and src[d + cx - 1] > hi and src[d + cx] > hi
                        and src[d + cx + 1] > hi):
                    w = sorted((src[u + cx - 1], src[u + cx], src[u + cx + 1],
                                src[b + cx - 1], src[b + cx + 1],
                                src[d + cx - 1], src[d + cx], src[d + cx + 1]))
                    out[i] = (w[3] + w[4]) >> 1
    return out


def _classify_cells(tgt, src):
    """按格迟滞: 60×30 每格独立 105/143 双向粘滞, 首取按中点 124 折中。"""
    lo = _LUMA_LO
    hi = _LUMA_HI
    unset = _CELL_UNSET
    mid = _LUMA_MID
    # 不同背景合并为同一片中灰时，不能留下原先的黑白分界。
    if src.count(src[0]) == len(src) and lo <= src[0] <= hi:
        if tgt.count(tgt[0]) != len(tgt):
            tgt[:] = bytes([int(src[0] < mid)]) * len(tgt)
            return
    for i, v in enumerate(src):
        if v < lo:
            tgt[i] = 1                 # 暗底 -> 白墨
        elif v > hi:
            tgt[i] = 0                 # 亮底 -> 黑墨
        elif tgt[i] == unset:
            tgt[i] = 1 if v < mid else 0    # 首次: 中点折中


def _tint(p, tgt, k):
    """单粒取色(colorize 的热路径; 迟滞/渐变语义见 _LUMA_* 常量注释)。

    目标按落点格取自 tgt(60×30 按格迟滞表, colorize 缓存维护) —— 同底
    同格的粒子统一同目标, p.shade_target 镜像当前格目标; shade 按 k
    (colorize 由 dt 算好的指数系数)向目标连续渐变, 首次(shade 未定)
    或 k>=1 时立即对齐。越界/NaN 落点夹到边缘格。
    """
    x = p.x
    y = p.y
    if not (0.0 <= x < CANVAS_W):          # 越界/NaN 夹边
        x = 0.0 if (x < 0.0 or x != x) else CANVAS_W - 1.0
    if not (0.0 <= y < CANVAS_H):
        y = 0.0 if (y < 0.0 or y != y) else CANVAS_H - 1.0
    t = tgt[(int(y) // _LUMA_CH) * _LUMA_COLS + int(x) // _LUMA_CW]
    p.shade_target = t                    # 同底统一: 目标归格, 粒子镜像
    shade = p.shade
    if shade is None or k >= 1.0:
        p.shade = float(t)               # 首次/整步: 立即对齐目标
    else:
        p.shade = shade + (t - shade) * k


class Particle:
    """单个墨粒(或飞墨滴); ink_paint 只读 x/y/alpha(local 时另读 shade)。

    kind: 0 主峰 / 1-3 副带 / 4 薄雾。飞墨复用 phase 字段记录出生时刻,
    fade_span > 0 表示占位中(C# 同一结构的两种用途)。shade 为本地取色
    的显示值(None 未取/回落全局色, 0 黑 .. 1 白连续渐变, colorize
    维护); shade_target 镜像所在格的按格迟滞目标(0/1, None = 未取,
    同底同格的粒子统一同目标)。
    """

    __slots__ = ("x", "y", "vx", "vy", "u", "tone", "phase", "drift",
                 "offset", "freedom", "alpha", "start_alpha", "phi",
                 "fade_wait", "fade_span", "drift_x", "drift_y", "kind",
                 "shade", "shade_target")

    def __init__(self):
        self.x = self.y = self.vx = self.vy = 0.0
        self.u = self.tone = self.phase = self.drift = 0.0
        self.offset = self.freedom = self.alpha = self.start_alpha = 0.0
        self.phi = self.fade_wait = self.fade_span = 0.0
        self.drift_x = self.drift_y = 0.0
        self.kind = 0
        self.shade = self.shade_target = None


class InkWave:
    """420×150 水墨粒子模型(InkWave.cs V4 的运动/生命周期层)。

    与旧 ink_hud.InkWave 的差异仅在内部模型(旧 knots 涌浪 -> V4 行进波);
    公开调用面、状态名与时间锚定语义保持一致。frame() 纯数学推进并缓存
    x/y/alpha, paint() 委托 ink_paint 盖印, 均假定调用方在主线程。
    """

    def __init__(self):
        self._rng = random.Random()
        self.ridge = Ridge()
        rand = self._rng.random
        particles = []
        for i in range(_TOTAL_COUNT):
            p = Particle()
            if i < _MAIN_COUNT:
                p.kind = 0
            elif i < _MAIN_COUNT + _SUB1_COUNT:
                p.kind = 1
            elif i < _MAIN_COUNT + _SUB1_COUNT + _SUB2_COUNT:
                p.kind = 2
            elif i < _WAVE_COUNT:
                p.kind = 3
            else:
                p.kind = 4
            # C# 构造器: 初始散布在核心区静水面附近(位置跨 Begin 保留)。
            p.x = _CORE_LEFT + _CORE_W * rand()
            p.y = _FLOOR + 50.0 * (rand() - 0.5)
            particles.append(p)
        self.particles = particles
        self.spray = [Particle() for _ in range(_SPRAY_COUNT)]
        # 状态机(C# live/visible/fadeAt 的旧 API 同义表达)
        self._life = _IDLE
        self._last = None               # 上一帧时刻(None = 下一帧锚定)
        self._release_at = None         # C# released(None = 已散开待锚定)
        self._fade_at = None            # C# fadeAt(None = 待锚定)
        self._release_level = 0.0       # C# releaseLevel
        self._blend = 0.0               # 散开混合(0 波形 .. 1 云态)
        self._vis = 0
        self._tint_last = None          # 上次 colorize 时刻(None = 未起表)
        self._tint_key = None           # 上次取色网格内容(bytes, None = 未取)
        self._cell_tgt = None           # 60×30 按格迟滞目标(255 = 未定)
        self._disposed = False

    # ------------------------------------------------------------ 只读状态
    @property
    def state(self):
        return _STATE_NAMES[self._life]

    @property
    def form(self):
        """0 = 波形, 1 = 散墨云(方向同旧 API; V4 即脱离混合 blend)。"""
        return self._blend

    @property
    def visible_count(self):
        return self._vis

    def finished(self, now):
        """是否已无可见内容(未 Begin 或淡出完毕)。"""
        self._pump(now)
        return self._life == _IDLE

    # ------------------------------------------------------------ 控制接口
    def begin(self, now=None):
        """从当前位置聚合开口(可重入, 可打断 Fade; 同 C# Begin)。"""
        if self._disposed:
            return
        self._life = _LIVE
        self._last = now
        self._release_at = None
        self._fade_at = None
        self._blend = 0.0
        self._vis = 0
        self._tint_last = None         # 重录: 取色计时随之作废(下次首次立即)
        self._tint_key = None          # 按格迟滞历史一并作废(重录重定)
        self._cell_tgt = None
        # C# Begin 全量重置相位/曲线动态; 接口未提供 Ridge 重置方法,
        # 重建实例即零态(curves=Floor, omega/flow/roll/vol/gather=0)。
        self.ridge = Ridge()
        for s in self.spray:
            s.x = s.y = s.vx = s.vy = 0.0
            s.alpha = s.fade_wait = s.fade_span = 0.0
            s.shade = s.shade_target = None
        self._reseed()

    def scatter(self, now=None):
        """松开束缚: 保留各粒子的位置和速度, 惰性散开(同 C# Scatter)。"""
        if self._life != _LIVE:
            return
        self._life = _SCATTERED
        self._release_at = now
        self._release_level = self.ridge.vol
        radius_base = _DIFFUSE * (24.0 + 54.0 * self._release_level)
        cos_ = math.cos
        sin_ = math.sin
        for p in self.particles:
            p.start_alpha = p.alpha
            radius = radius_base * (0.3 + p.freedom)
            p.drift_x = p.vx + radius * cos_(p.phase)
            p.drift_y = p.vy + radius * sin_(p.phase)

    def fade(self, now=None):
        """淡出并收尾(幂等; 成形中调用会先脱离, blend 冻结在起始值)。"""
        if self._life in (_IDLE, _FADING):
            return
        self.scatter(now)               # C# Fade 先 Scatter(非 live 时为空操作)
        self._life = _FADING
        self._fade_at = now

    def dispose(self):
        """终止并隐藏(C# Dispose 对应; 幂等, 之后 begin 不再复活)。"""
        self._disposed = True
        self._life = _IDLE
        self._vis = 0

    # ------------------------------------------------------------ 帧推进
    def frame(self, now, level=0.0, rhythm=0.0, accent=0.0, hits=None, *,
              peak=None):
        """推进到绝对时刻 now(秒)并缓存本帧 x/y/alpha; 纯数学, 不触 cairo。

        level/peak 均按 C# Draw 语义为未压缩 PCM 峰值(peak= 优先);
        rhythm 保留签名但 V4 不使用。hits: 可选 bytearray(_GRID_W*
        _GRID_H), 帧内把可见粒子标记进粗粒度网格并先整表清零。
        """
        if hits is not None:
            hits[:] = bytes(len(hits))
        if self._life == _IDLE:
            self._vis = 0
            return
        self._pump(now)
        if self._life == _IDLE:
            self._vis = 0
            return
        if self._last is None:
            dt = 0.0                    # 首帧锚定, 避免 idle 后大跳变
            self._last = now
        else:
            dt = now - self._last
            if dt < 0.0:
                dt = 0.0
            elif dt > 0.10:             # C# Draw 的 dt 夹取
                dt = 0.10
            self._last = now
        raw = level if peak is None else peak
        accent = _unit(accent)
        # C# Draw: if (live) UpdateRidge(...); Burst 由返回值决定。
        if self._life == _LIVE and self.ridge.update(now, dt, _unit(raw),
                                                     accent):
            self._burst(now, accent)
        self._advance(now, dt, hits)

    # ------------------------------------------------------------ 本地取色
    def colorize(self, grid, now=None):
        """按背景亮度网格逐粒定色(纯模型操作, 不动 x/y/alpha/生命周期)。

        grid: 60×30 行主序亮度 bytes/bytearray(长 1800, 值 0..255), 覆盖
        420×150 画布(每格 7×5 逻辑像素)。目标按"格"迟滞归一(同底统一):
        105/143 迟滞同 ink_background.theme_for(<105 暗底取白 1, >143
        亮底取黑 0, 带内维持, 首次按中点 124 折中), 状态存于 60×30 格
        而非粒子 —— 同格粒子统一同目标(p.shade_target 镜像), 同值异
        历史的两格带内各自粘滞。内区(1..58 列 × 1..28 行)孤立单格
        亮/暗噪点先被 8 邻中值吸收, 边界一圈不抑制(保边界, 原值照
        判); 去噪与迟滞按 grid 内容缓存, 同内容帧间直接复用。
        显示值 p.shade(0 黑 .. 1 白)按 dt 指数插值连续渐变逼向 target,
        约 50ms 内完成 ~95% 过渡, 无延时跳变; 首次(或重置后)立即取
        target。渐变按本方法调用节奏推进(建议逐帧), dt = now 距上次
        colorize; now 缺省 None 时无法渐变, shade 直接对齐 target,
        dt<=0(回退/同刻)时该帧 shade 不动(target 照常刷新)。落点越界/
        NaN 夹到边缘格。grid=None 重置全部取色状态; begin()(重录)同样
        重置所有粒子; 长度不符抛 ValueError; 新生飞墨不带旧色。
        """
        if grid is None:
            for p in self.particles:
                p.shade = p.shade_target = None
            for s in self.spray:
                s.shade = s.shade_target = None
            self._cell_tgt = None
            self._tint_key = None
            self._tint_last = None
            return
        if len(grid) != _LUMA_CELLS:
            raise ValueError("colorize: grid 须为 %d 字节(60×30 行主序)"
                             "亮度网格, 实长 %d" % (_LUMA_CELLS, len(grid)))
        key = grid if type(grid) is bytes else bytes(grid)
        cached = self._tint_key
        if key is not cached and key != cached:
            # 新内容: 内区孤点抑制 -> 按格迟滞(同内容帧间直接复用缓存)。
            self._tint_key = key
            tgt = self._cell_tgt
            if tgt is None:
                tgt = self._cell_tgt = bytearray(b"\xff") * _LUMA_CELLS
            _classify_cells(tgt, _suppress_specks(key))
        if now is None:
            k = 1.0                        # 无时钟: 不渐变, 直接对齐
        else:
            last = self._tint_last
            if last is None:
                k = 1.0                    # 重置后首帧: 兼容任何非首次粒
            else:
                dt = now - last
                k = 0.0 if dt <= 0.0 else 1.0 - math.exp(-_SHADE_RATE * dt)
            self._tint_last = now
        tint = _tint
        tgt = self._cell_tgt
        for p in self.particles:
            tint(p, tgt, k)
        for s in self.spray:
            if s.fade_span > 0.0:          # 只取色在飞的飞墨
                tint(s, tgt, k)

    # ------------------------------------------------------------ 绘制
    def paint(self, cr, dark, pixel_scale=1.0, local=False):
        """按 frame() 缓存的状态盖印(委托 ink_paint; 语义同旧 InkWave.paint)。

        前提: cr 的用户空间即 420×150 逻辑画布, pixel_scale = 每逻辑像素
        的设备像素数。local 透传 ink_paint: True 时各粒(含飞墨)按 shade
        取墨色(0 黑 .. 1 白连续渐变值, colorize 维护; None 回落全局
        dark 色), False 全体单色(同旧)。单帧故障由调用方吞掉; 本方法
        不改模型状态。
        """
        if self._life == _IDLE or pixel_scale is None or pixel_scale <= 0.0:
            return
        ink_paint.paint(cr, dark, pixel_scale, self.particles, self.spray,
                        self._blend, local=local)

    # ------------------------------------------------------------ 内部
    def _pump(self, now):
        """时间窗锚定与淡出收尾(纯数学, 不动粒子)。"""
        if now is None:
            return
        life = self._life
        if life == _IDLE:
            return
        if life in (_SCATTERED, _FADING) and self._release_at is None:
            self._release_at = now
        if life == _FADING:
            if self._fade_at is None:
                self._fade_at = now
            if now >= self._fade_at + _FADE_SEC:
                self._life = _IDLE
                self._vis = 0

    def _reseed(self):
        """Begin 的粒子重播种(C# 111-127; x/y 不重置以保持连续, 取色状态随重录清空)。"""
        rand = self._rng.random
        for i, p in enumerate(self.particles):
            kind = p.kind
            if kind == 4:
                p.u = rand()
            else:
                p.u = (i - _KIND_START[kind] + rand()) / _KIND_SPAN[kind]
            p.phase = _TWO_PI * rand()
            p.phi = _TWO_PI * rand()
            p.drift = 0.6 + 0.8 * rand()
            p.freedom = rand() ** (1.0 if kind == 4 else 2.8)
            p.tone = 0.45 + 0.55 * rand()
            p.offset = rand() + rand() - 1.0
            p.fade_wait = 0.18 * rand()
            p.fade_span = 0.84 + 0.08 * rand()
            p.vx = p.vy = 0.0
            p.shade = p.shade_target = None   # 重录重置所有粒子取色

    def _burst(self, now, accent):
        """重音飞墨: 从当前主峰泼出一簇墨滴(池复用; C# Burst 236-248)。"""
        remaining = 7 + int(12.0 * accent)
        rand = self._rng.random
        crest = self.ridge.crest
        ridge_curve = self.ridge.curves[0]
        for s in self.spray:
            if remaining <= 0:
                break
            if s.fade_span > 0.0:
                continue
            u = _unit(crest + 0.15 * (rand() - 0.5))
            s.x = _CORE_LEFT + _CORE_W * u
            s.y = _sample(ridge_curve, u)
            s.vx = rand() * 100.0 - 40.0
            s.vy = -35.0 - rand() * 75.0
            s.phase = now                     # 复用为出生时刻
            s.alpha = 0.7
            s.shade = s.shade_target = None   # 新生滴不带旧色, 待 colorize 取
            s.fade_wait = 0.18 * rand()
            s.fade_span = 0.45 + 0.15 * rand()
            remaining -= 1

    def _advance(self, now, dt, hits):
        """粒子与飞墨的帧内推进(C# Move 250-365, 不含光栅)。"""
        live = self._life == _LIVE
        fading = self._life == _FADING
        sin_ = math.sin
        cos_ = math.cos
        pi_ = math.pi

        # ---- 帧内常量 ----
        release_at = self._release_at
        fade_at = self._fade_at
        if live:
            age = 0.0
        else:
            age = now - release_at
            if age < 0.0:
                age = 0.0
        if fading:
            # 淡出期速度惯性积分(C# coast), 散开混合冻结在淡出起始值。
            fade_age = now - fade_at
            step = dt if dt < fade_age else fade_age
            coast = math.exp(-2.8 * fade_age) \
                * (math.exp(2.8 * step) - 1.0) / 2.8
            cap = fade_at - release_at
            if cap < 0.0:
                cap = 0.0
            src = age if age < cap else cap
        else:
            fade_age = 0.0
            coast = 0.0
            src = age
        blend = _unit(src / _DETACH)
        blend = blend * blend * (3.0 - 2.0 * blend)
        self._blend = blend
        spread = _DIFFUSE * (24.0 + 54.0 * self._release_level) \
            * math.exp(-age * 2.4)
        damping = math.exp(-dt * 6.5)

        if live:
            r = self.ridge
            gather = r.gather
            vol = r.vol
            t = r.flow
            roll = r.roll
            curves = r.curves
            main_curve = curves[0]
            follow = 1.0 - math.exp(-(9.7 + 28.3 * gather) * dt)
            # 平流: 各带按自己载波的行进方向与倍率随 omega 漂移(C# 284)。
            sway_dt = _SWAY_GAIN * 1.4 * r.omega * dt
            adv = tuple(sway_dt * base for base in _KIND_ADV_BASE)
            roll_gate = _unit(vol * 2.5)
            radius_scale = (13.0 + 4.0 * vol) * roll_gate
            wave_opa = 0.24 + 0.31 * gather + 0.35 * vol
            mist_opa = 0.13 + 0.24 * vol
            mist_off = 22.0 * _DIFFUSE * (0.5 + 0.5 * vol)
            band_gain = _DIFFUSE * 0.88
            stagger = _KIND_STAGGER
            off_scale = _KIND_OFF_SCALE
            sub_mul = _KIND_SUB_MUL
            curve_ix = _KIND_CURVE

        vis = 0
        vis_min = _VIS_MIN
        grid_w = _GRID_W
        hits_on = hits is not None
        for p in self.particles:
            phase = p.phase + now * p.drift
            if live:
                kind = p.kind
                u = p.u + adv[kind]
                if u < 0.0:                    # 漂移在零不透明度画布边回绕
                    u += 1.0
                    p.x += _CORE_W
                elif u >= 1.0:
                    u -= 1.0
                    p.x -= _CORE_W
                p.u = u
                wander = (1.0 - gather) * p.freedom
                # 独立采样于 u; 整条墨带在错相椭圆上滚转(C# 292-298)。
                turn = 13.6 * (u - 0.5) - roll + stagger[kind]
                sin_t = sin_(turn)
                cos_t = cos_(turn)
                edge = u if u < 1.0 - u else 1.0 - u
                e6 = 6.0 * edge
                if e6 > 1.0:
                    e6 = 1.0
                radius = radius_scale * e6
                sin_p = sin_(phase)
                cos_p = cos_(phase)
                if kind == 4:
                    off = p.offset * mist_off * (0.84 + 0.16 * sin_(phase * 3.0))
                    curve = main_curve
                    opacity = mist_opa * (1.0 - 0.6 * abs(p.offset))
                else:
                    env = 0.45 + 0.55 * sin_(pi_ * u)
                    off = (p.offset * off_scale[kind]
                           + 1.3 * sin_(17.0 * u + p.phi + t)) \
                        * band_gain * env
                    curve = curves[curve_ix[kind]]
                    e13 = 13.0 * edge
                    if e13 > 1.0:
                        e13 = 1.0
                    opacity = wave_opa * (1.0 - 0.68 * abs(p.offset)) \
                        * e13 * sub_mul[kind]
                e5 = 5.0 * edge
                if e5 > 1.0:
                    e5 = 1.0
                opacity *= e5
                # 椭圆近弯投影聚墨(C# 321)。
                opacity *= 0.88 - 0.18 * sin_t * roll_gate
                dx = (_CORE_LEFT + _CORE_W * u + radius * cos_t
                      + (2.0 + 6.0 * wander) * cos_p - p.x) * follow
                # C# Sample 内联(193 点线性插值)。
                sx = 192.0 * u
                si = int(sx)
                if si > 191:
                    si = 191
                cy = curve[si] + (curve[si + 1] - curve[si]) * (sx - si)
                dy = (cy + off + radius * 0.81 * sin_t
                      + 5.0 * wander * sin_p - p.y) * follow
                p.x += dx
                p.y += dy
                if dt > 0.0:
                    vx = dx / dt
                    if vx < -90.0:
                        vx = -90.0
                    elif vx > 90.0:
                        vx = 90.0
                    p.vx = vx
                    vy = dy / dt
                    if vy < -120.0:
                        vy = -120.0
                    elif vy > 120.0:
                        vy = 120.0
                    p.vy = vy
                p.alpha = p.tone * opacity * (1.0 - 0.46 * wander)
            else:
                # 脱离后沿惯性滑行, 淡出期冻结漂移并按 coast 滑行。
                if not fading:
                    radius = spread * (0.3 + p.freedom)
                    p.vx *= damping
                    p.vy *= damping
                    p.drift_x = p.vx + radius * cos_(p.phase) \
                        + 4.0 * cos_(phase)
                    p.drift_y = p.vy + radius * sin_(p.phase) \
                        + 5.0 * sin_(phase)
                step = coast if fading else dt
                p.x += step * p.drift_x
                p.y += step * p.drift_y
                p.alpha = p.start_alpha * (1.0 - blend) \
                    + p.tone * 0.27 * blend
            if fading:
                # 淡出保持各自末速度并独立缓降(C# 338-343)。
                fp = (fade_age - p.fade_wait) / p.fade_span
                if fp < 0.0:
                    fp = 0.0
                elif fp > 1.0:
                    fp = 1.0
                p.alpha *= 1.0 - fp * fp * (3.0 - 2.0 * fp)
            a = p.alpha
            if a >= vis_min:
                vis += 1
                if hits_on:
                    x = p.x
                    y = p.y
                    if 0.0 <= x < CANVAS_W and 0.0 <= y < CANVAS_H:
                        hits[(int(y) // _HIT_BLOCK) * grid_w
                             + (int(x) // _HIT_BLOCK)] = 1

        # ---- 飞墨弹道(C# 347-364) ----
        for s in self.spray:
            if s.fade_span <= 0.0:
                continue
            if now - s.phase >= _SPRAY_LIFE:
                s.x = s.y = s.vx = s.vy = 0.0
                s.alpha = s.fade_wait = s.fade_span = 0.0
                continue
            step = coast if fading else dt
            s.x += s.vx * step
            s.y += s.vy * step
            if not fading:
                s.vy += _SPRAY_GRAVITY * dt
            life_ = now - s.phase
            a = 0.55 * _unit(1.0 - life_ / _SPRAY_LIFE) \
                * _unit(life_ / _SPRAY_IN)
            if fading:
                fp = (fade_age - s.fade_wait) / s.fade_span
                if fp < 0.0:
                    fp = 0.0
                elif fp > 1.0:
                    fp = 1.0
                a *= 1.0 - fp * fp * (3.0 - 2.0 * fp)
            s.alpha = a
            if a >= vis_min:
                vis += 1
                if hits_on:
                    x = s.x
                    y = s.y
                    if 0.0 <= x < CANVAS_W and 0.0 <= y < CANVAS_H:
                        hits[(int(y) // _HIT_BLOCK) * grid_w
                             + (int(x) // _HIT_BLOCK)] = 1
        self._vis = vis
