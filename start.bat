@echo off
REM Kalau dibuka lewat double-click, buka ulang dalam cmd /k supaya jendela tidak langsung tertutup
if "%~1"=="--inner" goto main
cmd /k call "%~f0" --inner
exit /b

:main
setlocal
cd /d "%~dp0"
title PrintServer
echo Folder: %CD%

set "EXE="
if exist "PrintServer.exe" set "EXE=PrintServer.exe"
if not defined EXE if exist "publish\PrintServer.exe" set "EXE=publish\PrintServer.exe"
if defined EXE goto run

where dotnet >nul 2>nul
if errorlevel 1 goto noexe
if not exist "PrintServer.csproj" goto noexe
dotnet publish PrintServer.csproj -c Release -r win-x64 --self-contained true -o publish
if errorlevel 1 goto fail
set "EXE=publish\PrintServer.exe"

:run
echo Menjalankan %EXE%
echo Jendela ini jangan ditutup - kalau ditutup server mati.
echo Buka http://localhost:8080
echo.
"%EXE%"
echo.
echo [Server berhenti, kode %errorlevel%. Lihat pesan error di atas]
goto fail

:noexe
echo [ERROR] PrintServer.exe tidak ditemukan di folder ini.
echo - Pastikan zip sudah di-EXTRACT semua, jangan dijalankan dari dalam zip.
echo - Cek Windows Security / antivirus: mungkin PrintServer.exe dikarantina.

:fail
echo.
pause
exit /b 1
