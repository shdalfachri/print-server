"""
Build ulang versi portable PrintServer: dist/ + PrintServer-portable.zip.

WAJIB dijalankan setiap kali ada perubahan kode / config / wwwroot / .bat:
    python build_portable.py            (build + zip + smoke test)
    python build_portable.py --no-test  (tanpa smoke test)

Langkah:
 1. Matikan PrintServer.exe yang masih jalan (file terkunci).
 2. dotnet publish self-contained win-x64 ke folder sementara DI LUAR project
    (supaya tidak ada publish\\publish\\... bertumpuk).
 3. Ganti isi dist/ dengan hasil publish + file .bat (CRLF), tanpa *.pdb.
 4. Buat PrintServer-portable.zip (satu folder PrintServer/, nama pakai '/').
 5. Smoke test: extract zip ke folder bernama "ps test (1)", jalankan start.bat,
    cek muncul "Now listening".
"""
import os, shutil, subprocess, sys, tempfile, time, zipfile

ROOT = os.path.dirname(os.path.abspath(__file__))
DIST = os.path.join(ROOT, 'dist')
ZIP = os.path.join(ROOT, 'PrintServer-portable.zip')
BATS = [f for f in os.listdir(ROOT) if f.lower().endswith('.bat')]
SCRATCH = os.environ.get('TMPDIR') or tempfile.gettempdir()


def run(cmd, **kw):
    print('>', ' '.join(cmd), flush=True)
    return subprocess.run(cmd, **kw)


def kill():
    subprocess.run(['taskkill', '/F', '/IM', 'PrintServer.exe'], capture_output=True)


def ensure_crlf(path):
    data = open(path, 'rb').read()
    fixed = data.replace(b'\r\n', b'\n').replace(b'\n', b'\r\n')
    if fixed != data:
        open(path, 'wb').write(fixed)
        print(f'  CRLF diperbaiki: {os.path.basename(path)}')


def publish():
    out = os.path.join(SCRATCH, 'printserver-publish')
    shutil.rmtree(out, ignore_errors=True)
    r = run(['dotnet', 'publish', os.path.join(ROOT, 'PrintServer.csproj'), '-c', 'Release',
             '-r', 'win-x64', '--self-contained', 'true', '-o', out])
    if r.returncode != 0:
        sys.exit('[GAGAL] dotnet publish')
    return out


def sync_dist(out):
    # Bersihkan dist/ tapi biarkan folder (bisa saja sedang dibuka Explorer).
    os.makedirs(DIST, exist_ok=True)
    for name in os.listdir(DIST):
        p = os.path.join(DIST, name)
        shutil.rmtree(p) if os.path.isdir(p) else os.remove(p)
    for dp, dn, fn in os.walk(out):
        rel = os.path.relpath(dp, out)
        if rel.split(os.sep)[0] in ('publish', 'uploads', 'dist'):
            continue
        for f in fn:
            if f.endswith('.pdb'):
                continue
            dst = os.path.join(DIST, rel, f)
            os.makedirs(os.path.dirname(dst), exist_ok=True)
            shutil.copy2(os.path.join(dp, f), dst)
    for b in BATS:
        ensure_crlf(os.path.join(ROOT, b))
        shutil.copy2(os.path.join(ROOT, b), os.path.join(DIST, b))
    for must in ['PrintServer.exe', 'appsettings.json', os.path.join('wwwroot', 'index.html')] + BATS:
        if not os.path.exists(os.path.join(DIST, must)):
            sys.exit(f'[GAGAL] dist/{must} tidak ada')


def make_zip():
    tmp = ZIP + '.new'
    n = 0
    with zipfile.ZipFile(tmp, 'w', zipfile.ZIP_DEFLATED) as z:
        for dp, dn, fn in os.walk(DIST):
            for f in fn:
                full = os.path.join(dp, f)
                arc = 'PrintServer/' + os.path.relpath(full, DIST).replace('\\', '/')
                z.write(full, arc)
                n += 1
    os.replace(tmp, ZIP)
    print(f'  {ZIP}: {n} file, {os.path.getsize(ZIP) / 1048576:.1f} MB')


def smoke_test():
    base = os.path.join(SCRATCH, 'ps test (1)')
    shutil.rmtree(base, ignore_errors=True)
    with zipfile.ZipFile(ZIP) as z:
        z.extractall(base)
    bat = os.path.join(base, 'PrintServer', 'start.bat')
    p = subprocess.Popen(['cmd', '/d', '/c', bat], stdin=subprocess.DEVNULL,
                         stdout=subprocess.PIPE, stderr=subprocess.STDOUT, cwd=os.path.dirname(bat))
    try:
        out, _ = p.communicate(timeout=15)
    except subprocess.TimeoutExpired:
        subprocess.run(['taskkill', '/F', '/T', '/PID', str(p.pid)], capture_output=True)
        kill()
        out, _ = p.communicate()
    text = out.decode('utf-8', 'replace')
    kill()
    time.sleep(1)
    shutil.rmtree(base, ignore_errors=True)
    if 'Now listening' not in text:
        print(text)
        sys.exit('[GAGAL] smoke test: "Now listening" tidak muncul')
    print('  Smoke test OK (start.bat dari zip -> Now listening)')


if __name__ == '__main__':
    kill()
    out = publish()
    sync_dist(out)
    make_zip()
    if '--no-test' not in sys.argv:
        smoke_test()
    print('SELESAI: dist/ dan PrintServer-portable.zip sudah terbaru.')
