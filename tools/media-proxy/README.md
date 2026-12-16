# AnnaNext FFmpeg 媒體轉碼代理（Docker / systemd 部署）

LLBot 內建的 `ffmpeg` 插件僅用於內部收發語音編碼與 `get_record`，無法直接對外轉換來自 QQ CDN 的 `.webp` 貼圖、HEVC (`hvc1`) 影片或 `.amr`/`.silk` 語音串流。  
為避免用 `screen` 手動維持終端窗口，推薦使用 **Docker Compose（與你的 `lilia` 容器同方式常駐重啟）** 或 **systemd 背景服務**。

## 方式 A：Docker Compose 一鍵常駐（最推薦）

將 `tools/media-proxy/` 放到伺服器任意目錄（例如 `~/anna-proxy`），或直接把底下 8 行加入你現有的 `~/lilia/docker-compose.yml` 中：

```yaml
  anna-media-proxy:
    image: python:3.11-alpine
    container_name: anna-media-proxy
    restart: unless-stopped
    ports:
      - "11495:11495"
    volumes:
      - ./ffmpeg_proxy.py:/app/ffmpeg_proxy.py:ro
    command: sh -c "which ffmpeg >/dev/null || apk add --no-cache ffmpeg; python3 /app/ffmpeg_proxy.py"
```

啟動後完全背景執行、開機自啟、崩潰自動重啟：
```bash
docker compose up -d
```

若本機已有 `compose.yaml` 與 `Dockerfile`（位於本目錄），也可直接執行：
```bash
docker compose up -d --build
```

## 方式 B：Ubuntu `systemd` 常駐服務（不用 Docker）

```bash
sudo apt update && sudo apt install -y ffmpeg python3
sudo mkdir -p /opt/anna-proxy
sudo cp ffmpeg_proxy.py /opt/anna-proxy/ffmpeg_proxy.py

sudo tee /etc/systemd/system/anna-media-proxy.service >/dev/null <<'EOF'
[Unit]
Description=AnnaNext FFmpeg Media Proxy
After=network-online.target

[Service]
Type=simple
ExecStart=/usr/bin/python3 /opt/anna-proxy/ffmpeg_proxy.py
Restart=always
RestartSec=3

[Install]
WantedBy=multi-user.target
EOF

sudo systemctl daemon-reload
sudo systemctl enable --now anna-media-proxy
```

啟動後請確認防火牆開啟 `11495/tcp`，並在 AnnaNext 設定的 **FFmpeg 媒體轉碼代理 (可選)** 填入 `http://<伺服器IP>:11495`。

## 預設頻寬與伺服器負載限制（可透過環境變數微調）

- `ANNA_VIDEO_MAX_WIDTH=640`：影片最高寬度 640px（適合手機螢幕）
- `ANNA_VIDEO_FPS=24`：最高 24fps
- `ANNA_VIDEO_MAXRATE=650k` / `ANNA_VIDEO_BUFSIZE=1300k`：視訊碼率上限 650 kbps
- `ANNA_VIDEO_AUDIO_BITRATE=64k`：AAC 音訊 64 kbps（語音 MP3 同為 64 kbps）
- `ANNA_IMAGE_MAX_WIDTH=960`：圖片最高寬度 960px
