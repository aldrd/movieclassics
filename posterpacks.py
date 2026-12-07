"""Poster packs for the app's tops: every top's posters as small WebP copies
(144 x 204, the feed card's shape at 1.5x; ~5 KB each) in one zip per top,
kept as assets of the GitHub release "posters". The app downloads a top's
pack once and then shows its feed from the phone's disk; a poster the pack
lacks (a title new since) the app fetches and shrinks itself.

Entry name: SHA-1 of the poster's address (UTF-8, upper-case hex) + ".webp",
the same key the app (TopPosters.cs) looks files up by.

Run by update.cmd after the data is published. A pack is uploaded again only
when many of its top's posters are missing from the uploaded copy, so the
phones rarely download a pack twice.
"""
import concurrent.futures
import hashlib
import io
import json
import os
import subprocess
import sys
import urllib.request
import zipfile

from PIL import Image

ROOT = os.path.dirname(os.path.abspath(__file__))
DATA = os.path.join(ROOT, "docs", "data")
CACHE = os.path.join(ROOT, "cache", "posterpack")
STEMS = ["movies", "series", "ru-movies", "ru-series", "kids-movies"]
REPO = "aldrd/movieclassics"
TAG = "posters"
WIDTH, HEIGHT, QUALITY = 144, 204, 60
# Re-upload a pack when this many of its posters are missing from it.
STALE_AFTER = 300


def key(url):
    return hashlib.sha1(url.encode("utf-8")).hexdigest().upper()


def items(stem):
    with open(os.path.join(DATA, f"{stem}-slim.json"), encoding="utf-8") as f:
        data = json.load(f)
    if isinstance(data, dict):
        data = next(v for v in data.values() if isinstance(v, list))
    return [i["posterSmall"] for i in data if i.get("posterSmall")]


def shrink(url):
    path = os.path.join(CACHE, key(url) + ".webp")
    if os.path.exists(path):
        return True
    try:
        request = urllib.request.Request(url, headers={"User-Agent": "MovieClassics"})
        raw = urllib.request.urlopen(request, timeout=30).read()
        image = Image.open(io.BytesIO(raw)).convert("RGB")
        scale = max(WIDTH / image.width, HEIGHT / image.height)
        image = image.resize((max(WIDTH, round(image.width * scale)), max(HEIGHT, round(image.height * scale))), Image.LANCZOS)
        left, top = (image.width - WIDTH) // 2, (image.height - HEIGHT) // 2
        image = image.crop((left, top, left + WIDTH, top + HEIGHT))
        image.save(path + ".part", "WEBP", quality=QUALITY, method=6)
        os.replace(path + ".part", path)
        return True
    except Exception as e:
        print(f"poster failed: {url}: {e}")
        return False


def uploaded_keys(stem):
    path = os.path.join(CACHE, f"{stem}.uploaded")
    if not os.path.exists(path):
        return None
    with open(path, encoding="utf-8") as f:
        return set(f.read().split())


def gh(*args):
    return subprocess.run(["gh", *args, "-R", REPO], capture_output=True, text=True)


def main():
    os.makedirs(CACHE, exist_ok=True)
    tops = {stem: items(stem) for stem in STEMS}
    every = sorted({url for urls in tops.values() for url in urls})
    with concurrent.futures.ThreadPoolExecutor(8) as pool:
        made = sum(pool.map(shrink, every))
    print(f"posters: {made} of {len(every)} ready")

    if gh("release", "view", TAG).returncode != 0:
        result = gh("release", "create", TAG, "--title", "Poster packs",
                    "--notes", "Small posters of the tops for the MovieNote app (updated by the generator).")
        if result.returncode != 0:
            print(result.stderr)
            return 1

    failed = 0
    for stem, urls in tops.items():
        keys = {key(url) for url in urls if os.path.exists(os.path.join(CACHE, key(url) + ".webp"))}
        before = uploaded_keys(stem)
        missing = len(keys - before) if before is not None else len(keys)
        if before is not None and missing < STALE_AFTER:
            print(f"{stem}: pack current ({missing} new posters fetched by the app)")
            continue
        pack = os.path.join(CACHE, f"posters-{stem}.zip")
        with zipfile.ZipFile(pack + ".part", "w", zipfile.ZIP_STORED) as z:
            for k in sorted(keys):
                z.write(os.path.join(CACHE, k + ".webp"), k + ".webp")
        os.replace(pack + ".part", pack)
        result = gh("release", "upload", TAG, pack, "--clobber")
        if result.returncode != 0:
            print(f"{stem}: upload failed: {result.stderr}")
            failed += 1
            continue
        with open(os.path.join(CACHE, f"{stem}.uploaded"), "w", encoding="utf-8") as f:
            f.write("\n".join(sorted(keys)))
        print(f"{stem}: uploaded {len(keys)} posters, {os.path.getsize(pack) // 1024} KB")

    # Converted posters no top uses any more.
    used = {key(url) for url in every}
    for name in os.listdir(CACHE):
        if name.endswith(".webp") and name[:-5] not in used:
            os.remove(os.path.join(CACHE, name))
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
