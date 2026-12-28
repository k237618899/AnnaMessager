# AnnaMessagerNext

輕量化、低記憶體佔用的跨平台 OneBot 11 & Milky 聊天客戶端，專為 **Windows 10 Mobile（Lumia 950 XL 等 1GB+ RAM 裝置）**、**Windows 10 / 11 桌面端** 與 **Android 傳統按鍵／翻蓋機（Android 5.0+ D-Pad 操作）** 重構設計。

> 本專案為自 [NapcatUWP / AnnaMessager](https://github.com/k237618899/NapcatUWP) 完全重構並獨立出來的新世代架構：將核心協定與狀態管理抽離至純 `Anna.Core`，移除舊專案依賴並針對行動端低記憶體與離線快取大幅最佳化。

---

## 核心特色

- **雙模式連線（直連 / AnnaHub 聚合閘道）**：
  - **直連模式**：支援 **OneBot v11 WebSocket**（相容 LLOneBot / LuckyLilliaBot / Lagrange.OneBot / NapCat）與 **Milky**（HTTP API + WebSocket Event），可選配獨立 `tools/teams-bridge`。
  - **AnnaHub 模式（`v1.0.37` 最新）**：一條 WebSocket（`ws://<host>:5100/ws`）即可同時聚合 **QQ、Microsoft Teams、WhatsApp 與 Telegram**；支援動態平台篩選標籤（`All | QQ | Teams | WhatsApp | Telegram | LINE`，`Chats` 與 `Groups` 分頁皆可篩選並高亮選中態）、高對比平台徽章（`HexToBrushConverter`）、桌面專屬拖曳欄寬分隔線（不影響 WP10M 窄螢幕）、多端已讀同步（`chat.read`）、返回聊天室自動保留目前篩選條件、群組 `@g.us`／頻道 `:channel:` 識別、完整 TG/WA/Teams 列表與發言者頭像同步，以及自動隱藏多餘的 Teams/轉碼設定。
  - **跨端體驗與穩定度修復（v1.0.34–v1.0.36）**：
    - 實作 `AnnaHubBackend.UploadFileAsync`（`v1.0.36`）：支援經 `/media/client-upload` 上傳並以 `FileSegment` 發送 `.xlsx` / `.pdf` / `.zip` / Office 等檔案（含非 ASCII 檔名安全 header 與未知二進位 `.bin` fallback）；`ChatSessionStore.UploadFileAsync` 補齊去重、分段回填與 `MessageUpdated` 事件，並在 `ChatRoomViewModel.SendFileAsync` 上浮失敗訊息。
    - UWP `InputBox_Paste` 將剪貼簿點陣圖重新編碼為 PNG（`v1.0.35`），修復貼圖送往 Teams 時因 BMP 格式被拒的問題。
    - `AnnaHubBackend.InferConversationType` 將 `@thread.v2`、`@thread.tacv2` 與 `:19:meeting_` 正確歸類為 `Group`（`v1.0.34`），修復 Teams 會議重複聊天室。
  - **跨端體驗與穩定度修復（v1.0.32–v1.0.33）**：
    - 修復 `Anna.UWP` 傳送 Teams 訊息時的跨執行緒閃退（`0xc000027b`）：`ChatSessionStore` 新增 `MessageUpdated` 事件取代背景執行緒直接呼叫 `NotifyUiRefreshed()`，由 `ChatRoomViewModel` 統一派回 UI 執行緒。
    - 解除 Hub 模式下硬清空 Teams 頭像的舊邏輯，並對缺少 `SenderAvatarUrl` 的 1:1 舊訊息自動從 `conv.AvatarUrl` 補齊頭像（UWP／Android 同步生效）。
    - UWP `AvatarImageConverter` 併發上限由 `4` 提升至 `8`、記憶體快取上限提升至 `400`，並新增 `LocalCacheFolder\avatar_cache` 磁碟快取（SHA-256 檔名），大幅加速列表頭像載入。
    - UWP 新增 `Ctrl+V`／貼上剪貼簿圖片發送預覽對話框（相容 WP10M 10586 `ContentDialog`）；`RedirectResolver` 修復 Lucky STUN 301/307 重定向遺失 `/ws` 路徑的問題。
    - `AnnaHubBackend` 支援 `message.updated` 就地更新（不重複增加未讀數）。
  - **跨端體驗與穩定度修復（v1.0.29–v1.0.31）**：
    - UWP `AvatarImageConverter` 與 Android `LowMemImageLoader` 補齊 `/media/` **4 條併發限流、失敗自動重試一次與 60 秒冷卻**，解決經 Cloudflare / Lucky 反代觸發 `522` / `520` 掉頭像的問題。
    - `GroupsViewModel` 新增平台篩選並於 UWP `Groups` 分頁補齊篩選按鈕列（UWP 與 Android 同步生效）。
    - UWP 聊天氣泡支援顯示多圖訊息的所有圖片並點擊放大；Android 翻蓋機混合訊息改透過動作選單開啟連結（不搶 D-Pad 焦點）；雙端表情／收藏表情送出補上異常防護防閃退。
  - **跨端體驗與穩定度修復（v1.0.24–v1.0.28）**：
    - 修復篩選 TG 後切換對話卡在 `Loading...`（`ChatRoomViewModel._historyLoadGeneration` 世代防護）。
    - 修復 Telegram 頻道 `:channel:` 即時訊息誤判為私聊導致標題變 ID、無 `TG` 徽章與靜音群組失效的問題。
    - 修復 `RefreshRecentConversationsAsync` 與 `RefreshDirectoryAsync` 未回填 `AvatarUrl` / `PlatformCode`，讓 **Telegram 與 WhatsApp 左側聊天列表頭像正常顯示**。
    - 修復重試 `tg:` 媒體時未正確路由至 Telegram 的問題（搭配 AnnaHub `FetchMessageAsync` 實現舊圖回源）。
    - **WP10M 設定雙寫備援**：`UwpJsonStorage` 將 `servers.json` / `preferences.json` 鏡像備份至 `ApplicationData.Current.LocalSettings`，徹底避免殺後台或異常檔案 ACL 導致重開變成空白登入頁。
    - 登入後清空 `Frame.BackStack`，避免 WP10M 在總聊天列表按返回鍵退回空白登入頁。
  - **圖片與語音發送修復（v1.0.20–v1.0.23）**：透過 `POST /media/client-upload` 自動上傳 `Base64Data`（保留本地預覽、45s 逾時、禁止自動重定向、失敗正確標記 `Failed` 狀態）並全路徑防護 `JValue` 例外；同步 `AnnaHubContracts.cs` 並新增 Telegram 徽章（`TG` / `#26A5E4`）。
  - 連接 AnnaHub 時，媒體轉碼會自動路由至 AnnaHub 內建的 `/media/proxy`（支援伺服器 NVIDIA `h264_nvenc` 硬體加速與 `rkey` 過期自動刷新），且對已位於 AnnaHub `/media/` 的本地圖片自動避免重複套娃代理。
  - AnnaHub `/media/{id}` 與 `/media/proxy/{kind}` 需要 Hub 用戶認證：客戶端僅對同源 Hub 媒體 URL（含 proxy 外層）附加 `access_token`，並原樣保留伺服器簽發的每檔 HMAC `token=`；第三方主機 URL 不會收到 `access_token`。
  - **歷史媒體補拉與重試（v1.0.19）**：WhatsApp 舊歷史圖片／影片於點開時經 `media.resolve`／`file.resolve` 向 sidecar 補抓解密；`complete`／`retryable`／`error` 狀態與重試 UI 區分成功、可重試及永久錯誤。
  - **x64 Release 已可實際使用（v1.0.19）**：.NET Native 保留 Json.NET 反射中繼資料，修復桌面 Release 啟動時的 `FieldAccessException`；Release 套件可載入快取並登入 AnnaHub。
- **低記憶體 UWP / Windows 10 Mobile 介面（`Anna.UWP`）**：
  - 單視窗響應式雙欄／窄螢幕自動切換、狀態欄主題色一致性、硬體返回鍵層級返回（預覽圖 → 轉發詳情 → 聊天列表）。
  - 圖片氣泡強制 `DecodePixelWidth = 240` 與 80 張 `WeakReference` 圖片快取上限，並支援點擊重試、`get_msg` / `get_image` URL 重新刷新與錯誤診斷彈窗。
  - 原生支援 **QQ 系統表情（336 組 PNG 渲染與雙分頁選單）**、收藏表情分頁自動載入更多、多層巢狀轉發 (`Forward`) 解析、回覆引用 (`Reply`) 與跳轉定位。
  - 語音訊息錄製發送（M4A）與本地／遠端播放、相機拍照／檔案圖片上傳、群檔案下載與多媒體預覽。
  - 聊天室長按置頂／靜音、預設靜音所有群組開關。
  - **雙模式背景通知開關**（因自簽 W10M 無法使用已停服的官方 WNS）：
    - **模式 A（開啟）**：`ExtendedExecutionSession` 背景長連線即時接收與 Toast 通知（支援鎖屏／背景時仍對當前開啟聊天室通知）。
    - **模式 B（關閉，預設省電）**：`TimeTrigger` 每 15 分鐘單程序背景檢查新訊息並發送本地 Toast。
- **Android 翻蓋／按鍵機原生客戶端（`Anna.Android`）**：
  - 100% D-Pad 方向鍵與確定鍵操作（支援非觸控硬體裝置），低頻寬保護與外部影音／檔案播放器聯動。
  - 聊天室底列採獨立 **`[☺]`**（表情／收藏表情，網格尾端整合 `更多...` 載入）與 **`[+]`**（`MediaRecorder` M4A/AAC 錄音發送、選圖壓縮、零依賴 `CameraFileProvider` 拍照發送）雙按鈕；支援單次矩陣 EXIF 旋轉縮放與 OOM 回退、進聊天室預設聚焦輸入框，以及點完 `Older` 自動聚焦訊息列表並保留捲動錨點。
- **伺服器端輕量 FFmpeg 轉碼代理（`tools/media-proxy`）**：
  - 解決 WP10 無法原生解碼 WebP、HEVC (`hvc1`) 影片及騰訊 SILK 語音的問題，並可限制輸出解析度與碼率（預設寬 640px、24fps、650kbps）節省手機流量。
- **Microsoft Teams 雙開橋接（`tools/teams-bridge`，可選開關）**：
  - 免 IT 管理員 Entra App 審批、免 Power Automate Premium 授權，透過 Power Automate 標準免費連接器（`Teams Graph HTTP` ＋個人版 `OneDrive`）與 OCI `teams_bridge.py` 轉接成 OneBot v11 WebSocket。
  - 支援在設定頁隨時開關，於登入 QQ 的同時在專屬的 `MS-Teams`（翻蓋機為 `5.Tms`）分頁獨立收發公司 Teams 的私聊與群聊訊息（支援文字、QQ 系統表情轉 Emoji 與圖片／收藏表情內嵌發送，未連線時自動隱藏該分頁）。

---

## 螢幕截圖（已去識別化）

| Windows 10 Mobile (Lumia 950 XL) | Windows 10 / 11 Desktop | Android 翻蓋機 |
| :---: | :---: | :---: |
| ![Windows 10 Mobile 聊天介面](docs/screenshots/win10m-chat.png) | ![Windows Desktop 雙欄介面](docs/screenshots/windows-desktop.png) | ![Android 翻蓋機聊天介面](docs/screenshots/android-flip.png) |

---

## 專案目錄結構

```text
AnnaMessagerNext/
├── AnnaNext.sln                  # Core / Tests / Android 解決方案 (.NET 10 SDK)
├── AnnaNext.UWP.sln              # Core / UWP 解決方案 (Visual Studio 2017 / MSBuild 15)
├── src/
│   ├── Anna.Core/                # 跨平台核心 (netstandard1.4;net10.0, C# 7.3)
│   ├── Anna.UWP/                 # Windows 10 / Windows 10 Mobile 客戶端
│   └── Anna.Android/             # Android 5.0+ 按鍵翻蓋機客戶端 (.NET for Android)
├── tests/
│   └── Anna.Core.Tests/          # xUnit 單元測試 (目前 128 項全數通過)
├── tools/
│   ├── media-proxy/              # Docker / systemd Python+FFmpeg 媒體轉碼代理
│   └── teams-bridge/             # Power Automate + OneDrive Microsoft Teams 橋接服務
└── docs/
    ├── BUILD_AND_DEPLOY.md       # 建置、簽署與實機部署指南
    ├── IMPROVEMENTS-2026-12-21.md # 本次媒體安全／WhatsApp／桌面 Release 改進說明
    └── screenshots/              # README 展示截圖
```

---

## 快速開始

詳細建置、自簽憑證與實機部署步驟請參閱 [docs/BUILD_AND_DEPLOY.md](docs/BUILD_AND_DEPLOY.md)。

```powershell
# 執行核心單元測試
dotnet test tests\Anna.Core.Tests\Anna.Core.Tests.csproj -c Release

# 建置 Android Release APK
dotnet build src\Anna.Android\Anna.Android.csproj -c Release
```

## 未來展望與跨平台路線圖

除了目前支援的 **Windows 10/11**、**Windows 10 Mobile（Lumia 950 XL）** 與 **Android 5.0+ 翻蓋／按鍵機（SH-02L）** 外，後續跨平台擴展方向如下（詳見 [TODO.md](TODO.md)）：

| 階段 | 目標平台 | 規劃方案 | 關鍵特點 |
| :---: | :--- | :--- | :--- |
| **Phase 1** | **Web / 現代 iOS (16.4+)** | **`/web/` 現代 PWA 版**（由 `AnnaHub` 同源託管） | `manifest.json` + Service Worker + **Web Push 推播** + `MediaRecorder` 語音；免 $99 憑證與 7 天重簽 |
| **Phase 1-Lite** | **iOS 9 (iPhone 4s / iTouch 5)、Xperia Play (Android 2.3/4.x) 與古董裝置** | **`/lite/` 極輕量 ES5 Web 版** + HTTP 輪詢 Fallback | 零框架 20–40 KB、512 MB RAM 友善、原生硬解 540p H.264 Baseline 與 1024px JPEG；舊瀏覽器由 `/web/` 自動導向 |
| **Phase 2** | **Linux 桌面端** | **`Anna.Desktop`（Avalonia UI / .NET 10）** | **100% 複用 `Anna.Core`**，高效能低記憶體，支援 DBus 通知、`xdg-open` 與 AppImage |
| **Phase 3** | **macOS 桌面端** | 共用 **`Anna.Desktop`（Avalonia UI）** | 透過 GitHub Actions `macos-latest` CI 免費建置 `.app` / `.dmg`（Apple Silicon & Intel） |
| **Phase 4（可選）** | **Xperia Play 原生按鍵彩蛋 / 現代 iOS 原生** | API 10 純 Java 超輕量 APK / `Avalonia iOS` | Xperia Play 綁定實體 `D-Pad`、`×`/`○`、`L/R` 按鍵；現代 iOS 原生端視 PWA 體驗決定是否啟動 |

## 授權條款

本專案採用 [GNU Affero General Public License v3.0 (AGPL-3.0)](LICENSE) 授權。
