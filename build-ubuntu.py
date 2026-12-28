#!/usr/bin/env python3
"""Ubuntu 冻结打包: PyInstaller onedir 把 main.py 打成 dist/inkvoice/。

用法(任意目录执行都会自动切到本脚本所在目录):
    python3 build-ubuntu.py

关键设计(与 ~/.local/opt/inkvoice 的源码部署保持同一运行时行为):
- onedir, 应用名 inkvoice, 入口 main.py, 保持控制台输出(systemd
  journal 收指标行), 产物 dist/inkvoice/inkvoice。
- .spec 放 build/(--specpath); 数据源与入口一律绝对路径, 产物位置与执行
  时的工作目录无关。
- 排除 gi / cairo: apt 的 PyGObject、pycairo 与 gi 的 Cairo 桥接是带 C
  扩展的系统包, 冻结拷贝不可靠。运行时钩子(build/ubuntu-rthook.py, 每次
  构建重新生成)在入口之前把系统 /usr/lib/python3*/dist-packages 追加回
  sys.path 尾部, 冻结态 import gi / import cairo 命中系统安装(需
  python3-gi / python3-gi-cairo / python3-cairo)。
- 数据文件(全部落到 bundle 数据根, 即冻结态各模块 __file__ 所在目录):
  * native_ds.FILES 的源文件放 "." -- native_ds.export 冻结态仍按
    Path(__file__).parent 读取它们生成迁移包;
  * ~/.local/opt/inkvoice/vendor/gi 中仅 _gi_cairo*.so(Ubuntu Cairo
    桥接扩展; gi/cairo.py 属系统 python3-gi 基础包, 不必随包)以目标目录
    vendor/gi 收录 -- --add-data 的目标是目录, 写到文件名会把 .so 套进
    同名文件夹; ink_hud.py 把 <模块目录>/vendor/gi 追加进 gi.__path__ 的
    约定冻结态原样成立; 目录缺失则跳过并提示, 不阻断构建(此时桥接由系统
    python3-gi-cairo 提供)。
- 显式收集 native_ds / vault(main.py 仅在子命令分支延迟导入), asyncio /
  inspect / pkgutil(依赖链按模块名动态导入, 静态分析不可见)与 optparse
  (系统 gi/_option.py 导入, 但 gi 被排除出分析); 其 cryptography /
  keyring 走常规分析, 构建环境可见即入包, 否则运行时同样经
  dist-packages 兜底。
- 子命令派发已由 linux_ui.launch 在冻结态改用 sys.executable 自身, 无需
  为其打包 main.py 源文件。

systemd / desktop 指向切换与 ~/.local/opt 部署同步不在本脚本范围。
"""

from __future__ import annotations

import ast
import os
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent
BUILD_DIR = ROOT / "build"               # 已在 .gitignore; 放 .spec 与运行钩子
APP_NAME = "inkvoice"
ENTRY = "main.py"
EXCLUDES = ("gi", "cairo")               # 运行时改走系统 dist-packages
# native_ds / vault: __main__ 子命令分支内的延迟导入; asyncio / inspect /
# pkgutil: 依赖链按模块名动态导入, 静态分析不可见; optparse: 系统
# gi/_option.py 导入, 但 gi 被排除出分析, 须显式收进冻结 stdlib。
HIDDEN_IMPORTS = ("native_ds", "vault", "asyncio", "inspect", "pkgutil", "optparse")
VENDOR_GI = Path.home() / ".local/opt/inkvoice/vendor/gi"
RUNTIME_HOOK = BUILD_DIR / "ubuntu-rthook.py"

RTHOOK_SOURCE = '''\
"""PyInstaller 运行时钩子(build-ubuntu.py 每次构建生成): 追加系统 dist-packages。

gi / cairo 被排除出 bundle, apt 的 python3-gi / python3-gi-cairo /
python3-cairo 位于 /usr/lib/python3*/dist-packages。钩子在入口脚本之前执行,
把这些目录追加到 sys.path 尾部(不越过 bundle 自带依赖); 目录不存在时静默
跳过。
"""
import glob
import os
import sys

for _pattern in ("/usr/lib/python3*/dist-packages",):
    for _path in sorted(glob.glob(_pattern)):
        if os.path.isdir(_path) and _path not in sys.path:
            sys.path.append(_path)
'''


def portable_files():
    """静态解析 native_ds.py 的 FILES, 避免构建时触发 vault→cryptography 导入。"""
    tree = ast.parse((ROOT / "native_ds.py").read_text(encoding="utf-8"),
                     filename="native_ds.py")
    for node in tree.body:
        if (isinstance(node, ast.Assign)
                and any(isinstance(t, ast.Name) and t.id == "FILES"
                        for t in node.targets)):
            return tuple(ast.literal_eval(node.value))
    raise SystemExit("native_ds.py 未找到 FILES 赋值, 无法确定迁移包清单。")


def vendor_gi_datas():
    """仅收录 vendor/gi 下的 _gi_cairo*.so, 目标为父目录 vendor/gi; 缺失则跳过。

    Cairo 桥接的 gi/cairo.py 属系统 python3-gi 基础包, 不必随包, 只带
    _gi_cairo 扩展。--add-data 的目标按 PyInstaller 语义是目录: 写到文件
    名会把 .so 再套一层同名文件夹, 因此目标固定为 vendor/gi, 文件落在
    <数据根>/vendor/gi/_gi_cairo*.so, 与 ink_hud.py 的 gi.__path__ 约定一致。
    """
    if not VENDOR_GI.is_dir():
        return [], f"跳过 vendor/gi: 未找到 {VENDOR_GI}(桥接改由系统 python3-gi-cairo 提供)。"
    pairs = [(str(path), "vendor/gi") for path in sorted(VENDOR_GI.glob("_gi_cairo*.so"))]
    if not pairs:
        return [], f"跳过 vendor/gi: {VENDOR_GI} 下没有 _gi_cairo*.so。"
    return pairs, f"vendor/gi: 收录 {len(pairs)} 个 _gi_cairo 桥接(源 {VENDOR_GI})。"


def build_args(datas):
    """组装 pyinstaller 命令行; datas 为 (绝对源, 目标目录) 列表。"""
    args = [
        sys.executable, "-m", "PyInstaller",
        "--noconfirm",                 # 覆盖旧 dist
        "--name", APP_NAME,
        "--onedir",
        "--specpath", str(BUILD_DIR),  # .spec 放 build/, 不落仓库根
        "--paths", str(ROOT),          # 同目录本地模块解析
    ]
    for module in EXCLUDES:
        args += ["--exclude-module", module]
    for module in HIDDEN_IMPORTS:
        args += ["--hidden-import", module]
    args += ["--runtime-hook", str(RUNTIME_HOOK)]
    for source, dest in datas:
        args += ["--add-data", source + os.pathsep + dest]
    args.append(str(ROOT / ENTRY))  # 入口用绝对路径
    return args


def main():
    os.chdir(ROOT)
    try:
        from PyInstaller import __version__ as pyinstaller_version
    except ImportError:
        raise SystemExit("缺 PyInstaller: 先在当前解释器执行 "
                         "python3 -m pip install --user pyinstaller 后重试。")

    files = portable_files()
    missing = [name for name in files if not (ROOT / name).is_file()]
    if missing:
        raise SystemExit("迁移包清单缺文件: " + ", ".join(missing))

    datas = [(str(ROOT / name), ".") for name in files]  # 数据源用绝对路径
    vendor, note = vendor_gi_datas()
    datas += vendor

    BUILD_DIR.mkdir(parents=True, exist_ok=True)  # specpath 目标; 已在 .gitignore
    RUNTIME_HOOK.write_text(RTHOOK_SOURCE, encoding="utf-8")

    print(f"PyInstaller {pyinstaller_version} / Python {sys.version.split()[0]}")
    print(f"应用: {APP_NAME}(onedir, 入口 {ENTRY}); 排除: {', '.join(EXCLUDES)}")
    print(f"数据: native_ds.FILES {len(files)} 项 -> . ; _gi_cairo*.so {len(vendor)} 项 -> vendor/gi")
    print(note)

    completed = subprocess.run(build_args(datas))
    if completed.returncode == 0:
        print(f"完成: {ROOT / 'dist' / APP_NAME / APP_NAME}")
        print(f"spec: {BUILD_DIR / (APP_NAME + '.spec')}")
        print(f"警告清单(如有): {BUILD_DIR / APP_NAME / ('warn-' + APP_NAME + '.txt')}")
    raise SystemExit(completed.returncode)


if __name__ == "__main__":
    main()
