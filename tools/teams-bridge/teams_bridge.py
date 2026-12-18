#!/usr/bin/env python3
"""
Lightweight OneBot v11 WebSocket bridge for Microsoft Teams via Power Automate + OneDrive.

Reads /AnnaTeamsBridge/chats.json and /AnnaTeamsBridge/msgs/*.json (via rclone or local mount),
exposes a standard OneBot v11 WebSocket server for AnnaMessagerNext (WP10M / Android / Desktop),
and writes outgoing messages to /AnnaTeamsBridge/outbox/*.json for Power Automate to send.
"""

import asyncio
import base64
import collections
import hashlib
import html
import json
import logging
import os
import re
import shlex
import subprocess
import sys
import time
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any, Dict, List, Optional, Set, Tuple

try:
    import websockets
except ImportError:
    print("Missing dependency: pip install websockets", file=sys.stderr)
    sys.exit(1)

logging.basicConfig(
    level=os.environ.get("LOG_LEVEL", "INFO").upper(),
    format="%(asctime)s [%(levelname)s] %(message)s",
)
log = logging.getLogger("teams-bridge")

HOST = os.environ.get("BRIDGE_HOST", "0.0.0.0")
PORT = int(os.environ.get("BRIDGE_PORT", "11491"))
ACCESS_TOKEN = os.environ.get("BRIDGE_TOKEN", "")
SELF_USER_ID = int(os.environ.get("SELF_OB11_ID", "900000001"))
SELF_EMAIL = os.environ.get("SELF_EMAIL", "").strip().lower()
SELF_DISPLAY_NAME = os.environ.get("SELF_NAME", "Teams User")

# Storage mode: either RCLONE_REMOTE="onedrive:AnnaTeamsBridge" OR local BRIDGE_DIR="/path/to/AnnaTeamsBridge"
RCLONE_REMOTE = os.environ.get("RCLONE_REMOTE", "").rstrip("/")
RCLONE_TIMEOUT_SEC = float(os.environ.get("RCLONE_TIMEOUT_SEC", "30"))
RCLONE_EXTRA_ARGS = shlex.split(os.environ.get("RCLONE_EXTRA_ARGS", ""))
BRIDGE_DIR = Path(os.environ.get("BRIDGE_DIR", "/opt/teams-bridge/data"))
POLL_INTERVAL = float(os.environ.get("POLL_INTERVAL_SEC", "5"))

TAG_RE = re.compile(r"<[^>]+>")
BR_RE = re.compile(r"<br\s*/?>", re.IGNORECASE)
P_CLOSE_RE = re.compile(r"</p\s*>", re.IGNORECASE)
EMOJI_TAG_RE = re.compile(r"<emoji\b([^>]*)>(.*?)</emoji>|<emoji\b([^>]*)/?>", re.IGNORECASE | re.DOTALL)
ATTR_ALT_RE = re.compile(r"\balt=[\"']([^\"']+)[\"']", re.IGNORECASE)
ATTR_TITLE_RE = re.compile(r"\btitle=[\"']([^\"']+)[\"']", re.IGNORECASE)
IMG_ALT_RE = re.compile(r"<img\b[^>]*\balt=[\"']([^\"']+)[\"'][^>]*/?>", re.IGNORECASE)
IMG_TAG_RE = re.compile(r"<img\b[^>]*/?>", re.IGNORECASE)
ATTACH_TAG_RE = re.compile(r"<attachment\b[^>]*>(?:.*?</attachment>)?", re.IGNORECASE | re.DOTALL)
ONE_ON_ONE_ID_RE = re.compile(r"^19:([0-9a-fA-F-]+)_([0-9a-fA-F-]+)@unq\.gbl\.spaces$")


def stable_int_id(raw_id: str) -> int:
    digest = hashlib.sha1(raw_id.encode("utf-8")).hexdigest()[:12]
    val = int(digest, 16)
    return val if val > 0 else 1


def safe_chat_filename(chat_id: str) -> str:
    return re.sub(r"[^A-Za-z0-9._-]", "_", chat_id) + ".json"


def _replace_emoji(match: re.Match) -> str:
    attrs = match.group(1) or match.group(3) or ""
    inner = (match.group(2) or "").strip()
    alt_m = ATTR_ALT_RE.search(attrs)
    if alt_m and alt_m.group(1).strip():
        return alt_m.group(1).strip()
    if inner:
        inner_clean = TAG_RE.sub("", inner).strip()
        if inner_clean:
            return inner_clean
    title_m = ATTR_TITLE_RE.search(attrs)
    if title_m and title_m.group(1).strip():
        return f"[{title_m.group(1).strip()}]"
    return "[表情]"


def html_to_text(content: str) -> str:
    if not content:
        return ""
    text = EMOJI_TAG_RE.sub(_replace_emoji, content)
    text = IMG_ALT_RE.sub(lambda m: m.group(1) if len(m.group(1)) <= 8 else f"[圖片: {m.group(1)}]", text)
    text = IMG_TAG_RE.sub("[圖片]", text)
    text = ATTACH_TAG_RE.sub("", text)
    text = BR_RE.sub("\n", text)
    text = P_CLOSE_RE.sub("\n", text)
    text = TAG_RE.sub("", text)
    text = html.unescape(text)
    return text.strip()


def format_attachments(attachments: Any) -> str:
    if not isinstance(attachments, list) or not attachments:
        return ""
    labels: List[str] = []
    for att in attachments:
        if not isinstance(att, dict):
            continue
        name = (att.get("name") or "").strip()
        ctype = (att.get("contentType") or "").lower()
        if "image" in ctype:
            labels.append("[圖片]")
        elif "adaptivecard" in ctype:
            labels.append("[Teams Card]")
        elif name:
            labels.append(f"[附件: {name}]")
        else:
            labels.append("[附件]")
    return " ".join(labels)


def parse_iso_unix(ts: Optional[str]) -> int:
    if not ts:
        return int(time.time())
    try:
        from datetime import datetime, timezone

        cleaned = ts.replace("Z", "+00:00")
        dt = datetime.fromisoformat(cleaned)
        if dt.tzinfo is None:
            dt = dt.replace(tzinfo=timezone.utc)
        return int(dt.timestamp())
    except Exception:
        return int(time.time())


class StorageBackend:
    """Abstracts reading/writing JSON files from either rclone remote or local directory."""

    @staticmethod
    def _rclone_cmd(*args: str) -> List[str]:
        return ["rclone", *RCLONE_EXTRA_ARGS, *args]

    def read_text(self, rel_path: str) -> Optional[str]:
        if RCLONE_REMOTE:
            target = f"{RCLONE_REMOTE}/{rel_path.lstrip('/')}"
            try:
                res = subprocess.run(
                    self._rclone_cmd("cat", target),
                    stdin=subprocess.DEVNULL,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    encoding="utf-8-sig",
                    errors="replace",
                    timeout=RCLONE_TIMEOUT_SEC,
                )
            except subprocess.TimeoutExpired:
                log.warning("rclone cat timed out after %.0fs (%s)", RCLONE_TIMEOUT_SEC, target)
                return None
            except Exception as exc:
                log.warning("rclone cat error (%s): %s", target, exc)
                return None
            if res.returncode == 0:
                return res.stdout.lstrip("\ufeff")
            if res.stderr.strip():
                log.warning("rclone cat failed (%s): %s", target, res.stderr.strip())
            return None
        path = BRIDGE_DIR / rel_path
        if path.exists():
            return path.read_text(encoding="utf-8-sig").lstrip("\ufeff")
        return None

    def list_dir_modtimes(self, rel_dir: str) -> Dict[str, str]:
        if RCLONE_REMOTE:
            target = f"{RCLONE_REMOTE}/{rel_dir.strip('/')}"
            try:
                res = subprocess.run(
                    self._rclone_cmd("lsf", "--files-only", "--format", "pt", "--separator", "|", target),
                    stdin=subprocess.DEVNULL,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                    timeout=RCLONE_TIMEOUT_SEC,
                )
            except subprocess.TimeoutExpired:
                log.warning("rclone lsf timed out after %.0fs (%s)", RCLONE_TIMEOUT_SEC, target)
                return {}
            except Exception as exc:
                log.warning("rclone lsf error (%s): %s", target, exc)
                return {}
            if res.returncode != 0:
                if res.stderr.strip():
                    log.warning("rclone lsf failed (%s): %s", target, res.stderr.strip())
                return {}
            result: Dict[str, str] = {}
            for line in res.stdout.splitlines():
                line = line.strip()
                if not line:
                    continue
                if "|" in line:
                    name, modtime = line.split("|", 1)
                    result[name.strip()] = modtime.strip()
                else:
                    result[line] = ""
            return result
        d = BRIDGE_DIR / rel_dir
        if not d.exists():
            return {}
        return {p.name: str(p.stat().st_mtime_ns) for p in d.iterdir() if p.is_file()}

    def write_text(self, rel_path: str, content: str) -> bool:
        if RCLONE_REMOTE:
            target = f"{RCLONE_REMOTE}/{rel_path.lstrip('/')}"
            try:
                res = subprocess.run(
                    self._rclone_cmd("rcat", target),
                    input=content,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                    timeout=RCLONE_TIMEOUT_SEC,
                )
            except subprocess.TimeoutExpired:
                log.warning("rclone rcat timed out after %.0fs (%s)", RCLONE_TIMEOUT_SEC, target)
                return False
            except Exception as exc:
                log.warning("rclone rcat error (%s): %s", target, exc)
                return False
            if res.returncode != 0:
                log.warning("rclone rcat failed (%s): %s", target, res.stderr.strip())
                return False
            return True
        path = BRIDGE_DIR / rel_path
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")
        return True


class TeamsState:
    def __init__(self, storage: StorageBackend) -> None:
        self.storage = storage
        self.chats: Dict[str, Dict[str, Any]] = {}
        self.id_to_chat: Dict[int, str] = {}
        self.chat_to_id: Dict[str, int] = {}
        self.chat_titles: Dict[str, str] = {}
        self.messages_by_chat: Dict[str, List[Dict[str, Any]]] = {}
        self.msg_modtimes: Dict[str, str] = {}
        self.seen_msg_ids: Set[str] = set()
        self.initialized = False
        self.clients: Set[Any] = set()
        self.detected_self_aad_id: str = ""
        self.detected_self_names: Set[str] = set()
        self.recent_outgoing: List[Tuple[str, str, float]] = []

    def _is_self_name(self, display_name: str) -> bool:
        name = (display_name or "").strip().lower()
        if not name:
            return False
        if name in self.detected_self_names:
            return True
        if SELF_EMAIL and SELF_EMAIL != "your.name@company.com" and SELF_EMAIL in name:
            return True
        if SELF_DISPLAY_NAME and SELF_DISPLAY_NAME.strip().lower() not in ("", "teams user", "your name"):
            if SELF_DISPLAY_NAME.strip().lower() == name:
                return True
        return False

    def _is_self_user(self, user_obj: Optional[Dict[str, Any]]) -> bool:
        if not user_obj:
            return False
        aad_id = (user_obj.get("id") or "").strip().lower()
        name = (user_obj.get("displayName") or "").strip()
        if self.detected_self_aad_id and aad_id == self.detected_self_aad_id:
            if name:
                self.detected_self_names.add(name.lower())
            return True
        if self._is_self_name(name):
            if aad_id:
                self.detected_self_aad_id = aad_id
            return True
        return False

    def _detect_self_from_chats(self, chat_list: List[Dict[str, Any]]) -> None:
        if self.detected_self_aad_id:
            return
        guid_counts: collections.Counter = collections.Counter()
        for c in chat_list:
            cid = c.get("id") or ""
            m = ONE_ON_ONE_ID_RE.match(cid)
            if m:
                guid_counts[m.group(1).lower()] += 1
                guid_counts[m.group(2).lower()] += 1
        top = guid_counts.most_common(2)
        if top and top[0][1] >= 2 and (len(top) == 1 or top[0][1] > top[1][1]):
            self.detected_self_aad_id = top[0][0]
            log.info("Auto-detected self AAD id from 1:1 chat IDs: %s", self.detected_self_aad_id)

    def _learn_self_from_outbox(self, chat_id: str, msg: Dict[str, Any]) -> None:
        if self.detected_self_aad_id or not self.recent_outgoing:
            return
        user = ((msg.get("from") or {}).get("user")) or {}
        aad_id = (user.get("id") or "").strip().lower()
        if not aad_id:
            return
        body_text = html_to_text((msg.get("body") or {}).get("content") or "").strip()
        if not body_text:
            return
        now = time.time()
        self.recent_outgoing = [(c, t, ts) for (c, t, ts) in self.recent_outgoing if now - ts <= 300]
        for c, t, _ in self.recent_outgoing:
            if c == chat_id and t == body_text:
                self.detected_self_aad_id = aad_id
                log.info("Auto-detected self AAD id from outbox echo: %s (%s)", aad_id, user.get("displayName") or "")
                return

    def _to_ob11_message(self, chat_id: str, chat_type: str, msg: Dict[str, Any]) -> Dict[str, Any]:
        ob11_chat_id = self.chat_to_id[chat_id]
        raw_msg_id = str(msg.get("id") or "")
        msg_int_id = stable_int_id(f"{chat_id}:{raw_msg_id}")
        user = ((msg.get("from") or {}).get("user")) or {}
        sender_name = user.get("displayName") or "Teams User"
        sender_aad = user.get("id") or sender_name
        is_self = self._is_self_user(user)
        sender_ob11_id = SELF_USER_ID if is_self else (ob11_chat_id if chat_type == "oneOnOne" else stable_int_id(sender_aad))
        body_html = (msg.get("body") or {}).get("content") or ""
        text = html_to_text(body_html)
        att_text = format_attachments(msg.get("attachments"))
        if att_text:
            text = f"{text}\n{att_text}".strip() if text else att_text
        ts = parse_iso_unix(msg.get("createdDateTime"))

        ev: Dict[str, Any] = {
            "time": ts,
            "self_id": SELF_USER_ID,
            "post_type": "message_sent" if is_self else "message",
            "message_type": "private" if chat_type == "oneOnOne" else "group",
            "sub_type": "friend" if chat_type == "oneOnOne" else "normal",
            "message_id": msg_int_id,
            "user_id": sender_ob11_id,
            "message": [{"type": "text", "data": {"text": text or "[Empty]"}}],
            "raw_message": text or "[Empty]",
            "sender": {
                "user_id": sender_ob11_id,
                "nickname": sender_name,
                "card": sender_name,
            },
        }
        if chat_type != "oneOnOne":
            ev["group_id"] = ob11_chat_id
        else:
            ev["target_id"] = ob11_chat_id
        return ev

    async def poll_once(self) -> None:
        raw_chats = await asyncio.to_thread(self.storage.read_text, "chats.json")
        if not raw_chats:
            return
        try:
            data = json.loads(raw_chats)
        except Exception as exc:
            log.warning("Failed parsing chats.json: %s", exc)
            return

        chat_list = data.get("value") if isinstance(data, dict) else data
        if not isinstance(chat_list, list):
            return

        self._detect_self_from_chats(chat_list)

        # Also read per-chat message dumps if Flow 1 writes them into /AnnaTeamsBridge/msgs/
        msg_files = await asyncio.to_thread(self.storage.list_dir_modtimes, "msgs")
        new_events: List[Dict[str, Any]] = []

        for c in chat_list:
            chat_id = c.get("id")
            if not chat_id:
                continue
            chat_type = c.get("chatType") or "group"
            cid_int = stable_int_id(chat_id)
            self.chats[chat_id] = c
            self.chat_to_id[chat_id] = cid_int
            self.id_to_chat[cid_int] = chat_id

            topic = (c.get("topic") or "").strip()
            preview = c.get("lastMessagePreview") or {}
            preview_user = ((preview.get("from") or {}).get("user")) or {}
            preview_name = preview_user.get("displayName") or ""

            if topic:
                self.chat_titles[chat_id] = topic
            elif chat_type == "oneOnOne" and preview_name and not self._is_self_user(preview_user):
                self.chat_titles[chat_id] = preview_name
            elif chat_id not in self.chat_titles or self._is_self_name(self.chat_titles.get(chat_id, "")):
                self.chat_titles[chat_id] = f"Teams {chat_type}"

            msgs: List[Dict[str, Any]] = []
            fname = safe_chat_filename(chat_id)
            if fname in msg_files:
                remote_mod = msg_files[fname]
                cached_mod = self.msg_modtimes.get(fname)
                # Only fetch msgs/<fname> when modtime is unknown/changed; otherwise reuse parsed messages.
                if remote_mod and cached_mod == remote_mod and chat_id in self.messages_by_chat:
                    msgs = []
                else:
                    raw_m = await asyncio.to_thread(self.storage.read_text, f"msgs/{fname}")
                    if raw_m:
                        try:
                            mdata = json.loads(raw_m)
                            mvals = mdata.get("value") if isinstance(mdata, dict) else mdata
                            if isinstance(mvals, list):
                                msgs = mvals
                                if remote_mod:
                                    self.msg_modtimes[fname] = remote_mod
                        except Exception:
                            pass

            if not msgs and chat_id in self.messages_by_chat and fname in msg_files and msg_files[fname] == self.msg_modtimes.get(fname):
                continue

            if not msgs and preview and preview.get("id"):
                msgs = [preview]

            # Sort ascending by createdDateTime
            msgs_sorted = sorted(msgs, key=lambda m: m.get("createdDateTime") or "")
            for m in msgs_sorted:
                self._learn_self_from_outbox(chat_id, m)

            # Update title from history if still generic or accidentally set to self
            cur_title = self.chat_titles.get(chat_id, "")
            if chat_type == "oneOnOne" and (not cur_title or cur_title.startswith("Teams ") or self._is_self_name(cur_title)):
                for m in reversed(msgs_sorted):
                    u = ((m.get("from") or {}).get("user")) or {}
                    dn = u.get("displayName") or ""
                    if dn and not self._is_self_user(u):
                        self.chat_titles[chat_id] = dn
                        break

            ob_list = []
            for m in msgs_sorted:
                mid = str(m.get("id") or "")
                if not mid:
                    continue
                ob = self._to_ob11_message(chat_id, chat_type, m)
                ob_list.append(ob)
                key = f"{chat_id}:{mid}"
                if key not in self.seen_msg_ids:
                    self.seen_msg_ids.add(key)
                    if self.initialized and ob.get("post_type") == "message":
                        new_events.append(ob)

            if ob_list:
                self.messages_by_chat[chat_id] = ob_list

        self.initialized = True
        for ev in new_events:
            await self.broadcast(ev)

    async def broadcast(self, payload: Dict[str, Any]) -> None:
        if not self.clients:
            return
        raw = json.dumps(payload, ensure_ascii=False)
        dead = []
        for ws in list(self.clients):
            try:
                await ws.send(raw)
            except Exception:
                dead.append(ws)
        for ws in dead:
            self.clients.discard(ws)

    async def send_outgoing(self, chat_id: str, plain_text: str, graph_body: Dict[str, Any]) -> Tuple[bool, int]:
        ts_ms = int(time.time() * 1000)
        fname = f"outbox/msg_{ts_ms}_{stable_int_id(plain_text or 'media') % 10000}.json"
        payload = json.dumps(
            {"chatId": chat_id, "text": plain_text, "graphBody": graph_body},
            ensure_ascii=False,
        )
        ok = await asyncio.to_thread(self.storage.write_text, fname, payload)
        if ok and plain_text.strip():
            self.recent_outgoing.append((chat_id, plain_text.strip(), time.time()))
        return ok, ts_ms


QQ_FACE_EMOJI: Dict[str, str] = {
    "0": "😮", "1": "😣", "2": "😍", "3": "😳", "4": "😎", "5": "😭", "6": "☺️",
    "7": "🤐", "8": "😴", "9": "😭", "10": "😳", "11": "😡", "12": "😜", "13": "😁",
    "14": "🙂", "15": "😞", "16": "😎", "18": "😫", "19": "🤮", "20": "🤭", "21": "😊",
    "22": "🙄", "23": "😤", "24": "😋", "25": "😪", "26": "😨", "27": "😓", "28": "😄",
    "29": "😌", "30": "😤", "31": "🤬", "32": "❓", "33": "🤫", "34": "😵", "35": "😖",
    "36": "💀", "37": "🔨", "38": "👋", "39": "😅", "40": "🤧", "41": "💣", "42": "💩",
    "43": "🐛", "46": "🐷", "49": "🤗", "50": "🥺", "53": "🍰", "54": "⚡", "55": "💣",
    "56": "🔪", "57": "⚽", "59": "💩", "60": "☕", "61": "🍚", "63": "🌹", "64": "🥀",
    "66": "❤️", "67": "💔", "69": "🎁", "74": "☀️", "75": "🌙", "76": "👍", "77": "👎",
    "78": "🤝", "79": "✌️", "85": "💋", "86": "😖", "89": "🍉", "96": "😰", "97": "😅",
    "98": "🤧", "99": "👏", "100": "😳", "101": "😏", "102": "😤", "103": "😤", "104": "🥱",
    "105": "😒", "106": "🥺", "107": "🥹", "108": "😈", "109": "😘", "110": "😨", "111": "🥺",
    "112": "🔪", "113": "🍺", "114": "🏀", "115": "🏓", "116": "💋", "118": "🙏", "119": "😏",
    "120": "✊", "121": "🤞", "122": "🤟", "123": "🙅", "124": "👌", "125": "🥰", "126": "😡",
    "127": "💫", "128": "🙇", "129": "👀", "136": "🎊", "137": "🧨", "138": "🏮", "140": "🎤",
    "144": "🎉", "145": "🙏", "146": "💢", "147": "🍭", "148": "🍼", "151": "✈️", "158": "💵",
    "168": "💊", "169": "🔫", "171": "🍵", "172": "😜", "173": "😭", "174": "😒", "175": "😏",
    "176": "🤓", "177": "😵", "178": "😜", "179": "🤩", "180": "😳", "181": "😏", "182": "😂",
    "183": "🧐", "185": "🐴", "187": "👻", "190": "🌹", "192": "🧧", "193": "😊", "201": "👍",
    "203": "🤗", "212": "😳", "262": "😨", "264": "🤦", "265": "🙄", "266": "🤭", "267": "🙏",
    "268": "❓", "270": "😏", "271": "😭", "272": "😴", "277": "🐶", "281": "😒", "282": "🤝",
    "284": "😢", "285": "🥰", "287": "🥳", "289": "🤩", "293": "🐟", "294": "🙏", "297": "🙏",
    "298": "💪", "299": "🥹", "305": "🥳", "306": "🫶", "307": "🫡", "311": "🤯", "312": "🥳",
    "314": "🧐", "317": "🫥", "318": "🥹", "319": "🫠", "320": "🫣", "324": "🫠", "326": "🤐",
}


def _sniff_image_mime(raw: bytes) -> str:
    if raw.startswith(b"\x89PNG\r\n\x1a\n"):
        return "image/png"
    if raw.startswith(b"\xff\xd8\xff"):
        return "image/jpeg"
    if raw.startswith((b"GIF87a", b"GIF89a")):
        return "image/gif"
    if len(raw) >= 12 and raw[:4] == b"RIFF" and raw[8:12] == b"WEBP":
        return "image/webp"
    return "image/png"


def _resolve_image_b64(src: str) -> Optional[Tuple[str, str]]:
    if not src:
        return None
    if src.startswith("base64://"):
        b64_raw = src[9:].strip()
        try:
            raw = base64.b64decode(b64_raw)
            return base64.b64encode(raw).decode("ascii"), _sniff_image_mime(raw)
        except Exception:
            return None
    if src.startswith("http://") or src.startswith("https://"):
        try:
            req = urllib.request.Request(
                src,
                headers={"User-Agent": "Mozilla/5.0", "Referer": "https://im.qq.com/"},
            )
            with urllib.request.urlopen(req, timeout=10) as resp:
                raw = resp.read(8 * 1024 * 1024)
            if not raw:
                return None
            return base64.b64encode(raw).decode("ascii"), _sniff_image_mime(raw)
        except Exception as exc:
            log.warning("Failed fetching sticker/image URL (%s): %s", src[:80], exc)
            return None
    return None


def build_outgoing_payload(msg_param: Any) -> Tuple[str, Optional[Dict[str, Any]]]:
    if isinstance(msg_param, str):
        text = msg_param
        if not text:
            return "", None
        return text, {"body": {"contentType": "text", "content": text}}

    if not isinstance(msg_param, list):
        text = str(msg_param or "")
        if not text:
            return "", None
        return text, {"body": {"contentType": "text", "content": text}}

    plain_parts: List[str] = []
    html_parts: List[str] = []
    hosted_contents: List[Dict[str, Any]] = []

    for seg in msg_param:
        if not isinstance(seg, dict):
            continue
        stype = seg.get("type")
        data = seg.get("data") or {}
        if stype == "text":
            t = str(data.get("text") or "")
            plain_parts.append(t)
            html_parts.append(html.escape(t).replace("\n", "<br/>"))
        elif stype == "at":
            at_str = f"@{data.get('name') or data.get('qq') or ''}"
            plain_parts.append(at_str)
            html_parts.append(html.escape(at_str))
        elif stype == "face":
            fid = str(data.get("id") or "").strip()
            emoji_str = QQ_FACE_EMOJI.get(fid, f"[QQ表情#{fid}]")
            plain_parts.append(emoji_str)
            html_parts.append(html.escape(emoji_str))
        elif stype == "image":
            src = str(data.get("file") or data.get("url") or "").strip()
            resolved = _resolve_image_b64(src)
            if resolved:
                b64_str, mime = resolved
                cid_num = str(len(hosted_contents) + 1)
                hosted_contents.append(
                    {
                        "@microsoft.graph.temporaryId": cid_num,
                        "contentBytes": b64_str,
                        "contentType": mime,
                    }
                )
                plain_parts.append("[圖片]")
                html_parts.append(
                    f'<img src="../hostedContents/{cid_num}/$value" style="max-width:320px;vertical-align:bottom;" />'
                )
            else:
                plain_parts.append("[圖片]")
                html_parts.append("[圖片]")

    plain_text = "".join(plain_parts)
    if not plain_text and not hosted_contents:
        return "", None

    if hosted_contents:
        return plain_text or "[圖片]", {
            "body": {
                "contentType": "html",
                "content": f"<p>{''.join(html_parts)}</p>",
            },
            "hostedContents": hosted_contents,
        }

    return plain_text, {
        "body": {
            "contentType": "text",
            "content": plain_text,
        }
    }


async def handle_ws(websocket: Any, state: TeamsState) -> None:
    req_path = getattr(websocket, "path", "") or getattr(getattr(websocket, "request", None), "path", "") or ""
    headers = getattr(websocket, "request_headers", None) or getattr(getattr(websocket, "request", None), "headers", {})
    auth_header = headers.get("Authorization", "") if headers else ""
    parsed = urllib.parse.urlparse(req_path)
    qs = urllib.parse.parse_qs(parsed.query)
    token = ""
    if auth_header.lower().startswith("bearer "):
        token = auth_header[7:].strip()
    elif "access_token" in qs:
        token = qs["access_token"][0]

    if ACCESS_TOKEN and token != ACCESS_TOKEN:
        await websocket.close(code=1008, reason="Unauthorized")
        return

    state.clients.add(websocket)
    log.info("Client connected (%d active)", len(state.clients))
    await websocket.send(
        json.dumps(
            {
                "time": int(time.time()),
                "self_id": SELF_USER_ID,
                "post_type": "meta_event",
                "meta_event_type": "lifecycle",
                "sub_type": "connect",
            }
        )
    )

    try:
        async for raw in websocket:
            try:
                req = json.loads(raw)
            except Exception:
                continue
            action = req.get("action")
            params = req.get("params") or {}
            echo = req.get("echo")

            data: Any = []
            retcode = 0
            status = "ok"

            if action == "get_login_info":
                data = {"user_id": SELF_USER_ID, "nickname": SELF_DISPLAY_NAME}
            elif action == "get_friend_list":
                data = [
                    {
                        "user_id": state.chat_to_id[cid],
                        "nickname": state.chat_titles.get(cid, "Teams Chat"),
                        "remark": state.chat_titles.get(cid, "Teams Chat"),
                    }
                    for cid, c in state.chats.items()
                    if (c.get("chatType") or "") == "oneOnOne"
                ]
            elif action == "get_group_list":
                data = [
                    {
                        "group_id": state.chat_to_id[cid],
                        "group_name": state.chat_titles.get(cid, "Teams Group"),
                    }
                    for cid, c in state.chats.items()
                    if (c.get("chatType") or "") != "oneOnOne"
                ]
            elif action == "get_recent_contact":
                recents = []
                for cid, c in state.chats.items():
                    ctype = c.get("chatType") or "group"
                    msgs = state.messages_by_chat.get(cid) or []
                    last_msg = msgs[-1] if msgs else None
                    recents.append(
                        {
                            "chatType": 1 if ctype == "oneOnOne" else 2,
                            "peerUin": str(state.chat_to_id[cid]),
                            "peerName": state.chat_titles.get(cid, "Teams"),
                            "msgTime": last_msg["time"] if last_msg else parse_iso_unix(c.get("lastUpdatedDateTime")),
                            "lastestMsg": last_msg or {},
                        }
                    )
                data = recents
            elif action in ("get_friend_msg_history", "get_group_msg_history"):
                peer_int = int(params.get("user_id") or params.get("group_id") or 0)
                cid = state.id_to_chat.get(peer_int)
                data = {"messages": state.messages_by_chat.get(cid, []) if cid else []}
            elif action in ("send_private_msg", "send_group_msg", "send_msg"):
                peer_int = int(params.get("user_id") or params.get("group_id") or 0)
                cid = state.id_to_chat.get(peer_int)
                plain_text, graph_body = await asyncio.to_thread(build_outgoing_payload, params.get("message"))
                if not cid or graph_body is None:
                    retcode = 1400
                    status = "failed"
                    data = None
                else:
                    ok, msg_id = await state.send_outgoing(cid, plain_text, graph_body)
                    if ok:
                        data = {"message_id": msg_id}
                    else:
                        retcode = 1500
                        status = "failed"
                        data = None
            else:
                data = {}

            resp = {"status": status, "retcode": retcode, "data": data, "echo": echo}
            await websocket.send(json.dumps(resp, ensure_ascii=False))
    except Exception:
        pass
    finally:
        state.clients.discard(websocket)
        log.info("Client disconnected (%d active)", len(state.clients))


async def poll_loop(state: TeamsState) -> None:
    while True:
        try:
            await state.poll_once()
        except Exception as exc:
            log.warning("Poll error: %s", exc)
        await asyncio.sleep(POLL_INTERVAL)


async def main() -> None:
    storage = StorageBackend()
    state = TeamsState(storage)
    asyncio.create_task(poll_loop(state))
    log.info("Teams OneBot11 bridge listening on ws://%s:%d (mode=%s, self_email=%s)", HOST, PORT, "rclone" if RCLONE_REMOTE else str(BRIDGE_DIR), SELF_EMAIL or "<unset>")
    async with websockets.serve(lambda ws: handle_ws(ws, state), HOST, PORT):
        await asyncio.Future()


if __name__ == "__main__":
    asyncio.run(main())
