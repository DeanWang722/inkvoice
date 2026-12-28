"""Local GTK setup and an allowlisted, encrypted portable export."""
import os
import secrets
import tempfile
import zipfile
from pathlib import Path

import vault

TARGET = Path.home() / "Documents/InkVoice.zip"
FILES = ("asr.py", "routing.py", "portable.py", "vault.py", "setup.py", "requirements.txt",
         "pttlog.py", "telemetry.py",
         "clash-direct.js", "start.cmd", "start.sh", "start.command", "PORTABLE.md")
PASS_ATTR = {"service": "portable-export-passphrase"}


def pack(folder, output, sf, ds, password):
    encrypted = vault.seal(sf, ds, password)
    with tempfile.NamedTemporaryFile(dir=output.parent, delete=False) as tmp:
        name = Path(tmp.name)
    try:
        with zipfile.ZipFile(name, "w", zipfile.ZIP_DEFLATED) as z:
            for filename in FILES:
                entry = zipfile.ZipInfo("InkVoice/" + filename)
                executable = filename in ("start.sh", "start.command")
                entry.external_attr = (0o100755 if executable else 0o100644) << 16
                data = (folder / filename).read_bytes()
                if filename == "start.cmd":
                    data = data.replace(b"\r\n", b"\n").replace(b"\n", b"\r\n")
                z.writestr(entry, data, compress_type=zipfile.ZIP_DEFLATED)
            z.writestr("InkVoice/keys.enc", encrypted)
        with zipfile.ZipFile(name) as z:
            if z.testzip() or vault.unseal(z.read("InkVoice/keys.enc"), password) != (sf, ds):
                raise ValueError("export check failed")
        os.replace(name, output)
    finally:
        name.unlink(missing_ok=True)


def export(app):
    def get(attr):
        return app.Secret.password_lookup_sync(app.SCHEMA, attr, None)
    password = get(PASS_ATTR)
    if not password:
        if TARGET.exists():
            raise FileExistsError("unmanaged destination")
        password = secrets.token_urlsafe(18)
        app.Secret.password_store_sync(app.SCHEMA, PASS_ATTR, app.Secret.COLLECTION_DEFAULT,
                                       "墨流听写 · 迁移口令", password, None)
        if get(PASS_ATTR) != password:
            raise RuntimeError("keyring write failed")
    pack(Path(__file__).resolve().parent, TARGET, get(app.ATTR), get(app.DS_ATTR) or None, password)
    return password


def configure_bailian(app):
    Gtk, secret = app.Gtk, app.Secret
    d = Gtk.Dialog(title="阿里云百炼 · 中国内地")
    d.add_buttons("取消", Gtk.ResponseType.CANCEL, "移除密钥", 2, "保存", Gtk.ResponseType.OK)
    box = d.get_content_area()
    box.set_border_width(18)
    box.set_spacing(10)
    box.add(Gtk.Label(label="qwen3-asr-flash · dashscope.aliyuncs.com\n"
                            "仅保存到系统密钥环，不写入迁移包。请在面板选择主备顺序。\n"
                            "启用后会发送整段录音，可能产生费用。"))
    key = Gtk.Entry(visibility=False)
    key.set_placeholder_text("粘贴百炼 API Key")
    box.add(key)
    status = Gtk.Label(label="保存时仅检查格式，不发起付费请求。")
    box.add(status)
    d.show_all()
    try:
        while True:
            action = d.run()
            if action not in (2, Gtk.ResponseType.OK):
                break
            value = None
            try:
                if action == 2:
                    secret.password_clear_sync(app.SCHEMA, app.BL_ATTR, None)
                else:
                    value = app.clean_key(key.get_text())
                    problem = app.key_problem(value)
                    if problem:
                        status.set_text(problem)
                        continue
                    if any(value == secret.password_lookup_sync(app.SCHEMA, attr, None)
                           for attr in (app.ATTR, app.DS_ATTR)):
                        status.set_text("请使用百炼独立的 API Key。")
                        continue
                    if not secret.password_store_sync(app.SCHEMA, app.BL_ATTR, secret.COLLECTION_DEFAULT,
                                                      "墨流听写 · 阿里云百炼", value, None):
                        raise RuntimeError()
                if secret.password_lookup_sync(app.SCHEMA, app.BL_ATTR, None) != value:
                    raise RuntimeError()
            except Exception:
                status.set_text("保存失败，请检查系统密钥环。")
                continue
            app.notify("百炼密钥已保存" if value else "百炼密钥已移除")
            break
    finally:
        d.destroy()


def configure_backup(app, export_only=False):
    Gtk = app.Gtk
    d = Gtk.Dialog(title="墨流听写 · 迁移和备用识别")
    d.add_button("关闭", Gtk.ResponseType.CANCEL)
    box = d.get_content_area()
    box.set_border_width(20)
    box.set_spacing(12)
    key = Gtk.Entry(visibility=False)
    if not export_only:
        box.add(Gtk.Label(label="按面板选择的主备顺序启用 DeepSeek。\n"
                                 "届时整段录音会发送至 DeepSeek 并按秒计费。\n"
                                 "保存时仅检查账户可用性，同时更新加密迁移包。"))
        key.set_placeholder_text("DeepSeek API Key")
        box.add(key)
        d.add_button("移除密钥", 2)
        d.add_button("验证并启用", Gtk.ResponseType.OK)
        d.set_default_response(Gtk.ResponseType.OK)
        key.set_activates_default(True)
    status = Gtk.Label(label=str(TARGET))
    status.set_selectable(True)
    box.add(status)
    box.add(Gtk.Label(label="首次导入需要下方口令。请与 ZIP 分开传递。"))
    password = Gtk.Entry(visibility=False, editable=False)
    box.add(password)
    toggle = Gtk.CheckButton(label="显示迁移口令")
    toggle.connect("toggled", lambda button: password.set_visibility(button.get_active()))
    box.add(toggle)

    def refresh():
        try:
            password.set_text(export(app))
            return True
        except Exception:
            status.set_text("导出失败，请检查密钥环、目标文件和目录权限。")
            return False

    refresh()
    d.show_all()
    while True:
        response = d.run()
        if response not in (2, Gtk.ResponseType.OK):
            break
        try:
            if response == 2:
                app.Secret.password_clear_sync(app.SCHEMA, app.DS_ATTR, None)
                if app.Secret.password_lookup_sync(app.SCHEMA, app.DS_ATTR, None):
                    raise RuntimeError()
                msg = "已移除 DeepSeek 密钥"
            else:
                ds = app.clean_key(key.get_text())
                if any(ds == app.Secret.password_lookup_sync(app.SCHEMA, attr, None)
                       for attr in (app.ATTR, app.BL_ATTR)):
                    status.set_text("请使用 DeepSeek 自己的 Key。")
                    continue
                error = vault.validate_ds(ds)
                if error:
                    status.set_text(error)
                    continue
                if not app.Secret.password_store_sync(app.SCHEMA, app.DS_ATTR, app.Secret.COLLECTION_DEFAULT,
                                                      "墨流听写 · DeepSeek", ds, None):
                    raise RuntimeError()
                if app.Secret.password_lookup_sync(app.SCHEMA, app.DS_ATTR, None) != ds:
                    raise RuntimeError()
                msg = "DeepSeek 密钥已保存"
            key.set_text("")
            if refresh():
                status.set_text(msg + "，迁移包已更新：\n" + str(TARGET))
        except Exception:
            status.set_text("请检查系统密钥环。")
    d.destroy()
