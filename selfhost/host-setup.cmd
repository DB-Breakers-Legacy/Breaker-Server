@echo off
rem Hosting: sets up the server and your own game, once. Guide: docs\self-hosting.md
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0..\scripts\setup-game.ps1" -Hosting %*
pause
