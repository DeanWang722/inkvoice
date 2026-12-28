#!/usr/bin/python3
"""install-ubuntu.py — 升级本机既有墨流听写服务：dist ELF 产物 → 独立版本目录热切换。

用法：python3 scripts/install-ubuntu.py [--label 名称] [--timeout 秒] [--dry-run]

- 源固定 <仓库>/dist/inkvoice/（可执行 ELF `inkvoice` + `_internal/`），
  连同软链原样复制到 ~/.local/opt/inkvoice-versions/<label>/（默认时间戳，
  已存在即拒绝）。仅升级：本机 unit 不存在即退出，基础 unit 文件不改。
- drop-in ~/.config/systemd/user/inkvoice.service.d/50-version.conf 与菜单
  ~/.local/share/applications/inkvoice.desktop 的 Exec 均直调版本目录 ELF
  （菜单动作含百炼 Bailian/DeepSeek/Export/Microphone/Restore），不依赖 main.py。
- 菜单/unit/drop-in 先备份到 ~/.local/state/inkvoice/install-backups/
  <时间戳>/；daemon-reload 后仅 restart 一次验活（active 且 NRestarts=0，默认
  25s）；失败自动回滚并恢复旧服务。手动回退：rm <drop-in> 后 reload + restart。
- ~/.local/bin/ptt-log 与仓库 ptt-log 逐字节一致且非软链时：一并备份、快照并
  改指新版本 _internal/pttlog.py（含 silence 统计，保持执行位）；缺失/自定义/
  软链一律跳过，回滚同样还原 ptt-log。
- 不删数据、不改密钥、不抓取也不输出 journal；除回滚删本轮新建入口文件外
  无任何删除。退出码 0/1/2 = 成功/失败已回滚/参数或环境错。
"""

import argparse, os, re, shutil, subprocess, sys, time
from datetime import datetime
from pathlib import Path

UNIT = "inkvoice.service"
SRC = Path(__file__).resolve().parent.parent / "dist" / "inkvoice"
HOME = Path.home()
UNIT_FILE = HOME / ".config/systemd/user" / UNIT
DROPIN = HOME / ".config/systemd/user" / (UNIT + ".d") / "50-version.conf"
VERSIONS = HOME / ".local/opt/inkvoice-versions"
DESKTOP = HOME / ".local/share/applications/inkvoice.desktop"
BACKUPS = HOME / ".local/state/inkvoice/install-backups"
PTTLOG_BIN = HOME / ".local/bin/ptt-log"
REPO_PTTLOG = SRC.parent.parent / "ptt-log"
LABEL_RE = re.compile(r"[A-Za-z0-9][A-Za-z0-9._+-]{0,63}")
ACTIONS = (("Bailian", "设置阿里云百炼密钥", "--bailian"),
           ("DeepSeek", "设置 DeepSeek 密钥", "--deepseek"),
           ("Export", "导出加密迁移包和查看口令", "--export"),
           ("Microphone", "选择麦克风", "--microphone"),
           ("Restore", "恢复 OpenWhispr 快捷键", "--restore"))

def log(msg):
    print("[install-ubuntu] " + msg)

def sc(*args):
    return subprocess.run(["systemctl", "--user", *args], capture_output=True, text=True)

def desktop_text(elf):
    head = ("[Desktop Entry]\nName=墨流听写设置\n"
            "Comment=设置听写快捷键、浮窗和麦克风，查看今日用量\n"
            f"Exec={elf} --dashboard\nType=Application\n"
            "Icon=audio-input-microphone\nCategories=Utility;\nTerminal=false\n"
            f"Actions={';'.join(a for a, _, _ in ACTIONS)};\n")
    return head + "".join(f"\n[Desktop Action {a}]\nName={n}\nExec={elf} {o}\n"
                          for a, n, o in ACTIONS)

def pttlog_plan(vdir):
    """~/.local/bin/ptt-log 与仓库 ptt-log 逐字节一致且非软链时，返回改指
    新版本 _internal/pttlog.py 的文本；缺失/自定义/软链/结构变化一律 None。"""
    if (not REPO_PTTLOG.is_file() or not PTTLOG_BIN.is_file() or PTTLOG_BIN.is_symlink()
            or PTTLOG_BIN.read_bytes() != REPO_PTTLOG.read_bytes()):
        return None
    text = REPO_PTTLOG.read_text(encoding="utf-8")
    old = '"$HOME/.local/opt/inkvoice/pttlog.py"'
    return text.replace(old, f'"{vdir}/_internal/pttlog.py"') if old in text else None

def backup(stamp, extra=()):
    root = BACKUPS / stamp
    made = []
    for src in (DESKTOP, UNIT_FILE, DROPIN, *extra):
        if src.is_file():
            root.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src, root / src.name)
            made.append(str(src))
    if made:
        (root / "MANIFEST.txt").write_text("\n".join(made) + "\n", encoding="utf-8")
    return root if made else None

def rollback(snap, was_active, reload_and_restart):
    for path, saved in snap.items():
        if saved is None:
            path.unlink(missing_ok=True)
        else:
            path.parent.mkdir(parents=True, exist_ok=True); path.write_bytes(saved[0]); os.chmod(path, saved[1])
    if reload_and_restart:
        sc("daemon-reload")
        if was_active:
            sc("restart", UNIT)

def verify(timeout):
    if sc("restart", UNIT).returncode != 0:
        return False
    deadline = time.monotonic() + timeout
    while True:
        state = sc("is-active", UNIT).stdout.strip()
        if state == "active":
            return sc("show", UNIT, "--property=NRestarts", "--value").stdout.strip() in ("", "0")
        if state in ("failed", "inactive") or time.monotonic() >= deadline:
            return False
        time.sleep(1.0)

def parse_args():
    p = argparse.ArgumentParser(description="升级本机既有墨流听写服务（ELF 产物热切换）。")
    p.add_argument("--label", help="版本目录名，默认时间戳")
    p.add_argument("--timeout", type=float, default=25.0, help="验活等待秒数，须 >15")
    p.add_argument("--dry-run", action="store_true", help="只打印计划，不改动任何文件")
    a = p.parse_args()
    if a.timeout <= 15 or (a.label and not LABEL_RE.fullmatch(a.label.strip())):
        p.error("--timeout 须大于 15；--label 仅限字母数字与 ._+-（<=64 字符）")
    return a

def main():
    args = parse_args()
    if os.geteuid() == 0 or shutil.which("systemctl") is None:
        log("错误：请在普通用户的本机图形会话内运行（需要 systemctl --user）。")
        return 2
    elf_src = SRC / "inkvoice"
    if not (elf_src.is_file() and os.access(elf_src, os.X_OK) and (SRC / "_internal").is_dir()):
        log(f"错误：源不完整：需 {SRC}/inkvoice（可执行 ELF）与 _internal/")
        return 2
    if not UNIT_FILE.is_file():
        log(f"错误：本机无 {UNIT_FILE}；本脚本仅升级既有服务，不做新装。")
        return 2
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    vdir = VERSIONS / ((args.label or "").strip() or stamp)
    elf = vdir / "inkvoice"
    ptt_new = pttlog_plan(vdir)
    if PTTLOG_BIN.exists() and not ptt_new:
        log("提示：~/.local/bin/ptt-log 与仓库 ptt-log 不一致或为软链，跳过不改。")
    if args.dry_run:
        log(f"计划：{SRC} -> {vdir}（连同软链原样复制，不覆盖已存在目录）")
        log(f"drop-in 与菜单 Exec 均直调 {elf}（菜单动作含百炼，不依赖 main.py）")
        log(f"备份 -> {BACKUPS}/{stamp}/；reload 后 restart 一次，验活 {args.timeout:.0f}s")
        if ptt_new:
            log(f"ptt-log：一并备份并改指 {vdir}/_internal/pttlog.py（含 silence 统计，保持执行位）")
        return 0
    if vdir.exists():
        log(f"错误：版本目录已存在：{vdir}，请换 --label 重试。")
        return 1
    snap = {p: (p.read_bytes(), os.stat(p).st_mode & 0o777) if p.is_file() else None
            for p in (DESKTOP, DROPIN) + ((PTTLOG_BIN,) if ptt_new else ())}
    was_active = sc("is-active", UNIT).stdout.strip() == "active"
    log(f"已备份现有菜单/服务入口 -> {backup(stamp, (PTTLOG_BIN,) if ptt_new else ())}")
    touched = False
    try:
        shutil.copytree(SRC, vdir, symlinks=True)
        elf.chmod(0o755)
        touched = True
        DROPIN.parent.mkdir(parents=True, exist_ok=True)
        DROPIN.write_text(f"# install-ubuntu.py {stamp} -> {vdir.name}\n"
                          "[Service]\nExecStart=\n"
                          f"ExecStart={elf}\n")
        DESKTOP.parent.mkdir(parents=True, exist_ok=True)
        DESKTOP.write_text(desktop_text(elf), encoding="utf-8")
        if ptt_new and (vdir / "_internal" / "pttlog.py").is_file():
            PTTLOG_BIN.write_text(ptt_new, encoding="utf-8")
            os.chmod(PTTLOG_BIN, (snap.get(PTTLOG_BIN) or (None, 0o755))[1])
            log(f"已更新 ptt-log -> {vdir}/_internal/pttlog.py（保持执行位）")
        elif ptt_new:
            log("提示：新版本缺 _internal/pttlog.py，ptt-log 保持原样。")
        if sc("daemon-reload").returncode != 0:
            raise RuntimeError("daemon-reload 失败")
        if not verify(args.timeout):
            raise RuntimeError(f"restart 后 {args.timeout:.0f}s 内未稳定 active")
        log(f"验活通过：{UNIT} 正运行 {vdir.name}")
    except (RuntimeError, OSError) as exc:
        log(f"错误：{exc}，自动回滚……")
        rollback(snap, was_active, touched)
        log(f"已回滚到安装前入口；失败版本目录保留供排查：{vdir}")
        return 1
    except KeyboardInterrupt:
        rollback(snap, was_active, touched)
        return 1
    log(f"安装成功：{vdir}")
    log(f"手动回退：rm {DROPIN} && systemctl --user daemon-reload && systemctl --user restart {UNIT}")
    return 0

if __name__ == "__main__":
    sys.exit(main())
