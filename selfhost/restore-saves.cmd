@echo off
rem Puts a save backup back. Normally not needed. Guide: docs\self-hosting.md
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0..\scripts\undo-game.ps1" -RestoreSaves %*
pause
