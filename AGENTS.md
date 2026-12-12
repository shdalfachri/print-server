# Aturan project PrintServer

## Versi portable WAJIB ikut diupdate
Setiap perubahan pada `src/`, `wwwroot/`, `appsettings.json`, `PrintServer.csproj`, atau file `*.bat` harus diikuti build ulang versi portable sebelum pekerjaan dianggap selesai atau di-commit:

    python build_portable.py

Skrip ini memperbarui `dist/` dan `PrintServer-portable.zip`, lalu menjalankan smoke test (start.bat dari zip harus menampilkan "Now listening").
- Commit perubahan kode bersama `dist/` dan `PrintServer-portable.zip` dalam commit yang sama, supaya versi portable tidak pernah tertinggal dari kode.
- Kalau build atau smoke test gagal, laporkan. Jangan meng-commit dist/zip versi lama.
- Jangan `dotnet publish -o` ke dalam folder project. Gunakan skrip di atas.
- File .bat harus berakhiran baris CRLF (skrip otomatis memperbaikinya).
