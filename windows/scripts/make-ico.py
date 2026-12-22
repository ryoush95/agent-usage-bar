#!/usr/bin/env python3
"""Resources/AppIcon.png 로 Windows 아이콘(windows/AppIcon.ico)을 만든다. (macOS의 sips 사용)
ICO 안에 크기별 PNG를 그대로 담는다 (Windows Vista 이상 지원)."""
import os, struct, subprocess, sys, tempfile

root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
src = os.path.join(root, "Resources", "AppIcon.png")
dst = os.path.join(root, "windows", "AppIcon.ico")
sizes = [16, 20, 24, 32, 40, 48, 64, 256]

pngs = []
with tempfile.TemporaryDirectory() as tmp:
    for s in sizes:
        out = os.path.join(tmp, f"{s}.png")
        subprocess.run(["sips", "-z", str(s), str(s), src, "--out", out], check=True, capture_output=True)
        pngs.append(open(out, "rb").read())

header = struct.pack("<HHH", 0, 1, len(sizes))
offset = 6 + 16 * len(sizes)
entries, body = b"", b""
for s, data in zip(sizes, pngs):
    entries += struct.pack("<BBBBHHII", s % 256, s % 256, 0, 0, 1, 32, len(data), offset + len(body))
    body += data
open(dst, "wb").write(header + entries + body)
print(dst, len(header + entries + body), "bytes")
