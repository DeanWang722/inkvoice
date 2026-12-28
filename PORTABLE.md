# 墨流听写 InkVoice · 跨平台便携版

这是一个通用的轻量跨平台 Python 便携包，适合在信任的电脑上即解压即用。请完整解压后启动，首次运行需要联网下载依赖。不要把压缩包和迁移口令放在一起。请在自己信任的电脑上运行，并确认包来自自己的原电脑。

## 查看听写日志

如需中文简报及本地时间，在子命令前加 `--pretty`，例如 `python pttlog.py --pretty follow`。

在解压目录用 `python pttlog.py tail` 查看最近事件、`python pttlog.py follow` 实时查看、`python pttlog.py stats --since 60` 统计近一小时、`python pttlog.py path` 查看路径。macOS/Linux 可将 `python` 替换成 `python3`。`release_ms` 为松开按键到处理结束的毫秒数，`total_ms` 还包括说话时长。日志只保存在当前电脑，无法确认路由时显示 `unknown`。

## 安装

- **Windows 10/11**：安装 python.org 的 64 位 Python 3.12（含 Tcl/Tk、pip 和 Python Launcher，选中加入 PATH）。双击 `start.cmd`，在系统隐私设置中允许桌面应用使用麦克风。
- **macOS**：安装 python.org 的 Python 3.12。双击 `start.command`；如无执行权限，在解压目录打开终端运行 `bash start.sh`。按系统提示为终端或 Python 授予麦克风、输入监控及辅助功能权限，必要时退出重开。
- **Linux**：推荐 X11 图形会话，使用系统密钥环。Ubuntu 24.04 需要 `python3-venv python3-tk python3-dev build-essential linux-libc-dev libportaudio2 xclip gnome-keyring` 等依赖。进入解压目录运行 `bash start.sh`。Wayland 对全局快捷键及自动粘贴有限制。

首次运行输入原电脑“墨流听写设置 → 导出加密迁移包和查看口令”显示的迁移口令。成功后密钥保存在当地系统凭据管理器中。若换用了更新的迁移包，运行 `start.cmd --settings` 或 `bash start.sh --settings`，确认重新导入。手动设置时请分别填写对应平台的密钥。

## 使用与费用

按住右 Ctrl 说话，松开提交。自动输入需要使用剪贴板，请留意剪贴板历史。录音默认使用目标电脑的系统输入设备，请先在音频设置中选好麦克风。不要在密码框、远程控制台或敏感窗口使用。

硅基流动预设使用 `FunAudioLLM/SenseVoiceSmall`。启用 DeepSeek 后，每条用短静音检测，首次或空闲满 60 秒后开始录音即探测。遇 HTTP 429、探测耗时达到 1.5 秒或正式识别达到 2 秒时，整条录音会交给 DeepSeek `/v1/tools/asr` 按秒付费。两路并发时只采用先返回的非空文本，即使硅基流动先返回也可能产生 DeepSeek 费用。下一条重新检查。首次使用前确认当地网络、平台价格及隐私要求。如需配合 Clash 系代理使用，可选的 `clash-direct.js` 可在新电脑复现直连规则，见下方「网络与代理」。

包内 `keys.enc` 为导出时的密钥快照。以后修改或移除备用不会撤销已导出的副本。若丢失电脑或怀疑密钥泄露，请在对应平台（硅基流动、DeepSeek）撤销密钥。删除程序目录不会清除系统凭据管理器中的 `InkVoice.Portable` 条目。

## 网络与代理

便携包当前内置硅基流动（`api.siliconflow.cn`）与 DeepSeek（`api.deepseek.com`）两个预设端点，程序因此只会访问这两个域名；桌面版（Windows / Linux）不限定服务商，支持自定义接入任意 OpenAI 兼容端点。`setup.py` 启动时清除 `http_proxy`、`HTTP_PROXY` 等大小写代理环境变量，并设 `no_proxy=*`，因此本程序自身始终直连，不读取系统或命令行代理，密钥与录音不会经代理转发。

目标电脑装有 Clash Verge / Clash Verge Rev 时，可导入包内 `clash-direct.js`：打开「订阅」页右上角的「全局扩展脚本」，新建空白脚本，粘贴整个文件内容并保存，切换或更新订阅后会自动重新执行。

- 合并规则：脚本把 `DOMAIN,api.siliconflow.cn,DIRECT` 与 `DOMAIN,api.deepseek.com,DIRECT` 插到规则列表最顶端，插入前先删除列表中已有的相同规则（字符串或数组写法都识别），因此重复保存、切换或更新订阅都不会出现重复条目；其余原有规则一律保留不动，原有规则若也涉及这两个域名，只会因置顶规则先命中而不再起作用，不会被删除。
- 域名范围（全软件）：这是 Clash 层的全局脚本，凡经过 Clash 的流量一律适用，浏览器、命令行等其他软件访问这两个域名同样直连，不限于本程序；规则只精确匹配这两个域名，其余网站不受影响。
- 全局代理局限：只影响真正经过 Clash 的流量——「系统代理」模式下不读系统代理或自带代理设置的软件不受管，「TUN/虚拟网卡」模式的覆盖才接近整机；Clash 未运行时脚本自然无效；更底层的 VPN、路由器或其他代理链仍可能截走流量；若目标网络必须经代理才能访问这两个域名，置顶直连会让请求失败，停用该脚本即可恢复原状。
