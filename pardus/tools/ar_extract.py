"""Bir .deb (ar arşivi) dosyasının üyelerini çıkarır: python ar_extract.py paket.deb hedef_klasör"""
import os
import sys


def extract(path, out):
    os.makedirs(out, exist_ok=True)
    with open(path, "rb") as f:
        if f.read(8) != b"!<arch>\n":
            raise SystemExit("ar arşivi değil")
        while True:
            header = f.read(60)
            if len(header) < 60:
                break
            name = header[:16].decode().strip().rstrip("/")
            size = int(header[48:58].decode().strip())
            data = f.read(size)
            if size % 2:
                f.read(1)
            safe = os.path.basename(name)
            with open(os.path.join(out, safe), "wb") as o:
                o.write(data)
            print(safe, size)


if __name__ == "__main__":
    extract(sys.argv[1], sys.argv[2])
