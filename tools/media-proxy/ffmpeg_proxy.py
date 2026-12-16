#!/usr/bin/env python3
"""
Lightweight HTTP FFmpeg transcoding proxy for AnnaNext on Windows 10 Mobile / low-end clients.
Converts:
  - /image?url=... -> PNG (fixes WebP decoding on WP10 1709)
  - /video?url=... -> H.264 Baseline MP4 <=720p 30fps + AAC (+faststart, HTTP Range supported)
  - /audio?url=... -> MP3 128k
"""

import hashlib
import http.server
import os
import socketserver
import subprocess
import tempfile
import threading
import time
import urllib.parse
import urllib.request

PORT = int(os.environ.get("ANNA_PROXY_PORT", "11495"))
CACHE_DIR = os.environ.get("ANNA_PROXY_CACHE", os.path.join(tempfile.gettempdir(), "anna_media_proxy"))
MAX_CACHE_FILES = 80
TIMEOUT_SEC = 60
VIDEO_MAX_WIDTH = int(os.environ.get("ANNA_VIDEO_MAX_WIDTH", "640"))
VIDEO_FPS = int(os.environ.get("ANNA_VIDEO_FPS", "24"))
VIDEO_MAXRATE = os.environ.get("ANNA_VIDEO_MAXRATE", "650k")
VIDEO_BUFSIZE = os.environ.get("ANNA_VIDEO_BUFSIZE", "1300k")
VIDEO_AUDIO_BITRATE = os.environ.get("ANNA_VIDEO_AUDIO_BITRATE", "64k")
IMAGE_MAX_WIDTH = int(os.environ.get("ANNA_IMAGE_MAX_WIDTH", "960"))

os.makedirs(CACHE_DIR, exist_ok=True)
_locks_guard = threading.Lock()
_url_locks = {}


def get_lock(key: str) -> threading.Lock:
    with _locks_guard:
        if key not in _url_locks:
            _url_locks[key] = threading.Lock()
        return _url_locks[key]


def prune_cache():
    try:
        entries = [
            (os.path.getmtime(os.path.join(CACHE_DIR, f)), os.path.join(CACHE_DIR, f))
            for f in os.listdir(CACHE_DIR)
        ]
        if len(entries) > MAX_CACHE_FILES:
            entries.sort()
            for _, path in entries[: len(entries) - MAX_CACHE_FILES]:
                try:
                    os.remove(path)
                except OSError:
                    pass
    except OSError:
        pass


def transcode_cached(kind, source_url):
    ext_map = {
        "image": (".png", "image/png"),
        "video": (".mp4", "video/mp4"),
        "audio": (".mp3", "audio/mpeg"),
    }
    ext, mime = ext_map[kind]
    digest = hashlib.sha256(f"{kind}:{source_url}".encode("utf-8")).hexdigest()[:24]
    out_path = os.path.join(CACHE_DIR, f"{digest}{ext}")

    lock = get_lock(digest)
    with lock:
        if os.path.exists(out_path) and os.path.getsize(out_path) > 0:
            os.utime(out_path, None)
            return out_path, mime

        tmp_in = out_path + ".src"
        tmp_out = out_path + ".tmp" + ext
        try:
            req = urllib.request.Request(source_url, headers={"User-Agent": "Mozilla/5.0"})
            with urllib.request.urlopen(req, timeout=TIMEOUT_SEC) as resp, open(tmp_in, "wb") as f:
                while True:
                    chunk = resp.read(65536)
                    if not chunk:
                        break
                    f.write(chunk)

            if kind == "image":
                cmd = [
                    "ffmpeg", "-y", "-i", tmp_in,
                    "-vf", f"scale='min({IMAGE_MAX_WIDTH},iw)':-2",
                    "-frames:v", "1", tmp_out
                ]
            elif kind == "video":
                cmd = [
                    "ffmpeg", "-y", "-i", tmp_in,
                    "-c:v", "libx264", "-profile:v", "baseline", "-level", "3.1",
                    "-pix_fmt", "yuv420p", "-preset", "veryfast", "-crf", "27",
                    "-maxrate", VIDEO_MAXRATE, "-bufsize", VIDEO_BUFSIZE,
                    "-vf", f"scale='min({VIDEO_MAX_WIDTH},iw)':-2", "-r", str(VIDEO_FPS),
                    "-c:a", "aac", "-b:a", VIDEO_AUDIO_BITRATE, "-ac", "2",
                    "-movflags", "+faststart",
                    tmp_out,
                ]
            else:
                cmd = ["ffmpeg", "-y", "-i", tmp_in, "-c:a", "libmp3lame", "-b:a", "64k", tmp_out]

            subprocess.run(cmd, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, timeout=TIMEOUT_SEC)
            os.replace(tmp_out, out_path)
            prune_cache()
            return out_path, mime
        finally:
            for p in (tmp_in, tmp_out):
                if os.path.exists(p):
                    try:
                        os.remove(p)
                    except OSError:
                        pass


class ProxyHandler(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        parsed = urllib.parse.urlparse(self.path)
        kind = parsed.path.strip("/").lower()
        if kind == "health":
            self.send_response(200)
            self.end_headers()
            self.wfile.write(b"ok")
            return

        if kind not in ("image", "video", "audio"):
            self.send_error(404, "Unsupported route")
            return

        qs = urllib.parse.parse_qs(parsed.query)
        target_url = (qs.get("url") or [None])[0]
        if not target_url or not target_url.startswith(("http://", "https://")):
            self.send_error(400, "Missing http(s) url parameter")
            return

        try:
            file_path, mime = transcode_cached(kind, target_url)
            size = os.path.getsize(file_path)
            range_hdr = self.headers.get("Range")
            if range_hdr and range_hdr.startswith("bytes="):
                spec = range_hdr[6:].split(",")[0].strip()
                start_s, _, end_s = spec.partition("-")
                start = int(start_s) if start_s else 0
                end = int(end_s) if end_s else size - 1
                end = min(end, size - 1)
                if start > end or start < 0:
                    self.send_error(416, "Requested Range Not Satisfiable")
                    return
                length = end - start + 1
                self.send_response(206)
                self.send_header("Content-Type", mime)
                self.send_header("Accept-Ranges", "bytes")
                self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
                self.send_header("Content-Length", str(length))
                self.end_headers()
                with open(file_path, "rb") as f:
                    f.seek(start)
                    rem = length
                    while rem > 0:
                        chunk = f.read(min(65536, rem))
                        if not chunk:
                            break
                        self.wfile.write(chunk)
                        rem -= len(chunk)
            else:
                self.send_response(200)
                self.send_header("Content-Type", mime)
                self.send_header("Accept-Ranges", "bytes")
                self.send_header("Content-Length", str(size))
                self.end_headers()
                with open(file_path, "rb") as f:
                    while True:
                        chunk = f.read(65536)
                        if not chunk:
                            break
                        self.wfile.write(chunk)
        except Exception as exc:
            self.send_error(502, f"Transcode failed: {exc}")

    def log_message(self, format, *args):
        print(f"[{time.strftime('%H:%M:%S')}] {format % args}", flush=True)


class ThreadedServer(socketserver.ThreadingMixIn, http.server.HTTPServer):
    daemon_threads = True


if __name__ == "__main__":
    print(f"AnnaNext FFmpeg Media Proxy listening on 0.0.0.0:{PORT}", flush=True)
    ThreadedServer(("0.0.0.0", PORT), ProxyHandler).serve_forever()
