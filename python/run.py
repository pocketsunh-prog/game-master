#!/usr/bin/env python3
"""Launcher for the Python build; equivalent to `python -m gamemaster`."""

from __future__ import annotations

import sys

from gamemaster.cli import main

if __name__ == "__main__":
    sys.exit(main())
