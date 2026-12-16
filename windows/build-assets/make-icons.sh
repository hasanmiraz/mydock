#!/bin/bash
# Makes MyDock.ico (the exe, the tray, the Start menu) from the Mac app's icon, drawn afresh by tools/make-icon.swift.
# Needs a Mac with ImageMagick. Run again only when the icon changes; the .ico files are kept with the source.
set -euo pipefail
cd "$(dirname "$0")"
tmp=$(mktemp -d)
swift ../../tools/make-icon.swift "$tmp/AppIcon.iconset"
src=$tmp/AppIcon.iconset/icon_512x512@2x.png
# the Mac icon has a margin around its rounded square; Windows icons fill their square
magick "$src" -trim +repage -resize 1024x1024 -background none -gravity center -extent 1024x1024 "$tmp/full.png"
for s in 16 20 24 32 40 48 64 256; do magick "$tmp/full.png" -resize ${s}x${s} -define png:color-type=6 "$tmp/i$s.png"; done
# PNG inside the .ico (Windows Vista and later read it): far smaller than bitmaps
pack() { python3 - "$@" <<'PY'
import struct, sys
out, files = sys.argv[1], sys.argv[2:]
data = [open(f, 'rb').read() for f in files]
sizes = [int(f.rsplit('i', 1)[1][:-4]) for f in files]
head = struct.pack('<HHH', 0, 1, len(files))
off = 6 + 16 * len(files)
for s, d in zip(sizes, data):
    head += struct.pack('<BBBBHHII', s % 256, s % 256, 0, 0, 1, 32, len(d), off)
    off += len(d)
open(out, 'wb').write(head + b''.join(data))
PY
}
pack MyDock.ico "$tmp"/i{16,20,24,32,40,48,64,256}.png

rm -rf "$tmp"
ls -la MyDock.ico
