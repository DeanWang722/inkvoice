import hashlib
import json
import os
import pathlib
import stat
import tempfile
import threading
import unittest
from unittest import mock

import config
import hotkey
import usage


class HotkeyTests(unittest.TestCase):
    def test_default_serialization_and_labels(self):
        default = hotkey.default()
        self.assertEqual(default, hotkey.Hotkey(frozenset({97}), None))
        self.assertIsNone(hotkey.validate(default))
        self.assertEqual(hotkey.label(default), "右 Ctrl")
        self.assertEqual(hotkey.Hotkey.from_json(default.to_json()), default)
        self.assertEqual(hotkey.Hotkey.from_json(97), default)

        combo = hotkey.Hotkey(frozenset({hotkey.KEY_LEFTALT}), 67)
        self.assertEqual(hotkey.label(combo), "左 Alt + F9")
        self.assertEqual(combo.to_json(), {"modifiers": [56], "key": 67})
        self.assertEqual(
            hotkey.Hotkey.from_json(json.dumps(combo.to_json())), combo
        )
        self.assertEqual(
            hotkey.Hotkey.from_json({"mods": [42], "code": 30}),
            hotkey.Hotkey(frozenset({42}), 30),
        )
        self.assertEqual(hotkey.label(hotkey.Hotkey(key=97)), "右 Ctrl")

    def test_validate(self):
        self.assertIsNotNone(hotkey.validate(hotkey.Hotkey(key=hotkey.KEY_A)))
        self.assertIsNotNone(hotkey.validate(hotkey.Hotkey(key=5)))
        self.assertIsNotNone(hotkey.validate(hotkey.Hotkey(key=hotkey.KEY_SPACE)))
        self.assertIsNotNone(hotkey.validate(hotkey.Hotkey(key=hotkey.KEY_ESC)))
        self.assertIsNotNone(hotkey.validate(hotkey.Hotkey(
            frozenset({hotkey.KEY_LEFTSHIFT}), hotkey.KEY_LEFTCTRL
        )))
        self.assertIsNotNone(hotkey.validate(hotkey.Hotkey()))
        self.assertIsNotNone(hotkey.validate(hotkey.Hotkey(
            frozenset({hotkey.KEY_LEFTCTRL, hotkey.KEY_LEFTSHIFT}), None
        )))
        self.assertIsNone(hotkey.validate(hotkey.Hotkey(
            frozenset({hotkey.KEY_LEFTCTRL}), None
        )))
        self.assertIsNone(hotkey.validate(hotkey.Hotkey(
            frozenset({hotkey.KEY_RIGHTCTRL}), hotkey.KEY_A
        )))
        self.assertIsNone(hotkey.validate(hotkey.Hotkey(
            frozenset({hotkey.KEY_LEFTSHIFT}), hotkey.KEY_F9
        )))
        self.assertIsNone(hotkey.validate(hotkey.Hotkey(key=hotkey.KEY_F1)))
        self.assertIsNone(hotkey.validate(hotkey.Hotkey(key=194)))
        self.assertIsNone(hotkey.validate(hotkey.Hotkey(
            frozenset({hotkey.KEY_LEFTCTRL}), hotkey.KEY_A
        )))
        self.assertIsNone(hotkey.validate(hotkey.Hotkey(
            frozenset({hotkey.KEY_LEFTALT}), 67
        )))
        for code in list(range(59, 69)) + [87, 88] + list(range(183, 195)):
            self.assertIsNone(hotkey.validate(hotkey.Hotkey(key=code)))

    def test_matcher(self):
        matcher = hotkey.Matcher(hotkey.default())
        self.assertEqual(matcher.feed(97, 1), "press")
        self.assertIsNone(matcher.feed(97, 2))
        self.assertEqual(matcher.feed(97, 0), "release")
        self.assertIsNone(matcher.feed(97, 0))

        combo = hotkey.Hotkey(frozenset({hotkey.KEY_LEFTALT}), 67)
        matcher = hotkey.Matcher(combo.to_json())
        self.assertIsNone(matcher.feed(56, 1))
        self.assertEqual(matcher.feed(67, 1), "press")
        self.assertIsNone(matcher.feed(67, 2))
        self.assertEqual(matcher.feed(56, 0), "release")
        self.assertIsNone(matcher.feed(67, 0))

        matcher = hotkey.Matcher(combo)
        self.assertIsNone(matcher.feed(56, 1))
        self.assertEqual(matcher.feed(67, 1), "press")
        self.assertEqual(matcher.feed(67, 0), "release")

        self.assertEqual(matcher.feed(1, 1), "esc")
        self.assertIsNone(matcher.feed(1, 0))

        matcher = hotkey.Matcher(combo)
        self.assertIsNone(matcher.feed(56, 1))
        matcher.reset()
        self.assertIsNone(matcher.feed(67, 1))
        self.assertEqual(matcher.feed(56, 1), "press")

    def test_capture(self):
        capture = hotkey.Capture()
        self.assertIsNone(capture.feed(56, 1))
        self.assertIsNone(capture.feed(67, 1))
        self.assertIsNone(capture.feed(67, 2))
        self.assertIsNone(capture.feed(67, 0))
        result = capture.feed(56, 0)
        self.assertEqual(result, hotkey.Hotkey(frozenset({56}), 67))

        capture = hotkey.Capture()
        self.assertIsNone(capture.feed(97, 1))
        result = capture.feed(97, 0)
        self.assertEqual(result, hotkey.Hotkey(frozenset({97}), None))

        capture = hotkey.Capture()
        self.assertIsNone(capture.feed(hotkey.KEY_A, 1))
        result = capture.feed(hotkey.KEY_A, 0)
        self.assertIsInstance(result, str)

        capture = hotkey.Capture()
        self.assertEqual(capture.feed(hotkey.KEY_ESC, 1), "cancelled")
        self.assertIsNone(capture.feed(hotkey.KEY_ESC, 0))
        self.assertIsNone(capture.feed(hotkey.KEY_ESC, 2))

        capture = hotkey.Capture()
        self.assertIsNone(capture.feed(hotkey.KEY_A, 1))
        self.assertIsNone(capture.feed(hotkey.KEY_L, 1))
        self.assertIsNone(capture.feed(hotkey.KEY_A, 0))
        result = capture.feed(hotkey.KEY_L, 0)
        self.assertIsInstance(result, str)


class TempHomeTestCase(unittest.TestCase):
    def setUp(self):
        self._temp = tempfile.TemporaryDirectory()
        self.home = pathlib.Path(self._temp.name)
        self._env = mock.patch.dict(os.environ, {"HOME": str(self.home)})
        self._env.start()

    def tearDown(self):
        self._env.stop()
        self._temp.cleanup()


class ConfigTests(TempHomeTestCase):
    def test_defaults_save_update_and_permissions(self):
        loaded = config.load()
        self.assertEqual(loaded["theme"], "light")
        self.assertEqual(loaded["ink_mode"], "auto")
        self.assertEqual(config._normalize({"theme": "dark"})["ink_mode"], "auto")
        self.assertIsNone(loaded["hud_pos"])
        self.assertEqual(
            hotkey.Hotkey.from_json(loaded["hotkey"]), hotkey.default()
        )
        self.assertFalse(config.settings_path().exists())

        combo = hotkey.Hotkey(frozenset({hotkey.KEY_LEFTALT}), 67)
        updated = config.update(theme="dark", hud_pos=[12, 34], hotkey=combo, ink_mode="light")
        self.assertEqual(updated["ink_mode"], "light")
        self.assertEqual(updated["theme"], "dark")
        self.assertEqual(updated["hud_pos"], [12, 34])
        self.assertEqual(updated["hotkey"], {"modifiers": [56], "key": 67})

        loaded = config.load()
        self.assertEqual(loaded, updated)
        target = config.settings_path()
        self.assertEqual(target, self.home / ".config" / "inkvoice" / "settings.json")
        self.assertEqual(stat.S_IMODE(target.stat().st_mode), 0o600)
        self.assertEqual(stat.S_IMODE(target.parent.stat().st_mode), 0o700)
        self.assertEqual([p.name for p in target.parent.iterdir()], ["settings.json"])

    def test_provider_order(self):
        self.assertEqual(config.load()["provider_order"], ["siliconflow", "bailian", "deepseek"])
        config.update(provider_order=["bailian", "bailian", None, "invalid", "siliconflow"])
        self.assertEqual(config.load()["provider_order"], ["bailian", "siliconflow"])
        config.update(provider_order=["deepseek"])
        config.update(theme="dark")
        self.assertEqual(config.load()["provider_order"], ["deepseek"])

    def test_corrupted_and_invalid_values_fall_back(self):
        target = config.settings_path()
        target.parent.mkdir(parents=True)
        target.write_text("{not valid json", encoding="utf-8")
        loaded = config.load()
        self.assertEqual(loaded["theme"], "light")
        self.assertIsNone(loaded["hud_pos"])
        self.assertEqual(
            hotkey.Hotkey.from_json(loaded["hotkey"]), hotkey.default()
        )

        config.save({
            "hotkey": {"modifiers": [], "key": hotkey.KEY_A},
            "hud_pos": [1],
            "theme": "neon",
        })
        loaded = config.load()
        self.assertEqual(loaded["theme"], "light")
        self.assertIsNone(loaded["hud_pos"])
        self.assertEqual(
            hotkey.Hotkey.from_json(loaded["hotkey"]), hotkey.default()
        )

        target.write_text(json.dumps({
            "hotkey": json.dumps({"modifiers": [56], "key": 67}),
            "hud_pos": [7, 8],
            "theme": "dark",
        }), encoding="utf-8")
        loaded = config.load()
        self.assertEqual(loaded["theme"], "dark")
        self.assertEqual(loaded["hud_pos"], [7, 8])
        self.assertEqual(loaded["hotkey"], {"modifiers": [56], "key": 67})


class UsageTests(TempHomeTestCase):
    def test_bailian_does_not_reset_legacy_counters(self):
        usage.record("siliconflow", "first", 1)
        usage.record("deepseek", "second", 2)
        original = usage.today()
        usage.record("bailian", "third", 2.1)
        result = usage.today()
        third = result.pop("bailian")
        self.assertEqual(result, original)
        self.assertEqual((third["requests"], third["seconds"]), (1, 3))

    def test_records_rounding_switching_and_permissions(self):
        self.assertEqual(usage.today(), {})
        digest_a = hashlib.sha256(b"sk-secret-alpha").hexdigest()[:12]
        digest_b = hashlib.sha256(b"sk-secret-beta").hexdigest()[:12]
        digest_c = hashlib.sha256(b"sk-secret-gamma").hexdigest()[:12]

        usage.record("siliconflow", "sk-secret-alpha", 1.01)
        self.assertEqual(usage.today(), {
            "siliconflow": {"requests": 1, "seconds": 2, "key": digest_a}
        })
        usage.record("siliconflow", "sk-secret-alpha", 0.1)
        usage.record("deepseek", "sk-secret-beta", 2.0)
        stats = usage.today()
        self.assertEqual(stats["siliconflow"],
                         {"requests": 2, "seconds": 3, "key": digest_a})
        self.assertEqual(stats["deepseek"],
                         {"requests": 1, "seconds": 2, "key": digest_b})

        usage.record("siliconflow", "sk-secret-gamma", 0.01)
        self.assertEqual(usage.today()["siliconflow"],
                         {"requests": 1, "seconds": 1, "key": digest_c})
        usage.record("siliconflow", "sk-secret-alpha", 0.0)
        self.assertEqual(usage.today()["siliconflow"],
                         {"requests": 3, "seconds": 3, "key": digest_a})

        target = usage.usage_path()
        raw = target.read_text(encoding="utf-8")
        self.assertNotIn("sk-secret-alpha", raw)
        self.assertNotIn("sk-secret-beta", raw)
        self.assertNotIn("sk-secret-gamma", raw)
        self.assertIn(digest_a, raw)
        self.assertEqual(target, self.home / ".local" / "share" / "inkvoice" / "usage.json")
        self.assertEqual(stat.S_IMODE(target.stat().st_mode), 0o600)
        self.assertEqual(stat.S_IMODE(target.parent.stat().st_mode), 0o700)

    def test_corrupted_file_and_local_day_reset(self):
        target = usage.usage_path()
        target.parent.mkdir(parents=True)
        target.write_text("broken", encoding="utf-8")
        self.assertEqual(usage.today(), {})

        with mock.patch.object(usage, "_today_key", return_value="2030-01-01"):
            usage.record("siliconflow", "sk-a", 1.0)
            self.assertEqual(usage.today()["siliconflow"],
                             {"requests": 1, "seconds": 1,
                              "key": hashlib.sha256(b"sk-a").hexdigest()[:12]})
        with mock.patch.object(usage, "_today_key", return_value="2030-01-02"):
            self.assertEqual(usage.today(), {})
            usage.record("deepseek", "sk-d", 0.2)
            stats = usage.today()
            self.assertEqual(list(stats.keys()), ["deepseek"])
            self.assertEqual(stats["deepseek"]["requests"], 1)
            self.assertEqual(stats["deepseek"]["seconds"], 1)

    def test_invalid_inputs_ignored_and_thread_safety(self):
        usage.record("unknown", "sk-x", 1.0)
        usage.record("siliconflow", "", 1.0)
        self.assertEqual(usage.today(), {})

        threads_count = 6
        per_thread = 5
        barrier = threading.Barrier(threads_count)
        errors = []

        def worker():
            try:
                barrier.wait(timeout=5)
                for _ in range(per_thread):
                    usage.record("siliconflow", "sk-thread", 0.1)
            except Exception as exc:
                errors.append(exc)

        threads = [threading.Thread(target=worker) for _ in range(threads_count)]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join(timeout=10)
        self.assertEqual(errors, [])
        stats = usage.today()["siliconflow"]
        self.assertEqual(stats["requests"], threads_count * per_thread)
        self.assertEqual(stats["seconds"], threads_count * per_thread)


if __name__ == "__main__":
    unittest.main()
