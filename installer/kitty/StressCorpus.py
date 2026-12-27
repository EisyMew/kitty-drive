"""Windows-only stress corpus. Use a NEW directory outside all sync roots.
Requires Python 3.11+, FFmpeg and at least 45 GB free. Both trees contain
synthetic data, including invalid file contents. Never execute samples.
Invalid Windows folder names are covered in KittyGoogleTests.
"""
import argparse
import ctypes
import hashlib
import os
import random
import shutil
import struct
import subprocess
import time
from pathlib import Path

ctypes.windll.kernel32.SetPriorityClass(ctypes.c_void_p(-1), 64)
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("destination", type=Path)
parser.add_argument("--verify", action="store_true")
parser.add_argument("--seed", type=int, default=331)
parser.add_argument("--flat", type=int, default=10000, help="size of the large directory")
parser.add_argument("--tiny", action="store_true", help="use 128 B to 4 KiB files for the main tree")
args = parser.parse_args()
if not 100 <= args.flat <= 100000:
    parser.error("choose 100 to 100000 files")
home = args.destination.resolve()
a = home / "Kitty20GB"
b = home / "Simulator" / "Cloud"

if args.verify:
    lines = (home / "manifest.txt").read_text(encoding="utf8").splitlines()
    manifest = {line[65:]: line[:64] for line in lines}
    if len(manifest) != args.flat + 5984:
        raise SystemExit("Incomplete manifest")
    for root in (a, b):
        seen = set()
        size = 0
        for path in root.rglob("*"):
            if path.is_dir():
                continue
            relative = path.relative_to(root).as_posix()
            if relative not in manifest or not path.resolve().is_relative_to(root):
                raise SystemExit(f"Unexpected entry {relative}")
            with path.open("rb") as stream:
                if hashlib.file_digest(stream, "sha256").hexdigest() != manifest[relative]:
                    raise SystemExit(f"Changed file {relative}")
            seen.add(relative)
            size += path.stat().st_size
        if seen != manifest.keys() or size != 20_000_000_000:
            raise SystemExit("Missing files or incorrect total")
        print(root, len(seen), size, "OK")
    raise SystemExit(0)

if not shutil.which("ffmpeg") or shutil.disk_usage(home.parent).free < 45_000_000_000:
    raise SystemExit("Check ffmpeg and free space")
home.mkdir()
rng = random.Random(args.seed)


def template(ext, source, options):
    target = home / ("seed." + ext)
    subprocess.run(["ffmpeg", "-v", "error", "-nostdin", "-f", "lavfi", "-i",
                    source, "-threads", "1", *options, str(target)], check=True)
    return target.read_bytes()


mp3 = template("mp3", "sine=frequency=432:duration=9", ["-b:a", "128k"])
mp4 = template("mp4", "testsrc2=size=640x360:rate=24:duration=5",
               ["-c:v", "libx264", "-preset", "ultrafast", "-movflags", "+faststart"])
start = time.monotonic()
total = count = 0


def add(path, data, remaining=0):
    global total, count
    for root in (a, b):
        (root / path).parent.mkdir(parents=True, exist_ok=True)
    digest = hashlib.sha256()
    with (a / path).open("xb") as x, (b / path).open("xb") as y:
        while data:
            x.write(data)
            y.write(data)
            digest.update(data)
            total += len(data)
            delay = total / 180_000_000 - (time.monotonic() - start)
            if delay > 0.01:
                time.sleep(delay)
            data = os.urandom(min(remaining, 2_097_152))
            remaining -= len(data)
    print(digest.hexdigest(), path, file=manifest)
    count += 1


with (home / "manifest.txt").open("x", encoding="utf8") as manifest:
    for i in range(args.flat + 2000):
        if i % 2000 == 0:
            print(i, total, flush=True)
        ext = ["log", "py", "dll", "cache"][i % 4]
        folder = "Kitty20GB-Flat" if i < args.flat else f"nested/group{i % 100:03}"
        size = rng.randint(128, 4096 if args.tiny else 32768)
        if ext in ("log", "py"):
            data = (("# " + rng.randbytes(48).hex() + "\n") * 340).encode()[:size]
        else:
            data = b"FAKE" + os.urandom(size)
        add(f"{folder}/{i:05}.{ext}", data)

    for i in range(3600):
        folder = f"随机文件 {i % 30}/合集 #{i % 600:03}/"
        if i < 60:
            folder += "层 A/" * (i % 9)
        ext = rng.choice(["json", "wav", "txt", "zip", "png", "dat", "md", "tmp", "mp3",
                          "flac", "log", "py", "cache", "bin", "pdf", "dll", ""])
        name = rng.choice(["中文 演示", "Music 现场", " café", "日本語", "🌧️ 雨", "a + % #",
                           "é", "空 文件", "[demo]", "坏格式"])
        suffix = "." + ext if ext else ""
        add(f"{folder}{name} {i}{suffix}", os.urandom(0 if i % 17 == 0 else rng.randint(1, 80000)))

    for i in range(64):
        add(f"Kitty20GB-Media/{i}.mp3", mp3)
        n = rng.randrange(100000, 4000000)
        add(f"Kitty20GB-Media/{i}.mp4", mp4 + struct.pack(">I4s", 8 + n, b"free") + os.urandom(n))

    for i in range(256, 0, -1):
        left = 20_000_000_000 - total
        n = left // i
        if i > 1:
            n = max(5, min(left - 5 * (i - 1), n + rng.randint(-25_000_000, 25_000_000)))
        add(f"bulk/{i}.cache", b"cache", n - 5)
        if i % 32 == 1:
            print(count, total, flush=True)

assert total == 20_000_000_000
print("done", time.monotonic() - start)
