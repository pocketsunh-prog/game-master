"""DeepSeek client tests against a local HTTP server (no real API calls)."""

from __future__ import annotations

import json
import sys
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from gamemaster.ai import AIError, DeepSeekClient, parse_json_content  # noqa: E402


class _Handler(BaseHTTPRequestHandler):
    def do_POST(self):  # noqa: N802 - base class name
        length = int(self.headers.get("Content-Length", "0"))
        raw = self.rfile.read(length)
        self.server.requests.append(
            {
                "path": self.path,
                "authorization": self.headers.get("Authorization"),
                "body": json.loads(raw.decode("utf-8")),
            }
        )
        status = self.server.statuses.pop(0) if self.server.statuses else 200
        if status >= 400:
            payload = {"error": {"message": self.server.error_message}}
        else:
            payload = {
                "choices": [
                    {
                        "index": 0,
                        "message": {"role": "assistant", "content": self.server.content},
                        "finish_reason": "stop",
                    }
                ],
                "usage": {"prompt_tokens": 10, "completion_tokens": 5, "total_tokens": 15},
            }
        body = json.dumps(payload).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


class AIClientTests(unittest.TestCase):
    def setUp(self):
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), _Handler)
        self.server.requests = []
        self.server.statuses = []
        self.server.content = '{"attempts": []}'
        self.server.error_message = "invalid api key"
        self.thread = threading.Thread(
            target=self.server.serve_forever, daemon=True
        )
        self.thread.start()
        self.base_url = f"http://127.0.0.1:{self.server.server_port}"

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=2)

    def client(self, **kwargs):
        options = dict(
            api_key="sk-test",
            model="deepseek-chat",
            base_url=self.base_url,
            timeout=5,
            max_retries=0,
            retry_backoff=0.01,
        )
        options.update(kwargs)
        return DeepSeekClient(**options)

    def test_successful_request(self):
        self.server.content = '{"summary": "ok", "attempts": []}'
        reply = self.client().chat_json("system prompt", "user prompt")
        self.assertEqual(reply["summary"], "ok")
        self.assertIn("_usage", reply)

        request = self.server.requests[0]
        self.assertEqual(request["path"], "/chat/completions")
        self.assertEqual(request["authorization"], "Bearer sk-test")
        self.assertEqual(request["body"]["model"], "deepseek-chat")
        self.assertEqual(
            request["body"]["response_format"], {"type": "json_object"}
        )
        self.assertEqual(request["body"]["messages"][0]["role"], "system")

    def test_401_is_not_retried(self):
        self.server.statuses = [401, 200]
        with self.assertRaises(AIError) as caught:
            self.client(max_retries=2).chat_json("s", "u")
        self.assertIn("401", str(caught.exception))
        self.assertIn("API key", str(caught.exception))
        self.assertEqual(len(self.server.requests), 1)

    def test_500_is_retried(self):
        self.server.statuses = [500, 200]
        self.server.content = '{"summary": "second try"}'
        reply = self.client(max_retries=1).chat_json("s", "u")
        self.assertEqual(reply["summary"], "second try")
        self.assertEqual(len(self.server.requests), 2)

    def test_500_exhausts_retries(self):
        self.server.statuses = [500, 500]
        with self.assertRaises(AIError):
            self.client(max_retries=1).chat_json("s", "u")
        self.assertEqual(len(self.server.requests), 2)

    def test_fenced_json_is_accepted(self):
        self.server.content = '```json\n{"summary": "fenced"}\n```'
        reply = self.client().chat_json("s", "u")
        self.assertEqual(reply["summary"], "fenced")

    def test_json_mode_fallback_when_rejected(self):
        # Some models reject response_format; the client retries without it.
        self.server.statuses = [400, 200]
        self.server.error_message = "response_format is not supported by this model"
        self.server.content = '{"summary": "fallback"}'
        reply = self.client(max_retries=0).chat_json("s", "u")
        self.assertEqual(reply["summary"], "fallback")
        self.assertEqual(len(self.server.requests), 2)
        self.assertIn("response_format", self.server.requests[0]["body"])
        self.assertNotIn("response_format", self.server.requests[1]["body"])

    def test_malformed_json(self):
        self.server.content = "this is not json"
        with self.assertRaises(AIError):
            self.client().chat_json("s", "u")

    def test_missing_key(self):
        with self.assertRaises(AIError):
            DeepSeekClient(api_key="").chat_json("s", "u")

    def test_parse_json_content_extracts_object(self):
        parsed = parse_json_content('prefix {"a": 1} suffix')
        self.assertEqual(parsed, {"a": 1})


if __name__ == "__main__":
    unittest.main()
