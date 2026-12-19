@echo off
rem  Game Master MCP server (stdio). Point your MCP client at this file, or
rem  run:  python mcp_server.py
setlocal
cd /d "%~dp0"
python mcp_server.py %*
