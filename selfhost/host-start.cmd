@echo off
rem Hosting: starts the server. Run host-setup.cmd first. Guide: docs\self-hosting.md
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0..\scripts\start-breaker-server.ps1" -SelfHost %*
pause
