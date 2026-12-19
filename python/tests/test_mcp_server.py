"""MCP server tests: protocol, stdio workflow against DummyTarget, AI tools."""

from __future__ import annotations

import json
import os
import re
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

PYTHON_DIR = Path(__file__).resolve().parents[1]
REPO_ROOT = PYTHON_DIR.parent
sys.path.insert(0, str(PYTHON_DIR))

from gamemaster.mcp_server import GameMasterMcpServer  # noqa: E402
from gamemaster.ocr import OcrError, ocr_image  # noqa: E402

SERVER_SCRIPT = PYTHON_DIR / "mcp_server.py"
DUMMY_TARGET = REPO_ROOT / "bin" / "DummyTarget.exe"


def clean_env(appdata: Path | None = None) -> dict:
    env = dict(os.environ)
    for name in (
        "DEEPSEEK_API_KEY",
        "GAMEMASTER_MODEL",
        "GAMEMASTER_BASE_URL",
        "GAMEMASTER_TIMEOUT",
        "GAMEMASTER_VISION_API_KEY",
        "GAMEMASTER_VISION_MODEL",
        "GAMEMASTER_VISION_BASE_URL",
        "GAMEMASTER_VISION_TIMEOUT",
        "GAMEMASTER_CONFIG",
        "GAMEMASTER_DATA_DIR",
    ):
        env.pop(name, None)
    if appdata is not None:
        # Point Game Master's data directory at the temp dir while leaving
        # APPDATA alone: Python finds user-installed packages (numpy) under
        # %APPDATA%\Python, so overriding APPDATA breaks the interpreter.
        env["GAMEMASTER_DATA_DIR"] = str(appdata)
    return env


class McpClient:
    def __init__(self, config_path: Path | None = None, env: dict | None = None):
        args = [sys.executable, "-X", "utf8", str(SERVER_SCRIPT)]
        if config_path is not None:
            args += ["--config", str(config_path)]
        self.proc = subprocess.Popen(
            args,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            env=env or clean_env(),
        )
        self.next_id = 0

    def _read(self) -> dict:
        line = self.proc.stdout.readline()
        if not line:
            stderr = self.proc.stderr.read().decode("utf-8", "replace")
            raise AssertionError(f"MCP server exited early. stderr:\n{stderr[-2000:]}")
        return json.loads(line.decode("utf-8"))

    def notify(self, method: str, params=None) -> None:
        message = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            message["params"] = params
        self.proc.stdin.write((json.dumps(message) + "\n").encode("utf-8"))
        self.proc.stdin.flush()

    def request(self, method: str, params=None) -> dict:
        self.next_id += 1
        message = {"jsonrpc": "2.0", "id": self.next_id, "method": method}
        if params is not None:
            message["params"] = params
        self.proc.stdin.write((json.dumps(message) + "\n").encode("utf-8"))
        self.proc.stdin.flush()
        return self._read()

    def call(self, name: str, arguments: dict | None = None) -> dict:
        response = self.request(
            "tools/call", {"name": name, "arguments": arguments or {}}
        )
        if "error" in response:
            raise AssertionError(f"JSON-RPC error: {response['error']}")
        return response["result"]

    def handshake(self) -> dict:
        response = self.request(
            "initialize",
            {
                "protocolVersion": "2025-06-18",
                "capabilities": {},
                "clientInfo": {"name": "test", "version": "0.1"},
            },
        )
        self.notify("notifications/initialized")
        return response

    def close(self) -> tuple[int, str]:
        try:
            self.proc.stdin.close()
        except OSError:
            pass
        try:
            self.proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            self.proc.wait(timeout=5)
        stderr = self.proc.stderr.read().decode("utf-8", "replace")
        for stream in (self.proc.stdout, self.proc.stderr):
            try:
                if stream:
                    stream.close()
            except OSError:
                pass
        return self.proc.returncode, stderr


def text_of(result: dict) -> str:
    return "\n".join(
        c.get("text", "")
        for c in result.get("content", [])
        if c.get("type") == "text"
    )


class InProcessProtocolTests(unittest.TestCase):
    def test_initialize_and_tool_listing(self):
        server = GameMasterMcpServer(config_path=None)
        try:
            init = server.handle_message(
                {
                    "jsonrpc": "2.0",
                    "id": 1,
                    "method": "initialize",
                    "params": {"protocolVersion": "2025-06-18"},
                }
            )
            result = init["result"]
            self.assertEqual(result["protocolVersion"], "2025-06-18")
            self.assertIn("tools", result["capabilities"])
            self.assertEqual(result["serverInfo"]["name"], "gamemaster")

            listed = server.handle_message(
                {"jsonrpc": "2.0", "id": 2, "method": "tools/list"}
            )
            tools = listed["result"]["tools"]
            names = {t["name"] for t in tools}
            for required in (
                "list_processes",
                "attach_process",
                "first_scan",
                "next_scan",
                "write_value",
                "apply_edits",
                "capture_screen",
                "analyze_screen",
                "ocr_screen",
                "ai_plan",
            ):
                self.assertIn(required, names)
            for tool in tools:
                self.assertEqual(tool["inputSchema"]["type"], "object")
                self.assertIn("inputSchema", tool)
                self.assertTrue(tool["description"])

            unknown = server.handle_message(
                {"jsonrpc": "2.0", "id": 3, "method": "no/such/method"}
            )
            self.assertEqual(unknown["error"]["code"], -32601)

            unknown_tool = server.handle_message(
                {
                    "jsonrpc": "2.0",
                    "id": 4,
                    "method": "tools/call",
                    "params": {"name": "nope", "arguments": {}},
                }
            )
            self.assertTrue(unknown_tool["result"]["isError"])
        finally:
            server.close()

    def test_prompts(self):
        server = GameMasterMcpServer(config_path=None)
        try:
            listed = server.handle_message(
                {"jsonrpc": "2.0", "id": 1, "method": "prompts/list"}
            )
            names = [p["name"] for p in listed["result"]["prompts"]]
            self.assertIn("maximize-game-stats", names)
            got = server.handle_message(
                {
                    "jsonrpc": "2.0",
                    "id": 2,
                    "method": "prompts/get",
                    "params": {
                        "name": "maximize-game-stats",
                        "arguments": {"goal": "all abilities to 99"},
                    },
                }
            )
            text = got["result"]["messages"][0]["content"]["text"]
            self.assertIn("all abilities to 99", text)
            self.assertIn("capture_screen", text)
            self.assertIn("apply_edits", text)
        finally:
            server.close()

    def test_tool_errors_are_reported(self):
        server = GameMasterMcpServer(config_path=None)
        try:
            response = server.handle_message(
                {
                    "jsonrpc": "2.0",
                    "id": 1,
                    "method": "tools/call",
                    "params": {"name": "first_scan", "arguments": {"value": "1"}},
                }
            )
            result = response["result"]
            self.assertTrue(result["isError"])
            self.assertIn("No process attached", text_of(result))
        finally:
            server.close()


class DummyTarget:
    def __init__(self):
        self.proc = subprocess.Popen(
            [str(DUMMY_TARGET)],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            bufsize=1,
        )
        self.lines: list[str] = []
        self.lock = threading.Lock()
        self.reader = threading.Thread(target=self._read, daemon=True)
        self.reader.start()
        self.pid = self._wait_pid()

    def _read(self):
        for line in self.proc.stdout:
            with self.lock:
                self.lines.append(line.rstrip("\r\n"))

    def _wait_pid(self) -> int:
        deadline = time.time() + 10
        while time.time() < deadline:
            with self.lock:
                for line in self.lines:
                    match = re.search(r"\(pid (\d+)\)", line)
                    if match:
                        return int(match.group(1))
            time.sleep(0.05)
        raise AssertionError("DummyTarget did not print its pid")

    def send(self, command: str) -> None:
        self.proc.stdin.write(command + "\n")
        self.proc.stdin.flush()

    def wait_for(self, needle: str, timeout: float = 10.0) -> bool:
        deadline = time.time() + timeout
        while time.time() < deadline:
            with self.lock:
                if any(needle in line for line in self.lines):
                    return True
            time.sleep(0.05)
        return False

    def close(self) -> None:
        if self.proc.poll() is None:
            try:
                self.send("q")
                self.proc.wait(timeout=2)
            except Exception:
                self.proc.kill()
                self.proc.wait(timeout=2)
        for stream in (self.proc.stdin, self.proc.stdout):
            try:
                if stream:
                    stream.close()
            except OSError:
                pass


@unittest.skipUnless(
    sys.platform == "win32" and DUMMY_TARGET.exists(),
    "needs Windows and bin\\DummyTarget.exe",
)
class StdioWorkflowTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.appdata = Path(self.temp.name) / "appdata"
        self.appdata.mkdir()
        self.config = Path(self.temp.name) / "config.json"
        self.config.write_text(
            json.dumps(
                {
                    "deepseek": {"api_key": ""},
                    "vision": {"api_key": "", "model": "", "base_url": ""},
                }
            ),
            encoding="utf-8",
        )
        self.target = DummyTarget()
        self.addCleanup(self.target.close)
        self.client = McpClient(self.config, env=clean_env(self.appdata))
        self.addCleanup(self.client.close)
        self.handshake = self.client.handshake()
        self.assertEqual(self.handshake["result"]["serverInfo"]["name"], "gamemaster")

    def test_scan_edit_and_save_workflow(self):
        client = self.client
        attach = client.call("attach_process", {"process": str(self.target.pid)})
        self.assertFalse(attach["isError"], text_of(attach))
        self.assertIn("DummyTarget", text_of(attach))

        scan = client.call(
            "first_scan", {"value": "75,100,30,120,4200", "limit": 5}
        )
        self.assertFalse(scan["isError"], text_of(scan))
        self.assertEqual(scan["structuredContent"]["count"], 1)
        row = scan["structuredContent"]["rows"][0]
        self.assertEqual(row["value"], "75, 100, 30, 120, 4200")
        address = row["address_int"]

        nearby = client.call("nearby", {"row": 1, "slots": 2})
        self.assertFalse(nearby["isError"], text_of(nearby))
        self.assertTrue(
            any(r["value"] == "75" for r in nearby["structuredContent"]["rows"])
        )

        dry = client.call(
            "apply_edits",
            {"edits": [{"row": 1, "value": 80}], "dry_run": True},
        )
        self.assertFalse(dry["isError"], text_of(dry))
        self.assertEqual(dry["structuredContent"]["applied"], 1)
        self.assertEqual(dry["structuredContent"]["edits"][0]["old"], "75")
        after_dry = client.call("get_results", {"limit": 1})
        self.assertEqual(after_dry["structuredContent"]["rows"][0]["current_value"],
                         "75, 100, 30, 120, 4200")

        write = client.call("write_value", {"row": 1, "value": 80})
        self.assertFalse(write["isError"], text_of(write))
        self.assertEqual(write["structuredContent"]["old"], "75")
        self.assertEqual(write["structuredContent"]["new"], "80")
        live = client.call("get_results", {"limit": 1})
        self.assertEqual(live["structuredContent"]["rows"][0]["current_value"],
                         "80, 100, 30, 120, 4200")

        # Write an explicit address too.
        explicit = client.call(
            "write_value",
            {"address": hex(address), "type": "int32", "value": 4200},
        )
        self.assertFalse(explicit["isError"], text_of(explicit))

        saved = client.call("save_address", {"row": 1, "label": "player"})
        self.assertFalse(saved["isError"], text_of(saved))
        listed = client.call("list_saved")
        self.assertEqual(listed["structuredContent"]["rows"][0]["label"], "player")
        frozen = client.call("freeze_saved", {"row": 1, "frozen": True})
        self.assertTrue(frozen["structuredContent"]["frozen"])
        client.call("freeze_saved", {"row": 1, "frozen": False})
        self.assertTrue(
            (self.appdata / "saves" / "DummyTarget.json").exists()
        )

        bad = client.call("write_value", {"row": 99, "value": 1})
        self.assertTrue(bad["isError"])

    def test_bulk_edit_reaches_the_target(self):
        client = self.client
        client.call("attach_process", {"process": str(self.target.pid)})
        first = client.call("first_scan", {"value": "1000", "limit": 200})
        rows = first["structuredContent"]["rows"]
        self.assertGreater(len(rows), 0)
        edits = [{"row": row["row"], "value": 12345} for row in rows]
        applied = client.call(
            "apply_edits", {"edits": edits, "dry_run": False}
        )
        self.assertFalse(applied["isError"], text_of(applied))
        self.assertEqual(applied["structuredContent"]["applied"], len(rows))
        self.target.send("p")
        self.assertTrue(
            self.target.wait_for("int = 12345"),
            "bulk edit did not reach the target's int",
        )

    def test_capture_screen_tool(self):
        client = self.client
        try:
            result = client.call(
                "capture_screen",
                {
                    "region": [0, 0, 96, 64],
                    "include_image": True,
                    "path": str(Path(self.temp.name) / "shot.png"),
                },
            )
        except AssertionError as exc:
            self.skipTest(f"screen capture unavailable: {exc}")
        if result["isError"]:
            self.skipTest(f"screen capture unavailable: {text_of(result)}")
        payload = result["structuredContent"]
        self.assertEqual((payload["width"], payload["height"]), (96, 64))
        image_items = [c for c in result["content"] if c["type"] == "image"]
        self.assertEqual(len(image_items), 1)
        self.assertEqual(image_items[0]["mimeType"], "image/png")
        import base64

        raw = base64.b64decode(image_items[0]["data"])
        self.assertTrue(raw.startswith(b"\x89PNG\r\n\x1a\n"))

    def test_ocr_tool_image(self):
        screenshot = PYTHON_DIR / "screenshot.png"
        if not screenshot.exists():
            self.skipTest("no screenshot.png fixture")
        try:
            ocr_image(screenshot)
        except OcrError as exc:
            self.skipTest(f"Windows OCR unavailable: {exc}")
        result = self.client.call("ocr_screen", {"image_path": str(screenshot)})
        self.assertFalse(result["isError"], text_of(result))
        self.assertTrue(result["structuredContent"]["lines"])


class MockAIServer:
    def __init__(self):
        self.requests: list[dict] = []
        outer = self

        class Handler(BaseHTTPRequestHandler):
            def do_POST(self):  # noqa: N802
                length = int(self.headers.get("Content-Length", "0"))
                body = json.loads(self.rfile.read(length).decode("utf-8"))
                outer.requests.append(body)
                system = body["messages"][0]["content"]
                if isinstance(system, str) and "You plan scans" in system:
                    content = json.dumps(
                        {
                            "summary": "Array scan for the player record.",
                            "assumptions": ["int32"],
                            "attempts": [
                                {
                                    "mode": "array",
                                    "type": "int32",
                                    "values": [75, 100, 30, 120, 4200],
                                    "why": "fields adjacent",
                                }
                            ],
                            "next_step_hint": "spend gold",
                        }
                    )
                else:
                    content = "MOCK VISION: health bar 75/100, gold 4200 (int32)."
                payload = {
                    "choices": [
                        {
                            "index": 0,
                            "message": {"role": "assistant", "content": content},
                        }
                    ],
                    "usage": {"total_tokens": 10},
                }
                data = json.dumps(payload).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            def log_message(self, *args):
                pass

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()
        self.base_url = f"http://127.0.0.1:{self.server.server_port}"

    def close(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=2)


@unittest.skipUnless(sys.platform == "win32", "needs Windows")
class AIMcpTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.appdata = Path(self.temp.name) / "appdata"
        self.appdata.mkdir()
        self.mock = MockAIServer()
        self.addCleanup(self.mock.close)
        self.config = Path(self.temp.name) / "config.json"
        self.config.write_text(
            json.dumps(
                {
                    "deepseek": {
                        "api_key": "sk-mock",
                        "model": "deepseek-chat",
                        "base_url": self.mock.base_url,
                    },
                    "vision": {
                        "api_key": "sk-vision",
                        "model": "mock-vl",
                        "base_url": self.mock.base_url,
                    },
                }
            ),
            encoding="utf-8",
        )

    def test_ai_plan_and_vision_analysis(self):
        client = McpClient(self.config, env=clean_env(self.appdata))
        self.addCleanup(client.close)
        client.handshake()
        plan = client.call("ai_plan", {"describe": "gold 4200, ammo 30/120"})
        self.assertFalse(plan["isError"], text_of(plan))
        self.assertEqual(
            plan["structuredContent"]["attempts"][0]["values"],
            ["75", "100", "30", "120", "4200"],
        )
        self.assertEqual(
            plan["structuredContent"]["attempts"][0]["type"], "int32"
        )

        screenshot = PYTHON_DIR / "screenshot.png"
        analysis = client.call(
            "analyze_screen",
            {
                "image_path": str(screenshot),
                "question": "What can be edited?",
                "include_image": False,
            },
        )
        self.assertFalse(analysis["isError"], text_of(analysis))
        self.assertEqual(analysis["structuredContent"]["mode"], "vision")
        self.assertEqual(analysis["structuredContent"]["model"], "mock-vl")
        self.assertIn("MOCK VISION", text_of(analysis))
        # The vision request carried an image part.
        vision_requests = [
            r
            for r in self.mock.requests
            if isinstance(r["messages"][-1]["content"], list)
        ]
        self.assertEqual(len(vision_requests), 1)
        image_part = [
            part
            for part in vision_requests[0]["messages"][-1]["content"]
            if part.get("type") == "image_url"
        ][0]
        self.assertTrue(
            image_part["image_url"]["url"].startswith("data:image/png;base64,")
        )

    def test_ocr_fallback_without_vision_model(self):
        config = Path(self.temp.name) / "novision.json"
        config.write_text(
            json.dumps({"deepseek": {"api_key": ""}, "vision": {"model": ""}}),
            encoding="utf-8",
        )
        client = McpClient(config, env=clean_env(self.appdata))
        self.addCleanup(client.close)
        client.handshake()
        screenshot = PYTHON_DIR / "screenshot.png"
        try:
            ocr_image(screenshot)
        except OcrError as exc:
            self.skipTest(f"Windows OCR unavailable: {exc}")
        result = client.call(
            "analyze_screen",
            {"image_path": str(screenshot), "include_image": False},
        )
        self.assertFalse(result["isError"], text_of(result))
        self.assertEqual(result["structuredContent"]["mode"], "ocr")


if __name__ == "__main__":
    unittest.main()
