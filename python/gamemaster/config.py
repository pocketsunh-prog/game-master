"""Configuration: where the DeepSeek API key and model live.

Search order (first hit wins):
  1. ``--config PATH``
  2. ``GAMEMASTER_CONFIG`` environment variable
  3. ``./config.json`` (next to where you run the app)
  4. ``%APPDATA%\\GameMaster\\config.json``

Environment variables override individual fields of the loaded file, so a key
can be kept out of the file entirely:
  ``DEEPSEEK_API_KEY``, ``GAMEMASTER_MODEL``, ``GAMEMASTER_BASE_URL``,
  ``GAMEMASTER_TIMEOUT``.
"""

from __future__ import annotations

import json
import os
from dataclasses import dataclass, field
from pathlib import Path

DEFAULT_BASE_URL = "https://api.deepseek.com"
DEFAULT_MODEL = "deepseek-chat"
DEFAULT_TIMEOUT = 60.0
CONFIG_FILENAME = "config.json"

EXAMPLE_CONFIG = {
    "deepseek": {
        "api_key": "sk-your-key-here",
        "model": DEFAULT_MODEL,
        "base_url": DEFAULT_BASE_URL,
        "timeout_seconds": DEFAULT_TIMEOUT,
        "temperature": 0,
    }
}


class ConfigError(RuntimeError):
    pass


@dataclass
class DeepSeekSettings:
    api_key: str = ""
    model: str = DEFAULT_MODEL
    base_url: str = DEFAULT_BASE_URL
    timeout: float = DEFAULT_TIMEOUT
    temperature: float = 0.0

    @property
    def configured(self) -> bool:
        return bool(self.api_key.strip())

    def masked_key(self) -> str:
        key = self.api_key.strip()
        if not key:
            return "(not set)"
        if len(key) <= 8:
            return key[0] + "*" * (len(key) - 1)
        return f"{key[:6]}...{key[-4:]}"


@dataclass
class Config:
    deepseek: DeepSeekSettings = field(default_factory=DeepSeekSettings)
    source: Path | None = None
    searched: list[Path] = field(default_factory=list)


def appdata_dir() -> Path:
    root = os.environ.get("APPDATA")
    if root:
        return Path(root) / "GameMaster"
    return Path.home() / ".gamemaster"


def default_config_path() -> Path:
    return appdata_dir() / CONFIG_FILENAME


def config_candidates() -> list[Path]:
    candidates: list[Path] = []
    env_path = os.environ.get("GAMEMASTER_CONFIG")
    if env_path:
        candidates.append(Path(env_path).expanduser())
    candidates.append(Path.cwd() / CONFIG_FILENAME)
    candidates.append(default_config_path())
    return candidates


def _read_json(path: Path) -> dict:
    try:
        text = path.read_text(encoding="utf-8-sig")
    except OSError as exc:
        raise ConfigError(f"Cannot read {path}: {exc}") from exc
    try:
        data = json.loads(text)
    except json.JSONDecodeError as exc:
        raise ConfigError(f"{path} is not valid JSON: {exc}") from exc
    if not isinstance(data, dict):
        raise ConfigError(f"{path} must contain a JSON object.")
    return data


def _number(value, fallback: float, name: str) -> float:
    try:
        return float(value)
    except (TypeError, ValueError):
        raise ConfigError(f"{name} must be a number, got {value!r}") from None


def load_config(explicit: str | os.PathLike | None = None) -> Config:
    searched: list[Path] = []
    path: Path | None = None

    if explicit:
        candidate = Path(explicit).expanduser()
        searched.append(candidate)
        if not candidate.exists():
            raise ConfigError(f"Config file not found: {candidate}")
        path = candidate
    else:
        for candidate in config_candidates():
            searched.append(candidate)
            if candidate.exists():
                path = candidate
                break

    data: dict = {}
    if path is not None:
        data = _read_json(path)

    section = data.get("deepseek", data)
    if not isinstance(section, dict):
        raise ConfigError("The 'deepseek' section must be a JSON object.")

    settings = DeepSeekSettings(
        api_key=str(section.get("api_key", "") or ""),
        model=str(section.get("model", DEFAULT_MODEL) or DEFAULT_MODEL),
        base_url=str(section.get("base_url", DEFAULT_BASE_URL) or DEFAULT_BASE_URL),
        timeout=_number(section.get("timeout_seconds", DEFAULT_TIMEOUT), DEFAULT_TIMEOUT,
                        "timeout_seconds"),
        temperature=_number(section.get("temperature", 0), 0, "temperature"),
    )

    # Environment overrides win over the file.
    if os.environ.get("DEEPSEEK_API_KEY"):
        settings.api_key = os.environ["DEEPSEEK_API_KEY"]
    if os.environ.get("GAMEMASTER_MODEL"):
        settings.model = os.environ["GAMEMASTER_MODEL"]
    if os.environ.get("GAMEMASTER_BASE_URL"):
        settings.base_url = os.environ["GAMEMASTER_BASE_URL"]
    if os.environ.get("GAMEMASTER_TIMEOUT"):
        settings.timeout = _number(
            os.environ["GAMEMASTER_TIMEOUT"], settings.timeout, "GAMEMASTER_TIMEOUT"
        )

    return Config(deepseek=settings, source=path, searched=searched)


def write_example_config(path: str | os.PathLike | None = None,
                         force: bool = False) -> Path:
    target = Path(path).expanduser() if path else default_config_path()
    if target.exists() and not force:
        raise ConfigError(f"{target} already exists (use --force to overwrite).")
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps(EXAMPLE_CONFIG, indent=2) + "\n", encoding="utf-8")
    return target


def require_api_key(config: Config) -> str:
    key = config.deepseek.api_key.strip()
    if key:
        return key
    searched = ", ".join(str(p) for p in config.searched) or "(none)"
    raise ConfigError(
        "No DeepSeek API key configured.\n"
        "  Run:  python -m gamemaster config init\n"
        f"  Then put your key in {default_config_path()}\n"
        "  Or set the DEEPSEEK_API_KEY environment variable.\n"
        f"  Looked in: {searched}"
    )
