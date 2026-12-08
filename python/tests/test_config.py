"""Config loading, env overrides and the API-key requirement."""

from __future__ import annotations

import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from gamemaster.config import (  # noqa: E402
    ConfigError,
    default_config_path,
    load_config,
    require_api_key,
    write_example_config,
)


class ConfigTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.path = Path(self.temp.name) / "config.json"

    def write(self, data):
        self.path.write_text(json.dumps(data), encoding="utf-8")

    def test_loads_key_and_model(self):
        self.write(
            {
                "deepseek": {
                    "api_key": "sk-abc",
                    "model": "deepseek-reasoner",
                    "base_url": "https://example.test",
                    "timeout_seconds": 12,
                    "temperature": 0.2,
                }
            }
        )
        config = load_config(self.path)
        self.assertEqual(config.deepseek.api_key, "sk-abc")
        self.assertEqual(config.deepseek.model, "deepseek-reasoner")
        self.assertEqual(config.deepseek.base_url, "https://example.test")
        self.assertEqual(config.deepseek.timeout, 12)
        self.assertEqual(config.deepseek.temperature, 0.2)

    def test_missing_file_raises(self):
        with self.assertRaises(ConfigError):
            load_config(Path(self.temp.name) / "nope.json")

    def test_invalid_json_raises(self):
        self.path.write_text("{not json", encoding="utf-8")
        with self.assertRaises(ConfigError):
            load_config(self.path)

    def test_env_key_overrides_file(self):
        self.write({"deepseek": {"api_key": "from-file"}})
        with mock.patch.dict(os.environ, {"DEEPSEEK_API_KEY": "from-env"}):
            config = load_config(self.path)
        self.assertEqual(config.deepseek.api_key, "from-env")

    def test_env_model_overrides_file(self):
        self.write({"deepseek": {"api_key": "k", "model": "deepseek-chat"}})
        with mock.patch.dict(os.environ, {"GAMEMASTER_MODEL": "deepseek-reasoner"}):
            config = load_config(self.path)
        self.assertEqual(config.deepseek.model, "deepseek-reasoner")

    def test_missing_key_is_actionable(self):
        self.write({"deepseek": {"api_key": ""}})
        config = load_config(self.path)
        with self.assertRaises(ConfigError) as caught:
            require_api_key(config)
        message = str(caught.exception)
        self.assertIn("config init", message)
        self.assertIn("DEEPSEEK_API_KEY", message)

    def test_key_mask(self):
        self.write({"deepseek": {"api_key": "sk-1234567890abcdef"}})
        config = load_config(self.path)
        masked = config.deepseek.masked_key()
        self.assertNotIn("1234567890", masked)
        self.assertTrue(masked.startswith("sk-123"))
        self.assertTrue(masked.endswith("cdef"))

    def test_example_config_can_be_written(self):
        target = Path(self.temp.name) / "nested" / "config.json"
        written = write_example_config(target)
        self.assertEqual(written, target)
        data = json.loads(target.read_text(encoding="utf-8"))
        self.assertIn("deepseek", data)
        with self.assertRaises(ConfigError):
            write_example_config(target)
        write_example_config(target, force=True)

    def test_default_path_uses_appdata(self):
        with mock.patch.dict(os.environ, {"APPDATA": self.temp.name}):
            path = default_config_path()
        self.assertEqual(path, Path(self.temp.name) / "GameMaster" / "config.json")


if __name__ == "__main__":
    unittest.main()
