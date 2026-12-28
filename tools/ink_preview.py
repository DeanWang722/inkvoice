#!/usr/bin/env python3
"""离屏水墨浮窗预览: 同源合成音量驱动 InkHud, 输出透明 PNG。

- 不录音、不联网、不弹窗: InkHud 以 show_window=False 构造, 只走
  render_to_surface 离屏路径(无 GTK 窗口, 无需显示器)。
- 电平/节奏/重音逐式对齐 windows/VoiceHud.cs SamplePreview: 包络×
  音节脉冲×0.27, 每 3 秒于 2.18 秒后停顿 0.82 秒。直接启用 ink_hud
  的同源预览采样分支(设 _pv_t0/_preview 两个内部字段, 侵入度与旧版
  读 hud._t_now 相当); 上游字段改名则报渲染异常退出, 不静默失真。
- 时间线演示 录音(两轮"说话 2.18s -> 停顿 0.82s"周期) -> 识别(2.2s,
  同 _PREVIEW_THINK) -> 成功淡出(里程碑 +0.45/+0.85, 终点 +1.16 >
  InkWave FadeTime 1.10, 墨迹必尽), 另附浅色主题 + 2 倍缩放两帧
  (覆盖 HiDPI pattern 矩阵渲染路径); PNG 全部输出到
  /tmp/opencode/ink-preview/(只新建/覆盖, 不清理旧文件)。
- 每帧以 1/60 s 步进驱动, 命中采样点才落盘; coverage = alpha>0 的
  像素数, 用于关键帧可见性自检(成帧须 >=500, 淡出终点须 <500)。
- 退出码: 0 = 通过; 2 = 关键帧墨迹缺失/文件异常; 3 = 渲染异常。
"""
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from ink_hud import InkHud  # noqa: E402

OUT_DIR = Path("/tmp/opencode/ink-preview")
STEP = 1.0 / 60.0
W, H = 420, 150
FADE_TIME = 1.10          # 同 windows/InkWave.cs FadeTime(每粒等待+跨度 <= 1.10)


def coverage(surf):
    """统计 alpha>0 的像素数; 读不到像素返回 -1(仅诊断, 不作判据)。"""
    try:
        data = surf.get_data()
    except Exception:
        return -1
    n = 0
    for i in range(3, len(data), 4):
        if data[i]:
            n += 1
    return n


def segment(hud, t, until, marks, written, size=(W, H)):
    """从 t 以 1/60 s 推进到 until, 命中 marks 采样点时落盘 PNG。"""
    half = STEP / 2.0
    index = 0
    w, h = size
    while t < until - 1e-9:
        surf = hud.render_to_surface(w, h, t)
        if index < len(marks) and t + half >= marks[index][0]:
            name = marks[index][1]
            index += 1
            path = OUT_DIR / (name + ".png")
            surf.write_to_png(str(path))
            written.append((path, coverage(surf)))
        t += STEP
    return t


def main():
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    written = []
    try:
        hud = InkHud(get_level=None, position_store=None, show_window=False)
        # 启用 ink_hud 同源预览采样(×0.27、每 3s 于 2.18s 后停顿, 节奏/
        # 重音同源慢波): _pv_t0=0 使合成时基等于离屏显式时间 t; 字段缺失
        # (上游改名)时立即报错, 避免静默退化为零电平演示。
        if not hasattr(hud, "_preview") or not hasattr(hud, "_pv_t0"):
            raise RuntimeError("ink_hud 预览内部字段缺失, 无法同源驱动")
        hud._pv_t0 = 0.0
        hud._preview = {"stage": 0, "deadline": None}
        hud.set_theme("dark")
        hud.recording()
        t = segment(hud, 0.0, 6.35, [
            (0.06, "ink-01-recording-assemble"),
            (0.50, "ink-02-recording-formed"),
            (2.55, "ink-03-pause-drift"),
            (3.30, "ink-04-resume-wave"),
            (5.55, "ink-05-pause-drift-again"),
            (6.30, "ink-06-recording-end"),
        ], written)
        hud.transcribing()
        t = segment(hud, t, t + 2.2, [
            (t + 0.16, "ink-07-scatter-detach"),
            (t + 0.80, "ink-08-cloud-swirl"),
            (t + 1.90, "ink-09-cloud-wait"),
        ], written)
        hud.success()
        segment(hud, t, t + 1.25, [
            (t + 0.45, "ink-10-fade-half"),
            (t + 0.85, "ink-11-fade-thin"),
            (t + FADE_TIME + 0.06, "ink-12-fade-gone"),
        ], written)
        # 浅色主题 + 2 倍缩放(覆盖 pattern 矩阵的 HiDPI 渲染路径)
        hud.set_theme("light")
        hud.recording()
        t2 = segment(hud, 0.0, 1.6, [(0.95, "ink-13-light-wave")],
                     written, size=(840, 300))
        hud.transcribing()
        segment(hud, t2, t2 + 1.1, [(t2 + 0.75, "ink-14-light-cloud")],
                written, size=(840, 300))
    except Exception as exc:
        print("渲染异常:", exc, file=sys.stderr)
        return 3

    problems = []
    for path, cov in written:
        if not path.exists() or path.stat().st_size == 0:
            problems.append("空文件: %s" % path.name)
    for path, cov in written:
        name = path.name
        if name.startswith(("ink-02", "ink-03", "ink-04", "ink-05",
                            "ink-06", "ink-08", "ink-09", "ink-13",
                            "ink-14")) and cov < 500:
            problems.append("墨迹缺失: %s coverage=%d" % (name, cov))
        if name.startswith("ink-12") and cov > 500:
            problems.append("淡出未完成: %s coverage=%d" % (name, cov))
    if len(written) < 10:
        problems.append("PNG 数量不足: %d" % len(written))

    for path, cov in written:
        print("%s  coverage=%d" % (path, cov))
    if problems:
        for p in problems:
            print("FAIL", p, file=sys.stderr)
        return 2
    print("OK: %d 张透明 PNG -> %s" % (len(written), OUT_DIR))
    return 0


if __name__ == "__main__":
    sys.exit(main())
