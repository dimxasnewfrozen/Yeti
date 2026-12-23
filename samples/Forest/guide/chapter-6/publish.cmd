@echo off
rem Runs publish.ps1 with Windows PowerShell, even where the execution policy blocks scripts. Same flags: publish.cmd --help
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0publish.ps1" %*
exit /b %ERRORLEVEL%
