@echo off
REM Jalankan sebagai Administrator (klik kanan > Run as administrator)
netsh advfirewall firewall add rule name="PrintServer 8080" dir=in action=allow protocol=TCP localport=8080 profile=private
schtasks /Create /TN "PrintServer" /TR "\"%~dp0start.bat\"" /SC ONLOGON /RL LIMITED /F
powercfg /change standby-timeout-ac 0
echo Selesai: port 8080 dibuka (jaringan Private), auto-start saat login, laptop tidak sleep saat dicas.
pause
