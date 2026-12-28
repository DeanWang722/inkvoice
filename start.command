#!/bin/sh
# 墨流听写启动脚本（macOS 双击入口）
# 默认运行 setup.py；任何参数（如 --settings）都会原样传给 setup.py。
SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd) || {
    printf '错误：无法定位启动脚本所在目录。\n' >&2
    exit 1
}
[ -f "$SCRIPT_DIR/start.sh" ] || {
    printf '错误：未找到 start.sh，请确认项目文件完整。\n' >&2
    exit 1
}
exec /bin/sh "$SCRIPT_DIR/start.sh" "$@"
