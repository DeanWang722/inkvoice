"""GTK 3 dashboard for the X11 dictation service."""
import subprocess
import sys
from pathlib import Path

import gi
gi.require_version("Gtk", "3.0")
from gi.repository import Gio, GLib, Gtk

import config
import hotkey
import usage
from ink_hud import InkHud

# 三平台显示名；键集合与 config.PROVIDERS / usage.PROVIDERS 保持一致。
PROVIDER_TITLES = {
    "siliconflow": "硅基流动",
    "bailian": "阿里云百炼",
    "deepseek": "DeepSeek",
}


def position(*args):
    if args:
        config.update(hud_pos=args[0])
    else:
        return config.load()["hud_pos"]


def launch(option):
    if getattr(sys, "frozen", False):
        # PyInstaller onedir 冻结态: main.py 已编入 bundle, 子命令用程序自身派发。
        command = [sys.executable, option]
    else:
        command = [sys.executable, "-B", str(Path(__file__).with_name("main.py")), option]
    subprocess.Popen(command)


class Dashboard:
    app_id = "org.local.InkVoice.Dashboard"

    @classmethod
    def open_running(cls):
        remote = Gio.Application(application_id=cls.app_id)
        remote.register()
        if remote.get_is_remote():
            remote.activate()
            remote.get_dbus_connection().flush_sync(None)
        else:
            # 首次启动仍走原有密钥验证及服务启用流程。
            launch("--setup")

    def __init__(self, service):
        self.service = service
        self.window = Gtk.Window(title="墨流听写")
        self.window.set_border_width(22)
        self.window.set_position(Gtk.WindowPosition.CENTER)
        self.window.connect("delete-event", lambda w, *_: w.hide_on_delete())
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=14)
        self.window.add(box)
        self.status = Gtk.Label(xalign=0)
        box.add(self.status)
        self.shortcut = Gtk.Button(label=hotkey.label(service.shortcut))
        self.shortcut.connect("clicked", self.capture)
        keys = Gtk.Box(spacing=10)
        keys.add(Gtk.Label(label="按住听写"))
        keys.pack_start(self.shortcut, True, True, 0)
        box.add(keys)
        # Keep the primary selected; both backups are optional.
        order = Gtk.Box(spacing=10)
        order.add(Gtk.Label(label="识别平台"))
        self.slots = []
        self._syncing = False
        for title in ("主听写", "备用 1", "备用 2"):
            slot = Gtk.ComboBoxText()
            if self.slots:
                slot.append("off", "关闭")
            for provider in config.PROVIDERS:
                slot.append(provider, PROVIDER_TITLES[provider])
            slot.connect("changed", self.change_provider)
            self.slots.append(slot)
            order.add(Gtk.Label(label=title))
            order.add(slot)
        box.add(order)
        box.add(Gtk.Label(label="未配置密钥的平台会跳过。备用启用时也会收到完整录音，可能单独计费。", xalign=0))
        self.sync_slots()
        colors = Gtk.Box(spacing=12)
        colors.add(Gtk.Label(label="浮窗墨色"))
        self.options = {}
        self.preview_hud = None
        for mode, label in (("auto", "自动"), ("light", "黑墨"), ("dark", "白墨")):
            button = Gtk.RadioButton.new_with_label_from_widget(self.options.get("auto"), label)
            self.options[mode] = button
            colors.add(button)
        self.options[service.hud.ink_mode].set_active(True)
        for mode, button in self.options.items():
            button.connect("toggled", self.change_theme, mode)
        box.add(colors)
        dark = Gtk.CheckButton(label="设置窗口使用深色主题")
        dark.set_active(config.load()["theme"] == "dark")
        Gtk.Settings.get_default().set_property("gtk-application-prefer-dark-theme", dark.get_active())
        dark.connect("toggled", self.change_window_theme)
        box.add(dark)
        preview = Gtk.Button(label="预览并拖动浮窗")
        preview.connect("clicked", self.preview)
        box.add(preview)
        box.add(Gtk.Separator())
        box.add(Gtk.Label(label="本机今日用量 · 各平台最近使用的密钥", xalign=0))
        self.rows = {}
        for provider in usage.PROVIDERS:
            self.rows[provider] = Gtk.Label(xalign=0)
            box.add(self.rows[provider])
        tools = Gtk.Box(spacing=8, homogeneous=True)
        for title, option in (("麦克风", "--microphone"), ("硅基流动", "--setup"),
                              ("百炼", "--bailian"), ("DeepSeek", "--deepseek")):
            button = Gtk.Button(label=title)
            button.connect("clicked", lambda _, arg: launch(arg), option)
            tools.add(button)
        box.add(tools)
        self.window.connect("show", self.refresh)
        GLib.timeout_add_seconds(2, self.refresh)
        self.app = Gio.Application(application_id=self.app_id)
        self.app.connect("activate", self.present)
        self.app.register()
        self.tray = Gtk.StatusIcon.new_from_icon_name("audio-input-microphone")
        self.tray.set_tooltip_text("墨流听写")
        self.tray.connect("activate", self.present)
        self.tray.connect("popup-menu", self.menu)
        self.tray.set_visible(True)

    def present(self, *_):
        self.window.show_all()
        self.window.present()

    def menu(self, icon, button, timestamp):
        self.popup = Gtk.Menu()
        for name, callback in (("打开墨流听写", self.present),
                               ("切换墨色：自动 / 黑墨 / 白墨", self.flip),
                               ("选择麦克风", lambda _: launch("--microphone")),
                               ("导出迁移包", lambda _: launch("--export"))):
            item = Gtk.MenuItem(label=name)
            item.connect("activate", callback)
            self.popup.append(item)
        self.popup.show_all()
        self.popup.popup(None, None, Gtk.StatusIcon.position_menu, icon, button, timestamp)

    def refresh(self, *_):
        if self.window.get_visible():
            app = self.service
            state = "识别中" if app.busy else "录音中" if app.current is not None else "就绪"
            self.status.set_text(f"{state}   ·   松开输入，Esc 取消")
            today = usage.today()
            for provider, row in self.rows.items():
                data = today.get(provider, {})
                minutes, seconds = divmod(data.get("seconds", 0), 60)
                title = PROVIDER_TITLES[provider]
                row.set_text(f"{title}     {data.get('requests', 0)} 次     {minutes} 分 {seconds} 秒")
        return True

    def change_window_theme(self, button):
        dark = button.get_active()
        Gtk.Settings.get_default().set_property("gtk-application-prefer-dark-theme", dark)
        config.update(theme="dark" if dark else "light")

    def sync_slots(self, order=None):
        """把已保存（去重后）的 provider_order 回填到主/备1/备2 下拉框。"""
        if order is None:
            order = config.load()["provider_order"]
        self._syncing = True
        try:
            self.order = list(order) + ["off"] * (3 - len(order))
            for slot, provider in zip(self.slots, self.order):
                slot.set_active_id(provider)
        finally:
            self._syncing = False

    def change_provider(self, slot):
        if self._syncing:
            return
        order = self.order.copy()
        index = self.slots.index(slot)
        selected = slot.get_active_id()
        if selected != "off" and selected in order:
            order[order.index(selected)] = order[index]
        order[index] = selected
        if index == 1 and selected == "off":
            order[2] = "off"
        order = [name for name in order if name != "off"]
        try:
            saved = config.update(provider_order=order)
        except OSError:
            self.status.set_text("无法保存，请检查设置目录权限")
            self.sync_slots()
            return
        self.sync_slots(saved["provider_order"])

    def change_theme(self, button, mode):
        if button.get_active():
            self.service.hud.set_theme(mode)
            if self.preview_hud:
                self.preview_hud.set_theme(mode)
            config.update(ink_mode=mode)

    def flip(self, *_):
        modes = list(self.options)
        index = modes.index(self.service.hud.ink_mode)
        self.options[modes[(index + 1) % len(modes)]].set_active(True)

    def capture(self, *_):
        app = self.service
        if app.current is not None or app.busy:
            self.status.set_text("请在听写结束后修改快捷键")
            return
        dialog = Gtk.Dialog(title="修改快捷键", transient_for=self.window, modal=True)
        dialog.add_button("取消", Gtk.ResponseType.CANCEL)
        hint = Gtk.Label(label="按下并松开新快捷键，Esc 取消", margin=20)
        dialog.get_content_area().add(hint)
        capture = hotkey.Capture()

        def feed(_, event, value):
            # Xorg evdev 的 X keycode 相对内核事件编码偏移 8。
            result = capture.feed(event.hardware_keycode - 8, value)
            if result == "cancelled":
                dialog.response(Gtk.ResponseType.CANCEL)
            elif isinstance(result, hotkey.Hotkey):
                try:
                    config.update(hotkey=result.to_json())
                except OSError:
                    hint.set_text("无法保存，请检查设置目录权限")
                    return True
                app.shortcut = result
                self.shortcut.set_label(hotkey.label(result))
                dialog.response(Gtk.ResponseType.OK)
            elif result:
                hint.set_text(result)
            return True

        dialog.connect("key-press-event", feed, 1)
        dialog.connect("key-release-event", feed, 0)
        dialog.connect("focus-out-event", lambda *_: capture.reset())
        app.capturing = True
        try:
            dialog.show_all()
            dialog.run()
        finally:
            dialog.destroy()
            app.matchers.clear()
            app.capturing = False

    def preview(self, *_):
        preview = InkHud(position_store=position)
        preview.set_theme(self.service.hud.theme)
        preview.set_theme(self.service.hud.ink_mode)
        self.preview_hud = preview
        dialog = Gtk.Dialog(title="拖动浮窗调整位置", transient_for=self.window, modal=True)
        swap = Gtk.Button()
        def cycle(button):
            self.flip()
            button.set_label("墨色：" + self.options[preview.ink_mode].get_label() + " · 点击切换")
        swap.set_label("墨色：" + self.options[preview.ink_mode].get_label() + " · 点击切换")
        swap.connect("clicked", cycle)
        dialog.get_content_area().add(swap)
        dialog.add_button("完成", Gtk.ResponseType.CLOSE)
        try:
            area = preview.preview_window()
            if area is not None:
                dialog.get_content_area().add(area)
                dialog.show_all()
                dialog.run()
        finally:
            self.preview_hud = None
            preview.end_preview()
            dialog.destroy()
