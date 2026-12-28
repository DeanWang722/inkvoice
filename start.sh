#!/bin/sh
# 墨流听写启动脚本（Linux / macOS 通用）
# 默认运行 setup.py；任何参数（如 --settings）都会原样传给 setup.py。
set -u

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd) || {
    printf '错误：无法定位启动脚本所在目录。\n' >&2
    exit 1
}
cd "$SCRIPT_DIR" || {
    printf '错误：无法进入项目目录：%s\n' "$SCRIPT_DIR" >&2
    exit 1
}

VENV_DIR="$SCRIPT_DIR/.venv"
VENV_PY="$VENV_DIR/bin/python"
REQ_FILE="$SCRIPT_DIR/requirements.txt"
SETUP_PY="$SCRIPT_DIR/setup.py"
MARKER="$VENV_DIR/.deps-installed"

fail() {
    printf '错误：%s\n' "$*" >&2
    exit 1
}

version_ok() {
    "$1" -c 'import sys; raise SystemExit(0 if (3, 10) <= sys.version_info[:2] <= (3, 13) else 1)' >/dev/null 2>&1
}

check_tk() {
    "$1" -c 'import tkinter' >/dev/null 2>&1 || fail "当前 Python 缺少 tkinter 图形界面组件。Linux（Debian/Ubuntu）请执行：sudo apt install python3-tk（Fedora：sudo dnf install python3-tkinter）；macOS 请安装与 Python 版本对应的 python-tk（如 brew install python-tk@3.12）或使用 python.org 官方安装包；安装后重新运行。"
}

PY=""

if [ -e "$VENV_DIR" ]; then
    [ -x "$VENV_PY" ] || fail "检测到不完整的虚拟环境 .venv（缺少 bin/python）。请删除项目目录下的 .venv 后重试。"
    version_ok "$VENV_PY" || fail "现有虚拟环境 .venv 的 Python 版本不在 3.10-3.13 范围内。请删除项目目录下的 .venv 后重试。"
    PY="$VENV_PY"
else
    for cand in python3.12 python3.11 python3.13 python3.10 python3 python; do
        if command -v "$cand" >/dev/null 2>&1 && version_ok "$cand"; then
            PY=$(command -v "$cand")
            break
        fi
    done
    [ -n "$PY" ] || fail "未找到可用的 Python 3.10-3.13。请先安装受支持的 Python（Linux 可使用系统包管理器，macOS 建议使用 python.org 官方安装包），安装后重新运行。"
fi

check_tk "$PY"

if [ ! -x "$VENV_PY" ]; then
    printf '首次运行：正在创建独立虚拟环境 .venv ...\n'
    if ! "$PY" -m venv "$VENV_DIR"; then
        fail "创建虚拟环境失败。Debian/Ubuntu 请先执行 sudo apt install python3-venv，并确认项目目录可写；修复后重试。"
    fi
    [ -x "$VENV_PY" ] || fail "创建虚拟环境后未找到 bin/python，请检查 Python 安装是否完整。"
    PY="$VENV_PY"
    check_tk "$PY"
fi

need_install=0
if [ ! -f "$MARKER" ]; then
    need_install=1
elif ! "$PY" -c 'import importlib.metadata as m; [m.version(n) for n in ("cryptography", "keyring", "pynput", "sounddevice", "pyperclip")]' >/dev/null 2>&1; then
    need_install=1
fi

if [ "$need_install" -eq 1 ]; then
    [ -f "$REQ_FILE" ] || fail "未找到 requirements.txt，无法安装运行依赖。请确认项目文件完整后重试。"
    printf '首次运行：正在安装运行依赖（cryptography、keyring、pynput、sounddevice、pyperclip）...\n'
    if ! "$PY" -m pip --version >/dev/null 2>&1; then
        if ! "$PY" -m ensurepip --upgrade >/dev/null 2>&1; then
            fail "虚拟环境缺少 pip，无法安装依赖。请重新安装 Python（确保包含 ensurepip），或删除 .venv 后重试。"
        fi
    fi
    if ! "$PY" -m pip install --disable-pip-version-check --no-input -r "$REQ_FILE"; then
        fail "运行依赖安装失败，请检查网络连接或代理设置后重试。也可手动执行：\"$PY\" -m pip install -r \"$REQ_FILE\""
    fi
    : > "$MARKER" 2>/dev/null || true
fi

[ -f "$SETUP_PY" ] || fail "未找到 setup.py，请确认项目文件完整后重试。"

"$PY" "$SETUP_PY" "$@"
status=$?
if [ "$status" -eq 130 ] || [ "$status" -eq 143 ]; then
    printf '已取消。\n' >&2
    exit "$status"
fi
if [ "$status" -ne 0 ]; then
    printf '错误：setup.py 异常退出（退出码 %s）。\n' "$status" >&2
    exit "$status"
fi
exit 0
