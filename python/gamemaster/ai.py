"""Minimal DeepSeek chat client (stdlib only, no SDK).

Uses the OpenAI-compatible ``/chat/completions`` endpoint with
``response_format: json_object`` so the planner gets structured output.
"""

from __future__ import annotations

import json
import socket
import time
import urllib.error
import urllib.request

RETRYABLE_STATUS = {429, 500, 502, 503, 504}


class AIError(RuntimeError):
    """Any failure talking to the model, with a message fit for a user."""

    def __init__(
        self, message: str, retryable: bool = False, status: int | None = None
    ) -> None:
        super().__init__(message)
        self.retryable = retryable
        self.status = status


class DeepSeekClient:
    def __init__(
        self,
        api_key: str,
        model: str = "deepseek-chat",
        base_url: str = "https://api.deepseek.com",
        timeout: float = 60.0,
        temperature: float = 0.0,
        max_retries: int = 2,
        retry_backoff: float = 1.5,
    ) -> None:
        self.api_key = (api_key or "").strip()
        self.model = model or "deepseek-chat"
        self.base_url = (base_url or "https://api.deepseek.com").rstrip("/")
        self.timeout = float(timeout)
        self.temperature = float(temperature)
        self.max_retries = max(0, int(max_retries))
        self.retry_backoff = max(0.0, float(retry_backoff))

    @property
    def endpoint(self) -> str:
        return self.base_url + "/chat/completions"

    def chat_json(
        self,
        system: str,
        user: str,
        max_tokens: int = 900,
        temperature: float | None = None,
    ) -> dict:
        if not self.api_key:
            raise AIError(
                "No DeepSeek API key. Run `python -m gamemaster config init` "
                "and put the key in config.json, or set DEEPSEEK_API_KEY."
            )

        payload = {
            "model": self.model,
            "messages": [
                {"role": "system", "content": system},
                {"role": "user", "content": user},
            ],
            "temperature": self.temperature if temperature is None else temperature,
            "max_tokens": int(max_tokens),
            "stream": False,
            "response_format": {"type": "json_object"},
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
                return self._extract(data)
            except AIError as exc:
                # Some models reject response_format; the prompts already ask
                # for JSON, so drop it and try once more.
                if (
                    exc.status == 400
                    and "response_format" in str(exc).lower()
                    and "response_format" in payload
                ):
                    payload.pop("response_format", None)
                    body = json.dumps(payload).encode("utf-8")
                    continue
                if not exc.retryable or attempts >= self.max_retries:
                    raise
                attempts += 1
                time.sleep(self.retry_backoff * attempts)

    # -- internals ---------------------------------------------------------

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
                message = (
                    "DeepSeek rejected the API key (401). Check deepseek.api_key "
                    "in your config file."
                )
            elif code == 402:
                message = "DeepSeek reports insufficient balance (402)."
            elif code == 429:
                message = "DeepSeek rate limit reached (429). Try again shortly."
            elif code in RETRYABLE_STATUS:
                message = f"DeepSeek server error ({code})."
            else:
                message = f"DeepSeek request failed ({code})."
            if detail:
                message += f"\n  {detail}"
            error = AIError(
                message, retryable=code in RETRYABLE_STATUS, status=code
            )
            raise error from exc
        except (TimeoutError, socket.timeout) as exc:
            raise AIError(
                f"DeepSeek did not answer within {self.timeout:.0f}s. "
                "Increase timeout_seconds in the config if the model is slow."
            ) from exc
        except urllib.error.URLError as exc:
            reason = getattr(exc, "reason", exc)
            raise AIError(
                f"Could not reach DeepSeek at {self.endpoint}: {reason}. "
                "Check your network or proxy settings."
            ) from exc
        except OSError as exc:
            raise AIError(f"Network error talking to DeepSeek: {exc}") from exc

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
    def _extract(data: dict) -> dict:
        choices = data.get("choices")
        if not isinstance(choices, list) or not choices:
            raise AIError("DeepSeek returned no choices.")
        message = choices[0].get("message") or {}
        content = message.get("content")
        if not isinstance(content, str) or not content.strip():
            raise AIError("DeepSeek returned an empty answer.")

        parsed = parse_json_content(content)
        usage = data.get("usage") if isinstance(data.get("usage"), dict) else {}
        parsed["_usage"] = usage
        return parsed


def parse_json_content(content: str) -> dict:
    """Parses a model answer that should be JSON, tolerating code fences."""
    text = content.strip()
    if text.startswith("```"):
        lines = text.splitlines()
        if lines:
            lines = lines[1:]
        if lines and lines[-1].strip().startswith("```"):
            lines = lines[:-1]
        text = "\n".join(lines).strip()

    try:
        value = json.loads(text)
    except json.JSONDecodeError:
        start = text.find("{")
        end = text.rfind("}")
        if start < 0 or end <= start:
            raise AIError(
                "DeepSeek did not return JSON. Raw answer: " + text[:400]
            ) from None
        try:
            value = json.loads(text[start : end + 1])
        except json.JSONDecodeError as exc:
            raise AIError(
                f"DeepSeek returned malformed JSON ({exc}). Raw answer: {text[:400]}"
            ) from None

    if not isinstance(value, dict):
        raise AIError("DeepSeek returned JSON that is not an object.")
    return value
