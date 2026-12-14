@echo off
REM ============================================================
REM  Buat antrean printer "EPSON L3250 Dokumen" (printer fisik sama)
REM  pakai driver "Epson ESC/P-R V4 Class Driver" (bawaan Windows).
REM  Driver V4 menerima gambar terkompres dari PrintServer, sehingga
REM  antrean PDF scan jauh lebih kecil & cepat (tes: 6 hal 226 MB -> 11 MB).
REM  Jalankan sebagai Administrator (klik kanan > Run as administrator).
REM  Tanpa antrean ini PrintServer tetap jalan (pakai driver lama).
REM ============================================================
setlocal
set "SRC=EPSON L3250 Series"
set "DST=EPSON L3250 Dokumen"
set "DRV=Epson ESC/P-R V4 Class Driver"

powershell -NoProfile -ExecutionPolicy Bypass -Command ^
  "$s = Get-Printer -Name '%SRC%' -ErrorAction SilentlyContinue;" ^
  "if (-not $s) { Write-Host '[ERROR] Printer \"%SRC%\" tidak ditemukan. Install driver Epson dulu.'; exit 1 }" ^
  "if (-not (Get-PrinterDriver -Name '%DRV%' -ErrorAction SilentlyContinue)) { try { Add-PrinterDriver -Name '%DRV%' -ErrorAction Stop; Write-Host 'Driver \"%DRV%\" dipasang.' } catch { Write-Host '[ERROR] Driver \"%DRV%\" tidak tersedia di Windows ini:' $_.Exception.Message; exit 1 } }" ^
  "if (Get-Printer -Name '%DST%' -ErrorAction SilentlyContinue) { Set-Printer -Name '%DST%' -PortName $s.PortName -DriverName '%DRV%'; Write-Host 'Antrean \"%DST%\" sudah ada, port disamakan ke' $s.PortName; exit 0 }" ^
  "Add-Printer -Name '%DST%' -DriverName '%DRV%' -PortName $s.PortName; Write-Host 'Antrean \"%DST%\" dibuat di port' $s.PortName"
if errorlevel 1 goto end

REM Pastikan antrean tidak dalam mode offline.
rundll32 printui.dll,PrintUIEntry /Xs /n "%DST%" attributes -workOffline
echo.
echo Selesai. Restart PrintServer (tutup jendela lalu jalankan start.bat lagi).
echo Mode Dokumen di printer "%SRC%" otomatis dikirim lewat antrean "%DST%".
echo Kalau port printer berubah (colok ke USB lain), jalankan file ini lagi.

:end
echo.
pause
