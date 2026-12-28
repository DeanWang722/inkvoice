@echo off
setlocal EnableExtensions
chcp 65001 >nul
title 墨流听写

rem 默认运行 setup.py；任何参数（如 --settings）都会原样传给 setup.py。

cd /d "%~dp0"
if errorlevel 1 goto :err_cd

set "VENV_DIR=%~dp0.venv"
set "VENV_PY=%VENV_DIR%\Scripts\python.exe"
set "REQ_FILE=%~dp0requirements.txt"
set "SETUP_PY=%~dp0setup.py"
set "MARKER=%VENV_DIR%\.deps-installed"
set "PY="
set "VENV_READY="

if exist "%VENV_DIR%\" goto :check_existing_venv
goto :find_python

:check_existing_venv
if not exist "%VENV_PY%" goto :err_broken_venv
"%VENV_PY%" -c "import sys; sys.exit(0 if (3, 10) <= sys.version_info[:2] <= (3, 13) else 1)" >nul 2>&1
if errorlevel 1 goto :err_venv_version
set "PY=%VENV_PY%"
set "VENV_READY=1"
goto :check_tk

:find_python
for %%V in (3.12 3.11 3.13 3.10) do call :try_py_launcher %%V
if defined PY goto :check_tk
call :try_path_python python
if defined PY goto :check_tk
call :try_path_python python3
if defined PY goto :check_tk
goto :err_no_python

:check_tk
"%PY%" -c "import tkinter" >nul 2>&1
if errorlevel 1 goto :err_no_tk
if defined VENV_READY goto :check_deps
goto :create_venv

:create_venv
echo 首次运行：正在创建独立虚拟环境 .venv ...
"%PY%" -m venv "%VENV_DIR%"
if errorlevel 1 goto :err_venv_create
if not exist "%VENV_PY%" goto :err_venv_create
set "PY=%VENV_PY%"
"%PY%" -c "import tkinter" >nul 2>&1
if errorlevel 1 goto :err_no_tk

:check_deps
set "NEED_INSTALL=0"
if not exist "%MARKER%" set "NEED_INSTALL=1"
if "%NEED_INSTALL%"=="1" goto :install_deps
"%PY%" -c "import importlib.metadata as m; [m.version(n) for n in ('cryptography', 'keyring', 'pynput', 'sounddevice', 'pyperclip')]" >nul 2>&1
if errorlevel 1 set "NEED_INSTALL=1"
if "%NEED_INSTALL%"=="1" goto :install_deps
goto :run_setup

:install_deps
if not exist "%REQ_FILE%" goto :err_no_req
echo 首次运行：正在安装运行依赖（cryptography、keyring、pynput、sounddevice、pyperclip）...
"%PY%" -m pip --version >nul 2>&1
if not errorlevel 1 goto :pip_install
"%PY%" -m ensurepip --upgrade >nul 2>&1
if errorlevel 1 goto :err_no_pip
:pip_install
"%PY%" -m pip install --disable-pip-version-check --no-input -r "%REQ_FILE%"
if errorlevel 1 goto :err_pip
type nul > "%MARKER%"
goto :run_setup

:run_setup
if not exist "%SETUP_PY%" goto :err_no_setup
"%PY%" "%SETUP_PY%" %*
set "RC=%ERRORLEVEL%"
if not "%RC%"=="0" goto :err_setup_rc
endlocal & exit /b 0

:err_setup_rc
echo 错误：setup.py 异常退出（退出码 %RC%）。
endlocal & exit /b %RC%

:try_py_launcher
if defined PY goto :eof
py -%1 -c "import sys; sys.exit(0 if (3, 10) <= sys.version_info[:2] <= (3, 13) else 1)" >nul 2>&1
if errorlevel 1 goto :eof
for /f "usebackq delims=" %%P in (`py -%1 -c "import sys; print(sys.executable)" 2^>nul`) do set "PY=%%P"
goto :eof

:try_path_python
if defined PY goto :eof
%~1 -c "import sys; sys.exit(0 if (3, 10) <= sys.version_info[:2] <= (3, 13) else 1)" >nul 2>&1
if errorlevel 1 goto :eof
for /f "usebackq delims=" %%P in (`%~1 -c "import sys; print(sys.executable)" 2^>nul`) do set "PY=%%P"
goto :eof

:err_cd
echo 错误：无法进入启动脚本所在目录。
exit /b 1

:err_broken_venv
echo 错误：检测到不完整的虚拟环境 .venv（缺少 Scripts\python.exe）。
echo 请删除项目目录下的 .venv 文件夹后重新运行本脚本。
exit /b 1

:err_venv_version
echo 错误：现有虚拟环境 .venv 的 Python 版本不在 3.10-3.13 范围内。
echo 请删除项目目录下的 .venv 文件夹后重新运行本脚本。
exit /b 1

:err_no_python
echo 错误：未找到可用的 Python 3.10-3.13。
echo 请从 https://www.python.org/downloads/ 安装 Python 3.10-3.13，安装时勾选 "Add python.exe to PATH" 和 Tcl/Tk 组件，然后重新运行。
exit /b 1

:err_no_tk
echo 错误：当前 Python 缺少 tkinter 图形界面组件。
echo 请使用 python.org 官方安装包重新安装 Python 3.10-3.13，并勾选 Tcl/Tk 组件后重试。
exit /b 1

:err_venv_create
echo 错误：创建独立虚拟环境 .venv 失败。
echo 请确认 Python 安装包含 venv 组件，关闭可能占用 .venv 的程序；也可删除 .venv 后重试。
exit /b 1

:err_no_req
echo 错误：未找到 requirements.txt，无法安装运行依赖。
echo 请确认项目文件完整后重试。
exit /b 1

:err_no_pip
echo 错误：虚拟环境缺少 pip，无法安装依赖。
echo 请重新安装 Python（确保包含 ensurepip），或删除 .venv 后重新运行。
exit /b 1

:err_pip
echo 错误：运行依赖安装失败，请检查网络连接或代理设置后重试。
echo 可手动执行："%PY%" -m pip install -r "%REQ_FILE%"
exit /b 1

:err_no_setup
echo 错误：未找到 setup.py，请确认项目文件完整。
exit /b 1
