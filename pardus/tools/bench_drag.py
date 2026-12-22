#!/usr/bin/env python3
"""Ölçüm için yük: bir pencereyi ekranda sürekli gezdirir (pencere sürükleme benzetimi).

Kullanım (tahtanın masaüstü oturumunda): python3 bench_drag.py [saniye]
Yalnızca performans ölçümü içindir; pakete girmez.
"""
import math
import sys
import time

import gi

gi.require_version("Gtk", "3.0")
from gi.repository import GLib, Gtk  # noqa: E402

DURATION = float(sys.argv[1]) if len(sys.argv) > 1 else 20.0

win = Gtk.Window(title="NetWorkers ölçüm")
win.set_default_size(560, 380)
label = Gtk.Label()
label.set_markup("<span size='xx-large'>Sürükleme ölçümü</span>")
win.add(label)
win.show_all()
start = time.monotonic()


def tick():
    t = time.monotonic() - start
    if t > DURATION:
        Gtk.main_quit()
        return False
    x = int(360 + 300 * math.cos(t * 1.6))
    y = int(200 + 140 * math.sin(t * 2.1))
    win.move(x, y)
    label.set_markup(f"<span size='xx-large'>Sürükleme ölçümü {t:5.1f}</span>")
    return True


GLib.timeout_add(16, tick)
Gtk.main()
