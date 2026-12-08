@echo off
rem Joining a friend's server: sets up your game. Guide: docs\self-hosting.md
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0..\scripts\setup-game.ps1" %*
pause
