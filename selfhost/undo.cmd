@echo off
rem Back to the normal game. Guide: docs\self-hosting.md
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0..\scripts\undo-game.ps1" %*
pause
