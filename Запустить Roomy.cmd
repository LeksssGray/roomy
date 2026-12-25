@echo off
if exist "%~dp0artifacts\windows\Roomy-Portable.exe" (
    start "" "%~dp0artifacts\windows\Roomy-Portable.exe"
    exit /b
)
start "" "%~dp0dist\ru-brand\Roomy.exe"
