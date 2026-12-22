"""
NetWorkers Pardus .deb paketini üretir. Windows'ta da Linux'ta da çalışır; dpkg-deb gerekmez.

Kullanım:
    python tools/build_deb.py            # dotnet publish + paket
    python tools/build_deb.py --no-publish  # yalnızca paketle (build/publish hazırsa)

Çıktı: dist/networkers_<sürüm>_amd64.deb

Paket kendi .NET çalışma zamanını, Avalonia'yı ve OpenH264 çözücüsünü içerir; kurulumda internet gerekmez. Bağımlılıklar
(libc6, libssl3, libx11-6, libxtst6 …) masaüstü kurulu her Pardus / Pardus ETAP sürümünde zaten bulunur.
"""
import hashlib
import io
import os
import re
import subprocess
import sys
import tarfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PROJECT = os.path.join(ROOT, "src", "NetWorkers.Pardus", "NetWorkers.Pardus.csproj")
PUBLISH = os.path.join(ROOT, "build", "publish")
PACKAGING = os.path.join(ROOT, "packaging")
DIST = os.path.join(ROOT, "dist")
LIBDIR = "usr/lib/networkers"

# Çalıştırılabilir olması gereken dosyalar (Windows'ta dosya kipi korunmadığı için açıkça verilir).
EXECUTABLES = {f"{LIBDIR}/NetWorkers.Pardus", f"{LIBDIR}/createdump", "usr/bin/networkers"}


def version():
    text = open(PROJECT, encoding="utf-8").read()
    return re.search(r"<Version>([^<]+)</Version>", text).group(1)


def publish():
    cmd = [
        "dotnet", "publish", PROJECT, "-c", "Release", "-r", "linux-x64", "--self-contained", "true",
        "-p:PublishSingleFile=false", "-p:PublishReadyToRun=true", "-p:DebugType=none", "-p:DebugSymbols=false",
        "-o", PUBLISH,
    ]
    print(">", " ".join(cmd))
    if os.path.isdir(PUBLISH):
        for dirpath, _, files in os.walk(PUBLISH, topdown=False):
            for f in files:
                os.remove(os.path.join(dirpath, f))
            os.rmdir(dirpath)
    subprocess.run(cmd, check=True)


def icon_pngs():
    """256 px simgeden hicolor boyutları (Pillow varsa); yoksa yalnızca 256 px."""
    source = os.path.join(ROOT, "src", "NetWorkers.Pardus", "Assets", "networkers.png")
    data = {256: open(source, "rb").read()}
    try:
        from PIL import Image
        image = Image.open(source).convert("RGBA")
        for size in (16, 24, 32, 48, 64, 128):
            buf = io.BytesIO()
            image.resize((size, size), Image.LANCZOS).save(buf, "PNG", optimize=True)
            data[size] = buf.getvalue()
    except ImportError:
        print("Uyarı: Pillow yok; yalnızca 256 px simge eklendi.")
    return data


def collect():
    """Paket içeriği: {yol: (bayt, kip)}"""
    files = {}

    def add(path, content, mode=None):
        if mode is None:
            mode = 0o755 if path in EXECUTABLES else 0o644
        files[path] = (content, mode)

    for dirpath, _, names in os.walk(PUBLISH):
        for name in names:
            full = os.path.join(dirpath, name)
            rel = os.path.relpath(full, PUBLISH).replace(os.sep, "/")
            # İz sürme sağlayıcısı liblttng-ust ister; Pardus'ta yoktur ve gerekmez (çalışma zamanı yoksa yüklemez).
            if rel.endswith((".pdb", ".dbg")) or rel == "libcoreclrtraceptprovider.so":
                continue
            add(f"{LIBDIR}/{rel}", open(full, "rb").read())

    if f"{LIBDIR}/libopenh264.so.7" not in files:
        raise SystemExit("libopenh264.so.7 yayın çıktısında yok")
    if f"{LIBDIR}/NetWorkers.Pardus" not in files:
        raise SystemExit("NetWorkers.Pardus yürütülebilir dosyası yayın çıktısında yok")

    def text(name):
        return open(os.path.join(PACKAGING, name), "rb").read().replace(b"\r\n", b"\n")

    add("usr/bin/networkers", text("networkers.sh"))
    add("usr/share/applications/networkers.desktop", text("networkers.desktop"))
    for size, png in icon_pngs().items():
        add(f"usr/share/icons/hicolor/{size}x{size}/apps/networkers.png", png)
    add("usr/share/pixmaps/networkers.png", icon_pngs()[256])
    add("usr/share/doc/networkers/copyright", text("copyright"))
    readme = os.path.join(ROOT, "README.md")
    if os.path.exists(readme):
        add("usr/share/doc/networkers/README.md", open(readme, "rb").read().replace(b"\r\n", b"\n"))
    return files


def tar_bytes(entries, compress="xz"):
    """entries: [(yol, bayt veya None (klasör), kip)] → tar.xz baytları (sahip root:root)."""
    buf = io.BytesIO()
    mtime = int(os.environ.get("SOURCE_DATE_EPOCH", time.time()))
    with tarfile.open(fileobj=buf, mode=f"w:{compress}", format=tarfile.GNU_FORMAT) as tar:
        for path, content, mode in entries:
            info = tarfile.TarInfo("./" + path if path else ".")
            info.uid = info.gid = 0
            info.uname = info.gname = "root"
            info.mtime = mtime
            info.mode = mode
            if content is None:
                info.type = tarfile.DIRTYPE
                tar.addfile(info)
            else:
                info.size = len(content)
                tar.addfile(info, io.BytesIO(content))
    return buf.getvalue()


def data_entries(files):
    dirs = set()
    for path in files:
        parts = path.split("/")[:-1]
        for i in range(1, len(parts) + 1):
            dirs.add("/".join(parts[:i]))
    entries = [("", None, 0o755)]
    entries += [(d, None, 0o755) for d in sorted(dirs)]
    entries += [(p, c, m) for p, (c, m) in sorted(files.items())]
    return entries


def ar_archive(members):
    out = io.BytesIO()
    out.write(b"!<arch>\n")
    mtime = int(time.time())
    for name, data in members:
        header = f"{name:<16}{mtime:<12}{0:<6}{0:<6}{'100644':<8}{len(data):<10}`\n".encode("ascii")
        assert len(header) == 60
        out.write(header)
        out.write(data)
        if len(data) % 2:
            out.write(b"\n")
    return out.getvalue()


def build():
    ver = version()
    files = collect()
    size_kb = sum((len(c) + 1023) // 1024 for c, _ in files.values()) + len({os.path.dirname(p) for p in files})

    control = open(os.path.join(PACKAGING, "control"), encoding="utf-8").read().replace("\r\n", "\n")
    control = control.replace("@VERSION@", ver).replace("@SIZE@", str(size_kb))
    md5sums = "".join(f"{hashlib.md5(c).hexdigest()}  {p}\n" for p, (c, _) in sorted(files.items()))

    control_entries = [("", None, 0o755), ("control", control.encode("utf-8"), 0o644), ("md5sums", md5sums.encode("utf-8"), 0o644)]
    for script in ("postinst", "prerm", "postrm"):
        content = open(os.path.join(PACKAGING, script), "rb").read().replace(b"\r\n", b"\n")
        control_entries.append((script, content, 0o755))

    deb = ar_archive([
        ("debian-binary", b"2.0\n"),
        ("control.tar.xz", tar_bytes(control_entries)),
        ("data.tar.xz", tar_bytes(data_entries(files))),
    ])
    os.makedirs(DIST, exist_ok=True)
    target = os.path.join(DIST, f"networkers_{ver}_amd64.deb")
    with open(target, "wb") as f:
        f.write(deb)
    sha = hashlib.sha256(deb).hexdigest()
    with open(target + ".sha256", "w", encoding="ascii", newline="\n") as f:
        f.write(f"{sha}  {os.path.basename(target)}\n")
    print(f"Oluşturuldu: {target} ({len(deb) / 1048576:.1f} MB, kurulu boyut {size_kb / 1024:.0f} MB)")
    print(f"SHA-256: {sha}")


if __name__ == "__main__":
    if "--no-publish" not in sys.argv:
        publish()
    build()
