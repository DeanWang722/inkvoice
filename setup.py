"""Interactive first launch for a transferred copy."""
import os
import sys
from tkinter import Tk, messagebox, simpledialog
from cryptography.fernet import InvalidToken
import vault

PROXY_VARS = ("http_proxy", "https_proxy", "all_proxy", "ftp_proxy", "socks_proxy",
              "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "FTP_PROXY", "SOCKS_PROXY")


def clear_proxy_env():
    """清除大小写代理变量并设 no_proxy=*，让本进程和后续 portable.py 始终直连。

    与本机 inkvoice.service 的处理一致，防止系统或命令行代理把
    api.siliconflow.cn、api.deepseek.com 的请求引去代理。
    """
    for name in PROXY_VARS + ("no_proxy", "NO_PROXY"):
        os.environ.pop(name, None)
    os.environ["no_proxy"] = "*"
    os.environ["NO_PROXY"] = "*"


def setup():
    clear_proxy_env()
    root = Tk()
    root.withdraw()
    try:
        sf, ds = vault.load_keys()
        if sf and "--settings" not in sys.argv:
            return True
        if vault.PAYLOAD.exists() and (not sf or messagebox.askyesno("墨流听写", "重新导入包内的加密密钥？")):
            while True:
                password = simpledialog.askstring("墨流听写", "输入原电脑生成的迁移口令，密钥将保存到本机凭据管理器。\n"
                    "硅基流动限流或响应慢时，如已配置 DeepSeek，将发送录音给它并按量付费。", show="*")
                if not password:
                    return False
                try:
                    sf, ds = vault.unseal(vault.PAYLOAD.read_bytes(), password)
                    break
                except InvalidToken:
                    messagebox.showerror("无法导入", "口令有误或文件损坏。")
        else:
            new_sf = simpledialog.askstring("墨流听写", "硅基流动 Key（已有时留空保留）", show="*")
            if new_sf is None:
                return False
            sf = new_sf.strip() or sf
            new_ds = simpledialog.askstring("DeepSeek 备用", "限流、探测满 1.5 秒或正式识别满 2 秒时启用，按量付费。留空关闭备用。", show="*")
            if new_ds is None:
                return False
            ds = new_ds.strip() or None
            if not sf or sf == ds:
                messagebox.showerror("无法保存", "需要硅基流动 Key，两平台密钥须分开。")
                return False
            if ds:
                error = vault.validate_ds(ds)
                if error:
                    messagebox.showerror("无法保存", error)
                    return False
        vault.save_keys(sf, ds)
        return True
    except Exception:
        messagebox.showerror("无法启动", "请确认系统凭据管理器可用并已解锁。请勿将密钥写入脚本。")
        return False
    finally:
        root.destroy()


if __name__ == "__main__" and setup():
    import runpy
    runpy.run_path(str(vault.PAYLOAD.with_name("portable.py")), run_name="__main__")
