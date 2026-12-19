"""Screenshot analysis through any OpenAI-compatible vision model.

Configured separately from the text planner in ``config.json``:

    "vision": {
      "api_key": "sk-...",          // empty -> uses deepseek.api_key
      "model": "gpt-4o-mini",       // required: a multimodal model
      "base_url": "https://api.openai.com/v1",
      "timeout_seconds": 60
    }

If no vision model is configured, the MCP ``analyze_screen`` tool falls back to
Windows OCR (see ``ocr.py``) and still returns the screenshot image, so a
multimodal MCP client can analyse it itself.
"""

from __future__ import annotations

import base64
import json
import socket
import time
import urllib.error
import urllib.request

from .ai import AIError, RETRYABLE_STATUS
from .config import Config

VISION_SYSTEM_PROMPT = """\
You are looking at a screenshot of a game running on Windows. The user is
using a memory scanner (Cheat Engine style) to inspect and edit values in the
game's process.

Describe what is on screen and identify values that could be scanned or
edited: numeric stats, counters, currencies, ability ratings, levels, max
values, timers, coordinates. For each one give:
- the visible label/text,
- the number you can actually read (never invent numbers),
- a likely memory type: int32 for most counters, int64 for large amounts,
  byte or int16 for small bounded stats (for example 0-99 abilities),
  float for decimals,
- any grouping on screen that suggests fields sit adjacent in memory.

Finish with 2-5 concrete suggested next scan steps. Be concise and structured.
"""


class VisionClient:
    def __init__(
        self,
        api_key: str,
        model: str,
        base_url: str,
        timeout: float = 60.0,
        max_retries: int = 2,
        retry_backoff: float = 1.5,
    ) -> None:
        self.api_key = (api_key or "").strip()
        self.model = (model or "").strip()
        self.base_url = (base_url or "").rstrip("/")
        self.timeout = float(timeout)
        self.max_retries = max(0, int(max_retries))
        self.retry_backoff = max(0.0, float(retry_backoff))

    @property
    def endpoint(self) -> str:
        return self.base_url + "/chat/completions"

    @classmethod
    def from_config(cls, config: Config) -> "VisionClient":
        settings = config.vision
        if not settings.model.strip():
            raise AIError(
                "No vision model configured. Add a 'vision' section to config.json "
                "with a multimodal model, e.g. \"model\": \"gpt-4o-mini\", "
                "\"base_url\": \"https://api.openai.com/v1\", \"api_key\": \"sk-...\". "
                "Or ask the MCP client to look at capture_screen's image directly."
            )
        if not settings.api_key.strip():
            raise AIError(
                "No API key for the vision model. Set vision.api_key (or "
                "deepseek.api_key) in config.json, or GAMEMASTER_VISION_API_KEY."
            )
        if not settings.base_url.strip():
            raise AIError("No base_url for the vision model (set vision.base_url).")
        return cls(
            api_key=settings.api_key,
            model=settings.model,
            base_url=settings.base_url,
            timeout=settings.timeout,
        )

    def analyze(
        self,
        png: bytes,
        question: str,
        system: str | None = None,
        max_tokens: int = 900,
    ) -> str:
        if not self.api_key:
            raise AIError("No API key for the vision model.")
        image_b64 = base64.b64encode(png).decode("ascii")
        payload = {
            "model": self.model,
            "messages": [
                {"role": "system", "content": system or VISION_SYSTEM_PROMPT},
                {
                    "role": "user",
                    "content": [
                        {"type": "text", "text": question},
                        {
                            "type": "image_url",
                            "image_url": {"url": f"data:image/png;base64,{image_b64}"},
                        },
                    ],
                },
            ],
            "temperature": 0,
            "max_tokens": int(max_tokens),
            "stream": False,
        }
        body = json.dumps(payload).encode("utf-8")
        headers = {
            "Content-Type": "application/json",
            "Accept": "application/json",
            "Authorization": f"Bearer {self.api_key}",
        }

        attempts = 0
        while True:
            try:
                raw = self._post(headers, body)
                data = json.loads(raw.decode("utf-8"))
                return self._extract_text(data)
            except AIError as exc:
                if not exc.retryable or attempts >= self.max_retries:
                    raise
                attempts += 1
                time.sleep(self.retry_backoff * attempts)

    def _post(self, headers: dict, body: bytes) -> bytes:
        request = urllib.request.Request(
            self.endpoint, data=body, headers=headers, method="POST"
        )
        try:
            with urllib.request.urlopen(request, timeout=self.timeout) as response:
                return response.read()
        except urllib.error.HTTPError as exc:
            try:
                detail = self._error_detail(exc)
            finally:
                exc.close()
            code = exc.code
            if code == 401:
                message = "Vision model rejected the API key (401). Check vision.api_key."
            elif code == 429:
                message = "Vision model rate limit reached (429). Try again shortly."
            elif code in RETRYABLE_STATUS:
                message = f"Vision server error ({code})."
            elif code == 400:
                message = (
                    "Vision request failed (400). The configured vision.model may not "
                    "accept images; use a multimodal model in config.json's [vision] "
                    "section."
                )
            else:
                message = f"Vision request failed ({code})."
            if detail:
                message += f"\n  {detail}"
            raise AIError(message, retryable=code in RETRYABLE_STATUS, status=code) from exc
        except (TimeoutError, socket.timeout) as exc:
            raise AIError(
                f"Vision model did not answer within {self.timeout:.0f}s. "
                "Increase vision.timeout_seconds if the model is slow."
            ) from exc
        except urllib.error.URLError as exc:
            reason = getattr(exc, "reason", exc)
            raise AIError(
                f"Could not reach vision model at {self.endpoint}: {reason}. "
                "Check your network or proxy settings."
            ) from exc
        except OSError as exc:
            raise AIError(f"Network error talking to vision model: {exc}") from exc

    @staticmethod
    def _error_detail(exc: urllib.error.HTTPError) -> str:
        try:
            raw = exc.read().decode("utf-8", "replace")
        except Exception:
            return ""
        try:
            data = json.loads(raw)
            error = data.get("error")
            if isinstance(error, dict):
                return str(error.get("message") or "").strip()
            if isinstance(error, str):
                return error.strip()
        except (ValueError, AttributeError):
            pass
        return raw.strip()[:300]

    @staticmethod
    def _extract_text(data: dict) -> str:
        choices = data.get("choices")
        if not isinstance(choices, list) or not choices:
            raise AIError("Vision model returned no choices.")
        message = choices[0].get("message") or {}
        content = message.get("content")
        if isinstance(content, list):
            # Some providers return content parts instead of a plain string.
            parts = [
                str(part.get("text", ""))
                for part in content
                if isinstance(part, dict) and part.get("type") in (None, "text")
            ]
            content = "\n".join(p for p in parts if p)
        if not isinstance(content, str) or not content.strip():
            raise AIError("Vision model returned an empty answer.")
        return content.strip()
