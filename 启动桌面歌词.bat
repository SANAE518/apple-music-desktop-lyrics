@echo off
if exist "%~dp0dist\AppleMusicLyrics.exe" (
    start "" "%~dp0dist\AppleMusicLyrics.exe"
) else (
    start "" "%~dp0host\bin\Release\net10.0-windows10.0.19041.0\AppleMusicLyrics.exe"
)
