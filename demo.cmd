@echo off
rem Double-click to start the demo: builds the API, starts it and opens the board in your browser.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\demo.ps1" %*
if errorlevel 1 pause
