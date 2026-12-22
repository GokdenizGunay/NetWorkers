"""Pakete giren yerel kütüphanelerin sistemden istediklerini listeler (DT_NEEDED ve en yüksek GLIBC/GLIBCXX sürümü).
Kullanım: python tools/elf_deps.py build/publish"""
import os
import re
import struct
import sys


def parse(path):
    data = open(path, "rb").read()
    if data[:4] != b"\x7fELF" or data[4] != 2:
        return None
    shoff, = struct.unpack_from("<Q", data, 0x28)
    shentsize, shnum, shstrndx = struct.unpack_from("<HHH", data, 0x3A)
    sections = []
    for i in range(shnum):
        name, stype, _, _, offset, size, link, _, _, entsize = struct.unpack_from("<IIQQQQIIQQ", data, shoff + i * shentsize)
        sections.append((name, stype, offset, size, link, entsize))

    def string(table, off):
        start = sections[table][2] + off
        return data[start:data.index(b"\0", start)].decode()

    needed, versions = [], set()
    for name, stype, offset, size, link, entsize in sections:
        if stype == 6:  # SHT_DYNAMIC
            for j in range(0, size, 16):
                tag, val = struct.unpack_from("<qQ", data, offset + j)
                if tag == 1:
                    needed.append(string(link, val))
        elif stype == 0x6FFFFFFE:  # SHT_GNU_verneed
            pos = offset
            while True:
                _, cnt, _, aux, nxt = struct.unpack_from("<HHIII", data, pos)
                apos = pos + aux
                for _ in range(cnt):
                    _, _, _, vname, anext = struct.unpack_from("<IHHII", data, apos)
                    versions.add(string(link, vname))
                    apos += anext
                if not nxt:
                    break
                pos += nxt
    return needed, versions


def top(versions, prefix):
    found = [tuple(int(x) for x in v[len(prefix):].split(".")) for v in versions if re.fullmatch(re.escape(prefix) + r"[\d.]+", v)]
    return ".".join(map(str, max(found))) if found else "-"


if __name__ == "__main__":
    folder = sys.argv[1]
    allneeded = set()
    for name in sorted(os.listdir(folder)):
        full = os.path.join(folder, name)
        if not os.path.isfile(full):
            continue
        result = parse(full)
        if not result:
            continue
        needed, versions = result
        allneeded.update(needed)
        print(f"{name:45} GLIBC {top(versions, 'GLIBC_'):6} GLIBCXX {top(versions, 'GLIBCXX_'):8} {' '.join(needed)}")
    print("\nToplam sistem kütüphaneleri:", " ".join(sorted(allneeded)))
