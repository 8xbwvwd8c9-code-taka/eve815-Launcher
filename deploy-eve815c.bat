@echo off
setlocal
cd /d "%~dp0"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Deploy-To-Eve815C.ps1" %*
exit /b %ERRORLEVEL%
