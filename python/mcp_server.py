#!/usr/bin/env python3
"""Entry point for the Game Master MCP stdio server.

Configure your MCP client to run:

    python <path-to-this-file>

Arguments are forwarded (--config PATH selects config.json).
"""

from __future__ import annotations

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from gamemaster.mcp_server import main  # noqa: E402

if __name__ == "__main__":
    raise SystemExit(main())
