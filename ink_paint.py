"""ink_paint —— 墨浪软墨粒子 cairo 盖印, 移植 windows/InkWave.cs:345-414。

paint() 把两群粒子逐点盖印进已就绪的 cairo 上下文, 复刻 InkWave.cs 的
Stamp(windows/InkWave.cs:368-387)语义:

    * 墨带粒子半径 1.45 + .68*blend(InkWave.cs:345), 飞墨半径 1.35
      (InkWave.cs:363), 设备半径下限 1.16(InkWave.cs:374);
    * 软核轮廓 k = 1 - d²/r², 盖印强度 alpha*k²(InkWave.cs:380-384):
      k 在 d=r 处连续归零, 轮廓外再留一圈透明像素给双线性插值, 任何
      落点都不出硬圆边;
    * 画布边缘羽化(InkWave.cs:371-372): 水平 28px(EdgeFeather)、上下
      9px 线性衰减, 墨不贴边、不出界;
    * 透明度 < .012 不盖印(InkWave.cs:370); 羽化后不足 .012 的直接跳过
      (中心贡献 ≤2/255, 不可见, 顺带省掉画布外的空盖);
    * 合成一律 source-over, alpha 只增不减 —— 重叠永不下穿(无孔);
      手动模式(local=False)全体共享一色, 颜色通道与 InkWave.cs:385 的
      单色预乘逐点一致: dark=True 白墨(255), 否则近黑(6)(InkWave.cs:397)。

契约(同 ink_hud.InkWave.paint, 调用方负责逐帧吞异常):
    cr           已缩放的 cairo 上下文: 用户空间即 420×150 逻辑画布
                 (调用方自行 translate/scale); 本模块不改 CTM、不动 clip;
    pixel_scale  每逻辑像素的设备像素数, 必须等于 cr 当前 CTM 的缩放。
                 精灵按设备像素烘焙, 经 pattern 矩阵 1:1 对到设备像素
                 (分数落点交给双线性滤波), HiDPI 不发虚; 半径按 1/4 设备
                 像素量化缓存, 缓存超上限整清重建(代价毫秒级);
    particles    墨带粒子序列, 元素属性 x, y, alpha(画布坐标 / 0..1);
    spray        飞墨粒子序列, 元素属性同上, 可传 None;
    blend        脱离混合进度 0..1(InkWave.cs:265-266), 只放大墨带半径;
    local        True = 本地模式: 墨带与飞墨逐粒读 p.shade(0 黑 .. 1 白),
                 量化 9 级(0, 1/8, .., 1)缓存软墨精灵高效盖印 —— 惰性烘焙,
                 相邻同档不重设 source; 门限/羽化/两群先后与群内顺序、落点
                 与合成逐点同手动模式(异色 source-over 顺序敏感, 不按档
                 重排); 缺 shade 属性(或 None)的粒子回退 dark 主题档。
                 False(默认) = 手动模式, 全体共色, 与旧版完全一致。

cairo 绑定缺失时模块仍可导入, paint() 抛 RuntimeError。
"""

from __future__ import annotations

__all__ = ["paint"]

try:
    import cairo as _cairo
except Exception:                                            # pycairo 缺失
    try:
        from gi.repository import cairo as _cairo           # gir1.2-cairo 兜底
    except Exception:
        _cairo = None

# ------------------------------------------------------------ InkWave.cs 常量
CANVAS_W = 420.0            # InkWave.cs:32 CanvasWidth
CANVAS_H = 150.0            # InkWave.cs:32 CanvasHeight
_EDGE_X = 28.0              # InkWave.cs:33 EdgeFeather(水平羽化宽)
_EDGE_Y = 9.0               # InkWave.cs:372 /9(上下羽化高)
_ALPHA_CUT = 0.012          # InkWave.cs:370 盖印透明度下限
_R_MIN = 1.16               # InkWave.cs:374 设备半径下限
_R_BODY = 1.45              # InkWave.cs:345 墨带粒子基础半径
_R_BLEND = 0.68             # InkWave.cs:345 .68 * blend 半径增量
_R_SPRAY = 1.35             # InkWave.cs:363 飞墨半径
_INK_RGB = ((1.0, 1.0, 1.0), (6.0 / 255.0,) * 3)   # dark?255:6(InkWave.cs:397)
# 本地模式 9 级墨色档: 档 0 = 黑墨(6/255), 档 8 = 白墨(255), 两端与手动
# 模式同色; 中间档单通道线性插值(三通道同值, 同 InkWave.cs:397 单色)。
_SHADE_RGB = tuple(
    _INK_RGB[1] if lv == 0 else
    _INK_RGB[0] if lv == 8 else
    ((_INK_RGB[1][0] + (_INK_RGB[0][0] - _INK_RGB[1][0]) * (lv / 8.0),) * 3)
    for lv in range(9))
_Q = 4                      # 半径量化步长(1/4 设备像素, 控缓存规模)
_CACHE_LIMIT = 144          # 精灵缓存上限(9 墨色档 × 量化半径; 超限整清,
                            # 重建毫秒级)

_dots = {}                  # (墨色档 0黑..8白, 量化半径) -> (ImageSurface, half)


def _unit(v):
    """InkWave.cs:157 Unit(): NaN/负 -> 0, 超 1 -> 1。"""
    if v != v or v < 0.0:
        return 0.0
    return 1.0 if v > 1.0 else v


def _dot(level, r_px):
    """按 (墨色档, 量化设备半径) 取缓存精灵。

    墨色档 0..8: 0 = 黑墨、8 = 白墨, 手动模式只落这两档(与旧键
    dark=False/True 同色同精灵); 半径与 _dot_q 同式量化。
    """
    return _dot_q(level, int(round(max(_R_MIN, r_px) * _Q)))


def _dot_q(level, q):
    """按 (墨色档 0..8, 量化设备半径档) 缓存软点精灵。

    精灵逐像素强度 = k², k = 1 - d²/r², 与 InkWave.cs:380-384 的采样
    完全同式(免开方); d >= r 一律透明, half = int(r)+1 多出的一圈透明
    像素是双线性插值的衬边 —— 分数落点也不出硬边。颜色取 _SHADE_RGB
    对应档(单色)。烘焙走缓存, 每档只发生一次。
    """
    key = (level, q)
    got = _dots.get(key)
    if got is not None:
        return got
    if len(_dots) >= _CACHE_LIMIT:
        _dots.clear()
    r = q / _Q
    half = int(r) + 1                      # 中心像素索引 = half
    w = 2 * half + 1
    surf = _cairo.ImageSurface(_cairo.FORMAT_ARGB32, w, w)
    cc = _cairo.Context(surf)
    cc.set_source_rgb(*_SHADE_RGB[level])
    try:
        cc.set_antialias(_cairo.ANTIALIAS_NONE)
    except Exception:
        pass
    inv = 1.0 / (r * r)
    for yy in range(w):
        dy = yy - half
        dy2 = dy * dy
        for xx in range(w):
            k = 1.0 - ((xx - half) ** 2 + dy2) * inv
            if k <= 0.0:
                continue
            a = k * k
            if a < 0.004:                  # <1/255 截断, 同 C# 整型落盘
                continue
            cc.save()
            cc.new_path()
            cc.rectangle(xx, yy, 1.0, 1.0)
            cc.clip()
            cc.paint_with_alpha(a)
            cc.restore()
    out = (surf, half)
    _dots[key] = out
    return out


def _stamp_group(cr, ps, mat, items, dot, inv_fx, inv_fy):
    """一群同半径粒子: 一次 set_source, 逐点 pattern 矩阵平移后盖印。

    精灵像素 1:1 对到设备像素, 中心像素对准粒子落点(同 ink_hud 的
    half + 0.5 约定), 分数位移交给滤波器; 合成是 source-over, 与
    InkWave.cs:383-385 的 alpha 累积公式逐点一致。mat 为 None(老绑定
    无 Matrix)时退化为逐点 set_source_surface, ps=1 仍精确。
    """
    surf, half = dot
    cr.set_source_surface(surf, 0.0, 0.0)
    pat = cr.get_source()
    set_matrix = pat.set_matrix
    set_src = cr.set_source_surface
    paint = cr.paint_with_alpha
    cut = _ALPHA_CUT
    center = half + 0.5                   # 精灵中心像素中心
    for p in items:
        a = p.alpha
        if not a >= cut:                   # 原始下限(InkWave.cs:370, NaN 同滤)
            continue
        x = p.x
        y = p.y
        # 边缘羽化(InkWave.cs:371-372): 出界/贴边自然衰减, NaN 落点归零
        a *= _unit(x * inv_fx) * _unit((CANVAS_W - x) * inv_fx) \
             * _unit((y if y < CANVAS_H - y else CANVAS_H - y) * inv_fy)
        if not a >= cut:                   # 羽化后不足一次盖印(见模块注释)
            continue
        if a > 1.0:
            a = 1.0
        if mat is not None:
            mat.x0 = center - x * ps
            mat.y0 = center - y * ps
            set_matrix(mat)
        else:
            set_src(surf, x - center, y - center)
        paint(a)


def _stamp_local(cr, ps, mat, items, r_px, base_lv, inv_fx, inv_fy):
    """local 模式一群粒子: 逐粒按 p.shade 量化 9 级选缓存精灵盖印。

    透明度门限、边缘羽化、落点/滤波与合成公式与 _stamp_group 逐点一致;
    异色 source-over 不可交换, 故严格保持群内原顺序, 只在相邻两粒换档
    时才重设 source —— 精灵走 _dots 缓存, 档位命中是纯查表(惰性烘焙,
    只烘焙实际出现的档)。缺 shade 属性(或为 None)的粒子回退 base_lv
    (手动模式主题档), 旧粒子源直接可用。
    """
    cut = _ALPHA_CUT
    q = int(round(max(_R_MIN, r_px) * _Q))   # 群半径一次量化(即 _dot_q 键)
    get = _dots.get
    cur = None                              # 当前已设精灵(免重复 set_source)
    surf = half = None
    center = 0.0
    set_matrix = set_src = None
    paint = cr.paint_with_alpha
    for p in items:
        a = p.alpha
        if not a >= cut:                   # 原始下限(InkWave.cs:370, NaN 同滤)
            continue
        x = p.x
        y = p.y
        # 边缘羽化(InkWave.cs:371-372): 出界/贴边自然衰减, NaN 落点归零
        a *= _unit(x * inv_fx) * _unit((CANVAS_W - x) * inv_fx) \
             * _unit((y if y < CANVAS_H - y else CANVAS_H - y) * inv_fy)
        if not a >= cut:                   # 羽化后不足一次盖印(见模块注释)
            continue
        if a > 1.0:
            a = 1.0
        s = getattr(p, "shade", None)
        if s is None:                      # 旧粒子源: 回退手动主题档
            lv = base_lv
        else:
            lv = int(_unit(s) * 8.0 + 0.5)   # 量化 9 级(0 黑 .. 8 白)
            if lv > 8:
                lv = 8
        dot = get((lv, q))
        if dot is None:
            dot = _dot_q(lv, q)
        if dot is not cur:
            cur = dot
            surf, half = dot
            center = half + 0.5             # 精灵中心像素中心
            if mat is not None:
                cr.set_source_surface(surf, 0.0, 0.0)
                set_matrix = cr.get_source().set_matrix
            set_src = cr.set_source_surface
        if mat is not None:
            mat.x0 = center - x * ps
            mat.y0 = center - y * ps
            set_matrix(mat)
        else:
            set_src(surf, x - center, y - center)
        paint(a)


def paint(cr, dark, pixel_scale, particles, spray, blend, local=False):
    """把 particles/spray 两群粒子盖印进 cr(契约见模块 docstring)。"""
    if _cairo is None:
        raise RuntimeError(
            "ink_paint: 无可用 cairo 绑定(pycairo / gi.repository.cairo 均缺失)")
    if cr is None:
        return
    ps = float(pixel_scale)
    if ps != ps or ps <= 0.0:              # NaN/非正缩放: 无法对齐设备像素
        return
    dark = bool(dark)
    blend = _unit(blend)
    inv_fx = 1.0 / _EDGE_X
    inv_fy = 1.0 / _EDGE_Y
    try:
        mat = _cairo.Matrix(ps, 0.0, 0.0, ps, 0.0, 0.0)
    except Exception:
        mat = None                          # 老绑定无 Matrix: 走退化路径
    if local:
        # 本地模式: 逐粒(含飞墨)p.shade 量化 9 级缓存精灵(见 _stamp_local),
        # 缺 shade 的粒子回退手动主题档; 其余语义与手动路径逐点一致。
        base = 8 if dark else 0
        if particles:
            _stamp_local(cr, ps, mat, particles,
                         (_R_BODY + _R_BLEND * blend) * ps, base, inv_fx, inv_fy)
        if spray:
            _stamp_local(cr, ps, mat, spray, _R_SPRAY * ps, base,
                         inv_fx, inv_fy)
        return
    body = _dot(8 if dark else 0, (_R_BODY + _R_BLEND * blend) * ps)
    fly = _dot(8 if dark else 0, _R_SPRAY * ps)
    if particles:
        _stamp_group(cr, ps, mat, particles, body, inv_fx, inv_fy)
    if spray:
        _stamp_group(cr, ps, mat, spray, fly, inv_fx, inv_fy)
