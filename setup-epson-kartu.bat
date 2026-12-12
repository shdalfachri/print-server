@echo off
REM ============================================================
REM  Buat antrean printer kedua "EPSON L3250 Kartu" (printer fisik sama)
REM  khusus cetak Kartu 10x15 borderless dari PrintServer.
REM  Jalankan sebagai Administrator (klik kanan > Run as administrator).
REM ============================================================
setlocal
set "SRC=EPSON L3250 Series"
set "DST=EPSON L3250 Kartu"

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$s = Get-Printer -Name '%SRC%' -ErrorAction SilentlyContinue;" ^
  "if (-not $s) { Write-Host '[ERROR] Printer \"%SRC%\" tidak ditemukan. Install driver Epson dulu.'; exit 1 }" ^
  "if (Get-Printer -Name '%DST%' -ErrorAction SilentlyContinue) { Write-Host 'Antrean \"%DST%\" sudah ada, port disamakan ke' $s.PortName; Set-Printer -Name '%DST%' -PortName $s.PortName; exit 0 }" ^
  "Add-Printer -Name '%DST%' -DriverName $s.DriverName -PortName $s.PortName; Write-Host 'Antrean \"%DST%\" dibuat di port' $s.PortName"
if errorlevel 1 goto end

echo.
echo LANGKAH BERIKUTNYA (wajib, sekali saja):
echo  Jendela Printing Preferences "%DST%" akan terbuka. Atur:
echo    - Document Size : 10 x 15 cm (4 x 6 in)
echo    - Paper Type    : Epson Photo Paper Glossy
echo    - Quality       : High
echo    - Borderless    : CENTANG
echo  lalu klik OK.
echo.
echo  PENTING: login Windows yang dipakai harus sama dengan yang menjalankan PrintServer
echo  (setting ini tersimpan per user Windows).
echo.
pause
rundll32 printui.dll,PrintUIEntry /e /n "%DST%"

:end
echo.
pause
