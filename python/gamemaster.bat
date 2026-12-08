@echo off
rem  Game Master (Python) - command line / REPL.
rem  Examples:
rem    gamemaster.bat list
rem    gamemaster.bat scan --process notepad --value 100
rem    gamemaster.bat repl --process notepad
rem    gamemaster.bat ai scan --process notepad --describe "gold 4200"
setlocal
cd /d "%~dp0"
python -m gamemaster %*
