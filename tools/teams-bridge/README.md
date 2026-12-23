# Microsoft Teams OneBot v11 Bridge (`tools/teams-bridge`)

免 IT 管理員 Entra App 審批、免 Power Automate Premium 授權、且**零郵件污染**的企業 M365 Teams 雙向橋接服務。

透過 Power Automate 標準免費連接器（`Microsoft Teams - 发送 Microsoft Graph HTTP 请求` + 個人版 `OneDrive`）作為雲端中繼，再由 OCI Ubuntu 端的輕量 Python 服務轉成標準 **OneBot v11 WebSocket**，讓 **Lumia 950 XL (WP10M)**、**SH-02L (Android 翻蓋機)** 與 **Windows Desktop** 直接用現成的 `AnnaMessagerNext` 即可收發公司 Teams 的私聊與群聊訊息。

---

## 架構概覽

```text
[公司 M365 Teams]
   ▲  │
   │  └─ Flow 1 (计划每 1 分鐘): GET /v1.0/me/chats?$expand=lastMessagePreview&$top=15
   │                             ──▶ 覆寫個人 OneDrive /AnnaTeamsBridge/chats.json
   │                             ──▶ (選配) 抓取各對話 msgs/<chat_id>.json
   │
   └──── Flow 2 (OneDrive 当文件创建时): 監聽 /AnnaTeamsBridge/outbox/
                                          ──▶ POST /v1.0/me/chats/{chatId}/messages
                                          ──▶ 刪除 outbox 檔案

[個人 OneDrive (/AnnaTeamsBridge)] ◀── rclone 讀寫 ──▶ [OCI teams_bridge.py :11491] ◀── OneBot11 WS ──▶ [AnnaMessagerNext]
```

---

> 若您已改用 **AnnaHub** 聚合後端，請優先參考 [AnnaHub 的 Teams Power Automate 設定指南](https://github.com/k237618899/AnnaHub/blob/main/docs/TEAMS_POWER_AUTOMATE.md)（免除獨立部署 `teams_bridge.py`）。

## 第一步：設定 Power Automate 兩條 Flow

### Flow 1：同步最近對話（`计划` 定時流）

1. **觸發器**：`计划` → `重复（Recurrence）`，間隔設為 **`1 分钟`**（或 `2 分钟`）。
2. **動作 1**：`Microsoft Teams` → **`发送 Microsoft Graph HTTP 请求`**
   - **URI**：`https://graph.microsoft.com/v1.0/me/chats?$expand=lastMessagePreview&$top=15`
   - **方法**：`GET`
   - **高级参数 → Content-Type**：`application/json`
3. **動作 2**：`OneDrive`（個人版）→ **`创建文件`**
   - **文件夹路径**：`/AnnaTeamsBridge`
   - **文件名**：`chats.json`
   - **文件内容**：插入動作 1 的動態內容 **`body`**（會自動覆寫同一份 `chats.json`，不產生垃圾檔案）。
4. **（選配）動作 3：同步單一對話完整歷史**
   - 新增 `应用到每一个（Apply to each）`，輸入選動作 1 的 `body/value`。
   - 裡面加 `Microsoft Teams - 发送 Microsoft Graph HTTP 请求 1`：
     - **URI**：`https://graph.microsoft.com/v1.0/me/chats/@{items('Apply_to_each')?['id']}/messages?$top=15`
     - **方法**：`GET`
     - **高级参数 → Content-Type**：`application/json`
   - 再接 `OneDrive - 创建文件 1`：
     - **文件夹路径**：`/AnnaTeamsBridge/msgs`
     - **文件名**：`@{replace(replace(items('Apply_to_each')?['id'], ':', '_'), '@', '_')}.json`
     - **文件内容**：該 Graph 請求的 **`body`**。

> 註：即使不加動作 3，光靠 `chats.json` 內的 `lastMessagePreview` 也能正常列出所有對話與最新一則訊息！加上動作 3 則可看到完整近期對話紀錄。

### Flow 2：發送訊息回 Teams（`自动` 雲端流）

1. **觸發器**：`OneDrive`（個人版）→ **`当文件创建时`**
   - **文件夹**：`/AnnaTeamsBridge/outbox`
   - **高级参数 → 增加子文件夹**：`否`
   - **高级参数 → 推断内容类型**：`是`
2. **動作 1**：`数据操作` → **`分析 JSON（Parse JSON）`**
   - **内容**：切換到 **「表达式（Expression）」** 輸入 `json(string(triggerBody()))`（直接選「文件内容」會因 `application/octet-stream` 類型而報錯）
   - **架构（Schema）**：
     ```json
     {
       "type": "object",
       "properties": {
         "chatId": { "type": "string" },
         "text": { "type": "string" },
         "graphBody": { "type": "object" }
       }
     }
     ```
3. **動作 2**：`Microsoft Teams` → **`发送 Microsoft Graph HTTP 请求`**
   - **URI**：`https://graph.microsoft.com/v1.0/me/chats/@{body('分析_JSON')?['chatId']}/messages`
   - **方法**：`POST`
   - **高级参数 → 正文（Body）**：直接填動態內容 **`graphBody`**（即 `@{body('分析_JSON')?['graphBody']}`，支援純文字、QQ 系統表情轉換後的 Emoji，以及透過 `hostedContents` 內嵌發送收藏表情與圖片！）
   - **高级参数 → Content-Type**：`application/json`
4. **（選配）動作 3**：`OneDrive`（個人版）→ **`删除文件`**
   - **文件**：觸發器的動態內容 **`文件标识符（Id）`**（發完即刪，保持資料夾整潔）。

---

## 第二步：在 OCI Ubuntu 部署 `teams_bridge.py`

1. 安裝依賴與**官方最新版** `rclone`（請勿使用 `apt install rclone`，Ubuntu/Debian 內建的 `v1.60.1-DEV` 與個人版 OneDrive 的 `my.microsoftpersonalcontent.com` 下載網域不相容會導致超時）：
   ```bash
   sudo apt update && sudo apt install -y python3-pip curl
   curl -fsSL https://rclone.org/install.sh | sudo bash
   pip3 install websockets
   ```
2. 綁定您的**個人微軟帳號 OneDrive**（依畫面指示在電腦瀏覽器跑 `rclone authorize "onedrive"` 貼回 Token，命名遠端為 `onedrive`）：
   ```bash
   rclone config
   # 確認能讀到 AnnaTeamsBridge：
   rclone lsf onedrive:AnnaTeamsBridge
   ```
3. 複製 `teams_bridge.py` 到 `/opt/teams-bridge/` 並設定 `systemd` 常駐：
   ```bash
   sudo mkdir -p /opt/teams-bridge
   sudo cp teams_bridge.py /opt/teams-bridge/
   sudo cp teams-bridge.service /etc/systemd/system/
   # 編輯 /etc/systemd/system/teams-bridge.service 修改 BRIDGE_TOKEN 與 SELF_EMAIL
   sudo systemctl daemon-reload
   sudo systemctl enable --now teams-bridge
   sudo journalctl -u teams-bridge -f
   ```
4. 記得在 OCI 防火牆 / 安全組放行 `11491/tcp`（建議套用 Cloudflare / Caddy / Nginx WSS 反向代理；若使用 Lucky STUN 301/307 壓平埠號，請確認 Cloudflare 網域已開啟小黃雲代理）。
5. **中國大陸伺服器 / 透明代理注意事項**：`rclone` 下載個人版 OneDrive 內容時會連線 `my.microsoftpersonalcontent.com`，若處於 OpenClash 等透明代理環境，請確保該網域未誤判為 `DIRECT`；或於 `teams-bridge.service` 的 `[Service]` 加上 `Environment="HTTPS_PROXY=http://..."`。

---

## 第三步：在 `AnnaMessagerNext` 連線

打開 **Lumia 950 XL (WP10M)**、**SH-02L (Android)** 或 **Windows Desktop**，進入右上角 **Settings（設定）**：
- 開啟 **「同時啟用 Microsoft Teams 橋接」**（Android 翻蓋機：`Enable Teams Bridge (Dual IM)`）
- **Teams Bridge 位址**：`ws://<你的OCI_IP>:11491`（或 `wss://你的網域/teams`，支援 STUN 301/307 重定向）
- **Teams Bridge Token**：填入你在 `BRIDGE_TOKEN` 設定的密碼，按下 **Save Preferences** 即可連線。

> 註：
> - 橋接器會自動從 1 對 1 `chatId` 交集及 `outbox` 回流辨識自身帳號，建議仍於 `teams-bridge.service` 填入正確的 `SELF_EMAIL`。
> - 連上後即可看到公司 Teams 的最近私聊與群組，並雙向收發文字、QQ 系統表情（自動轉成標準 Unicode Emoji）與圖片／收藏表情（受限於 Power Automate 免費版 OneDrive 觸發器輪詢間隔，發送約有數十秒至 1–2 分鐘延遲）。
