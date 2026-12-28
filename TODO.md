# AnnaMessagerNext TODO & 開發路線圖

## 已完成里程碑 (v1.0.37 — 2026-12-28)

- [x] **多圖非同步載入與圖文混排順序**：以 `OrderedContentPanel` 取代舊版只讀同步快取的 `SyncExtraBubbleImages`，依原始 `Segments` 順序渲染多圖與圖文混排，支援非同步 `Resolve`/`Refresh`、`Base64`、圓角、重試防連點與容器回收記憶體清理。
- [x] **平台徽章配色與篩選按鈕高亮**：更新為高對比 Web 配色（`QQ` `#0EA5E9`、`TG` `#1D4ED8`、`Tms` `#6D28D9`、`WA` `#16A34A`、`Line` `#65A30D`），補上 `HexToBrushConverter` 與 `Chats`/`Groups` 篩選按鈕選中態（`FilterChipBg`/`FilterChipFg`）。
- [x] **桌面專屬拖曳分隔線**：僅於 `WideState`（`>= 720px`）顯示並以 `LocalSettings` 記憶（`240–560px`），`NarrowState`（WP10M 手機）維持隱藏且不受影響。
- [x] **多端已讀狀態同步與卡片去重**：
  - [x] `AnnaHubBackend` 監聽 `chat.read`（及 `message.read` 且 `still_unread_count == 0`）並觸發 `ChatRead`；`ChatSessionStore` 清零未讀並持久化，`RefreshRecentConversationsAsync` 於 Hub 模式同步伺服器 `UnreadCount`。
  - [x] `OneBot11SegmentCodec.FormatJsonCardDescription` 去除 `[QQ小程序]` 前綴造成的重複描述；`IsHubMode` 頂欄精簡僅顯示暱稱。
  - [x] 同步更新 UWP 與 Android（含 `AndroidManifest.xml`）至 `1.0.37`；`Anna.Core.Tests` **128/128** 全數通過。

## 已完成里程碑 (v1.0.34–v1.0.36 — 2026-12-24 ~ 2026-12-25)

- [x] **AnnaHub 檔案上傳與狀態回填（v1.0.36）**：
  - [x] 實作 `AnnaHubBackend.UploadFileAsync`（經 `/media/client-upload` 上傳並以 `FileSegment` 送出 `message.send`），支援 Office/PDF/ZIP/文字 MIME 推斷、非 ASCII 檔名安全 fallback header（`file.<ext>`）與未知二進位 `.bin` fallback（避免誤判成 `.jpg`）。
  - [x] `ChatSessionStore.UploadFileAsync` 比照 `SendMessageAsync` 處理去重、`MessageId`/`Segments` 回填與 `MessageUpdated` 事件；`ChatRoomViewModel.SendFileAsync` 上浮失敗錯誤訊息。
  - [x] 同步更新 UWP 與 Android 版本號至 `1.0.36`；`Anna.Core.Tests` **127/127** 全數通過。
- [x] **剪貼簿圖片轉 PNG（v1.0.35）**：UWP `InputBox_Paste` 使用 `BitmapEncoder.PngEncoderId` 將剪貼簿點陣圖重新編碼為 PNG，修復 Teams 拒收 BMP 內嵌圖片的問題。
- [x] **Teams 會議重複聊天室修復（v1.0.34）**：`AnnaHubBackend.InferConversationType` 將 `@thread.v2`、`@thread.tacv2` 與 `:19:meeting_` 正確歸類為 `Group`。

## 已完成里程碑 (v1.0.32–v1.0.33 — 2026-12-24)

- [x] **跨執行緒閃退修復（v1.0.33）**：`ChatSessionStore` 新增 `MessageUpdated` 事件取代 7 處背景／鎖內 `NotifyUiRefreshed()` 呼叫，由 `ChatRoomViewModel` 透過 `_dispatcher.Post(...)` 派回 UI 執行緒，修復 UWP 傳送 Teams 訊息的 `0xc000027b` 閃退。
- [x] **Teams／WhatsApp 頭像與載入速度優化（v1.0.33）**：
  - [x] 解除 Hub 模式下硬清空 Teams 頭像的舊邏輯（保留給舊 TeamsBridge 模式）。
  - [x] `GetMessagesSnapshot`、`UpsertMessageLocked` 與 `OnBackendMessageUpdated` 對缺少 `SenderAvatarUrl` 的 1:1 訊息自動補齊 `conv.AvatarUrl`。
  - [x] UWP `AvatarImageConverter` 併發上限提升至 `8`、記憶體快取上限提升至 `400`，並新增 `LocalCacheFolder\avatar_cache` 磁碟快取。
- [x] **STUN 重定向路徑保留與就地更新（v1.0.32）**：
  - [x] `RedirectResolver` 在 301/307 跳轉遺失路徑時自動保留原始 `/ws` 路徑。
  - [x] UWP 新增 `Ctrl+V`／貼上剪貼簿圖片發送預覽對話框。
  - [x] `AnnaHubBackend` 處理 `message.updated` 事件就地更新且不增加未讀數。

## 已完成里程碑 (v1.0.29–v1.0.31 — 2026-12-23)

- [x] **跨端 `/media/` 併發限流與失敗重試（v1.0.31）**：
  - [x] UWP `AvatarImageConverter`：`/media/` 頭像改用共享 `HttpClient` + `SemaphoreSlim(4, 4)` 併發限流、失敗自動重試一次（`800ms` 後）、60 秒失敗冷卻與記憶體位元組快取，解決經 Cloudflare / Lucky 反代觸發 `522` / `520` 掉頭像的問題。
  - [x] Android `LowMemImageLoader`：保留既有 `SemaphoreSlim(4, 4)`，補齊單次自動重試與 60 秒失敗冷卻。
- [x] **群組平台篩選修復（v1.0.30）**：`GroupsViewModel` 新增 `SelectedPlatformFilter` 並連動 `MainViewModel.SelectPlatformFilter`（UWP 與 Android 同步生效）；UWP `MainShellPage.xaml` `Groups` 分頁補齊與 `Chats` 相同的平台篩選按鈕列。
- [x] **多圖／混合訊息與行動端防閃退（v1.0.29）**：
  - [x] UWP `ChatRoomView.xaml.cs` `SyncExtraBubbleImages`：支援顯示多圖訊息中第 2 張以上的額外圖片並可點擊開啟大圖燈箱。
  - [x] Android 翻蓋機：移除搶奪 D-Pad 點擊焦點的 `AutoLinkMask` / `LinksClickable`，於訊息動作選單整合 `LinkTextParser.Parse` 的連結開啟項目。
  - [x] UWP 與 Android 表情／收藏表情點擊送出加上 `try/catch` 防護，避免 TG/WhatsApp 不支援時閃退。
- [x] **文件**：對齊 [tools/teams-bridge/README.md](tools/teams-bridge/README.md) 與實機 Power Automate Flow 參數並連結 `AnnaHub` 指南。

## 已完成里程碑 (v1.0.24–v1.0.28)

- [x] **Telegram / WhatsApp 列表與發言者頭像修復（v1.0.28）**：`ChatSessionStore.RefreshRecentConversationsAsync` 與 `RefreshDirectoryAsync` 補齊 `AvatarUrl`（透過 `ResolveAvatarUrlLocked`）與 `PlatformCode` 回填，解決 TG／WA 聊天列表缺頭像問題。
- [x] **WP10M 殺後台保留設定（v1.0.27）**：`UwpJsonStorage` 對 `servers.json`／`preferences.json` 加入 `ApplicationData.Current.LocalSettings` 雙寫鏡像與 ACL 鎖死覆寫備援，徹底解決殺後台重開變空白登入頁。
- [x] **Telegram 媒體重試回源路由（v1.0.26）**：`AnnaHubBackend.ResolveMediaUrlAsync` 補上 `tg:` → `HubPlatforms.Telegram` 路由（搭配 AnnaHub `v0.3.0` 統一 540p 影片／1024px 圖片／永久頭像／`FetchMessageAsync`）。
- [x] **Telegram 頻道分類與徽章（v1.0.25）**：`InferConversationType` 補上 `:channel:` 歸類為 `ConversationType.Group`（修復 raw ID 標題與靜音失效）；`ExtractPlatformCode` 補上 `"telegram"` 徽章。
- [x] **切換對話載入競態與返回鍵修復（v1.0.24）**：`ChatRoomViewModel` 新增 `_historyLoadGeneration` 世代防護防止切換慢對話卡在 `Loading...`；`MainShellPage` 清空 `Frame.BackStack` 防止 WP 返回空白登入頁。
- [x] **單元測試**：`Anna.Core.Tests` **127/127** 全數通過。

## 已完成里程碑 (v1.0.23)

- [x] **AnnaHub 圖片／語音發送修復與 `JValue` 防護**：
  - [x] `AnnaHubBackend` 自動將 `ImageSegment` / `AudioSegment` 的 `Base64Data` 上傳至 `POST /media/client-upload`（保留本地預覽、45s 逾時、禁用自動重定向防權杖外洩、驗證回傳字串型別）。
  - [x] 修復 `JValue` 型別假設並將防護擴展至 incoming events；`ChatSessionStore.SendMessageAsync` 上傳或發送拋錯時正確將樂觀氣泡轉為 `Failed` 並刷新 UI。
  - [x] 同步 `AnnaHubContracts.cs`（與 Hub 契約檔零差異），新增 **Telegram** 徽章（`TG` / `#26A5E4` / `Telegram`）。
- [x] **Android 翻蓋機（SH-02L）語音錄製、圖片／拍照發送與 D-Pad 順手度升級**：
  - [x] 零依賴 `CameraFileProvider`、動態權限請求（`RECORD_AUDIO` / `CAMERA`）、`MediaRecorder` M4A/AAC 錄音發送（無語音轉文字）與安全釋放（`Stop()` 失敗防上傳損毀檔）。
  - [x] `ImageSendHelper` 單次矩陣 EXIF 旋轉與縮放、OOM 降採樣/`Rgb565` 回退與低記憶體預覽確認。
  - [x] 底列拆分為獨立 `[☺]`（表情／收藏表情）與 `[+]`（錄音／選圖／拍照）；收藏表情 `更多...` 移至網格最尾端並同步更新 `NotifyDataSetChanged()`、複用前清空舊圖防閃爍。
  - [x] 進聊天室預設聚焦輸入框；點完 `Older` 自動把焦點移進訊息列表並在 `_savedFirstPos == 0` 時跳至新載入批次尾端。
- [x] **單元測試**：`Anna.Core.Tests` **125/125**（含 `[Fact]` 與 `[Theory]`）全數通過。

## 已完成里程碑 (v1.0.18–v1.0.19)

- [x] **AnnaHub 多 IM 聚合閘道正式接入**：
  - [x] 單一 WebSocket 同時聚合 **QQ**、**Microsoft Teams** 與 **WhatsApp**（詳見獨立專案 [AnnaHub](https://github.com/k237618899/AnnaHub) 與 [設計規格書](docs/superpowers/specs/2026-12-18-annahub-multi-im-design.md)）。
  - [x] 統一收件箱與動態平台篩選列（`All | QQ | Teams | WhatsApp | LINE`），並將篩選狀態持久化於 `ChatSessionStore`，從聊天室返回不再重置回 `All`。
  - [x] 修正 WhatsApp `@g.us` 群組識別、提高 Hub 初始最近會話載入上限至 200 筆、修正 Teams 發送 QQ 表情後因格式差異造成重複氣泡的問題。
- [x] Hub 模式自動隱藏重複的 Teams Bridge 與獨立轉碼代理設定，並自動將媒體轉碼路由至 AnnaHub `/media/proxy`（支援本機 `/media/` 防套娃代理）。
- [x] Hub 媒體 URL 認證：所有同源 Hub `/media/`（含 `/media/proxy/` 外層）URL 會附帶 Hub 用戶 `access_token`，同時保留伺服器簽發的每檔 HMAC `token=`；第三方主機 URL 不附加 `access_token`。
- [x] **WhatsApp 舊歷史媒體與重試回饋（2026-12-21）**：Hub `media.resolve`／`file.resolve` 按需解析、歷史補拉 `complete/retryable/error` 狀態呈現、失敗可重試提示，以及 Avatar／媒體 URL 帶齊認證。舊歷史記憶體索引重啟後首次仍需重新同步。
- [x] **x64 Release（.NET Native）修復**：`Default.rd.xml` 保留 `Newtonsoft.Json` 反射中繼資料，桌面 Release 不再在初始化 `JsonSerializerSettings` 時拋 `FieldAccessException` 而只能離線。
- [x] **WP10M 影片轉碼播放與 `rkey` 自動刷新**：移除會導致一般 MP4 卡住的 `RealTimePlayback="True"`、補齊 `MediaOpened`/`CurrentStateChanged` 狀態提示、新增 `RefreshVideoUrlAsync` 並於播放失敗時自動重取 `rkey` 重試。
- [x] **Android 翻蓋機巢狀轉發與多媒體瀏覽升級**：`MessageAdapter` 支援顯示多張圖片縮圖（最多 6 張）與影音／檔案／嵌套轉發資訊卡片；轉發視窗改走遞迴解析並即時刷新標題，動作選單完整列出所有媒體項目。
- [x] **核心協定與架構分離**：建立純 `Anna.Core`（`netstandard1.4` + `net10.0`），統一 OneBot v11 WS 與 Milky 抽象介面。
- [x] **STUN 301/307 壓平埠號與自動降級重連**：支援家用 STUN 動態換埠重定向解析，對重定向至明文埠之 `https://` / `wss://` 自動回退 `ws://`；Teams Bridge 亦完整共用此重連與解析流程。
- [x] **低記憶體最佳化與目錄保護**：UWP 圖片解碼寬度限制 (`DecodePixelWidth`)、快取容量上限、圖片點擊重試＋除錯彈窗，以及後端異常空清單 (`retcode=1200`) 時保留本地目錄快取。
- [x] **多媒體完整支援**：
  - [x] 多層巢狀轉發 (`Forward`) 預覽與圖片載入。
  - [x] 語音訊息播放（含本地 `Base64Data`／`ftyp` M4A 與後端 `get_msg` 自動補齊）。
  - [x] 自發圖片本地即時預覽與後端 URL 自動水合（消除發圖瞬間「載入失敗」提示）。
  - [x] 拍照直接發送、檔案上傳與群檔案多媒體直開。
- [x] **表情系統**：
  - [x] 336 組 QQ 系統表情 PNG 顯示與「QQ 表情」／「收藏表情」雙分頁選單。
- [x] **通知與背景保活**：
  - [x] 群組／私聊單獨靜音與「預設靜音所有群組」開關。
  - [x] 背景通知雙模式切換開關（模式 A：`ExtendedExecutionSession` 即時保活 / 模式 B：`TimeTrigger` 每 15 分鐘定時輪詢）。
- [x] **FFmpeg 雲端媒體代理**：Docker Compose / systemd 常駐腳本與限流環境變數支援。
- [x] **Microsoft Teams 雙開橋接與 UI 完善**：`tools/teams-bridge`（支援 OneDrive UTF-8 BOM 解析、`rclone` 非阻塞逾時保護、圖片/Emoji 解析與自身回流自動識別）+ 端側 `MS-Teams` 專屬分頁（未連線自動隱藏、增量更新無閃爍、首字母圓形頭像、保存即時回饋與氣泡去重）。
- [x] **多帳號快取隔離**：依登入帳號 `UserId` 隔離本地聊天／聯絡人快取目錄，切換帳號或後端不再殘留舊帳號資料。

---

## 待辦與後續計畫

### 近期實機驗證與文件
- [x] 在 **Android 實體翻蓋機**（Sharp AQUOS Keitai 3 / SH-02L）安裝 `com.annanext.flip-Signed.apk`，完成直向鎖定、D-Pad 與 `dp` 介面適配並補充去識別化截圖至 README。
- [ ] 在 Lumia 950 XL (`v1.0.18.0`) 上實測 A / B 兩種背景通知模式的實際續航與斷線自動恢復表現。

### 功能改進（計畫中）
- [ ] **背景即時推送進階版（模式 C）**：研究將底層 WebSocket 改寫至 UWP `StreamSocket` + `ControlChannelTrigger`，嘗試在不依賴商店 WNS 的前提下於 WP10M 實現低耗電即時推送。
- [ ] **Android 翻蓋機增強**：
  - [x] 聊天室內新增快速發送「QQ 系統表情」與「收藏表情」選單（適配純實體方向鍵）。
  - [x] 表情面板載入加速：為 336 組 QQ 系統表情與收藏表情加入本機磁碟 LRU 快取（32MB 上限＋併發提升至 4），消除每次打開表情選單的網路延遲。
  - [x] 轉發訊息支援嵌套與多媒體瀏覽：將 `ChatRoomActivity` 純文字 `AlertDialog` 改為複用 `MessageAdapter` 的可互動 `ListView` 彈窗，支援點擊圖片/語音/影片及遞迴打開多層 `Forward`。
  - [x] 聊天室內新增「語音錄製」選單（適配純實體方向鍵，M4A/AAC）。
  - [x] 聊天室內新增「選擇圖片」與「拍照發送」（零依賴 `CameraFileProvider` + EXIF 旋轉縮放壓縮 + OOM 回退）。
  - [ ] 將 `MessageAdapter` 滾動預載與本地圖檔快取進一步壓縮以適配 512MB~1GB 舊款按鍵機。
- [ ] **AnnaHub 多 IM 聚合閘道計畫**（詳見 [設計規格書](docs/superpowers/specs/2026-12-18-annahub-multi-im-design.md)）：
  - [x] Phase 1：新建 `AnnaHub` C# 服務（PostgreSQL 19 + `Npgsql` + Web 後台含 Passkey + 內建 QQ/Teams）與 `AnnaMessagerNext` Scheme A 統一收件箱 UI。
  - [ ] Phase 2：Rust `Line-rs` Sidecar 適配器。
  - [x] Phase 3：Go `whatsmeow` (WhatsApp) Sidecar 適配器（含 QR 掃碼、E2EE 媒體轉存、聯絡人去重與 `ON_DEMAND` 歷史補拉）。
- [ ] **訊息搜尋與多帳號切換**：支援本地快取訊息關鍵字搜尋與登入頁快速切換多組伺服器設定檔。
- [ ] **GitHub Actions CI**：新增自動建置 `Anna.Core.Tests` 與 `Anna.Android` Release APK 的 Workflow。
- [ ] **本機 x64 套件續作**：本次以相同簽章與新權杖部署到日常 Windows x64 環境；下一版可補上正式安裝器／受控簽章信任流程，以及 `Offline` 標題與綠點 `Connected` 副標並存時的視覺一致性。
- [x] **x64 圖片傳送 JSON 例外**：已在 `v1.0.20`–`v1.0.23` 透過 `/media/client-upload` 與 `JObject` 型別防護修復並補回歸測試。

### 跨平台與經典裝置擴展路線圖（規劃中）
- [ ] **Phase 0：基礎整備**：確認 `Anna.Core` 跨平台抽象完整，配合 `AnnaHub` 彈性部署方案（支援**公網 VPS 直接部署** 80/443 自動 TLS，以及內網 / IPv6 + STUN 直連 DNS-01 `wss://`）。
- [ ] **Phase 1：Web 雙軌客戶端（託管於 `AnnaHub`）**：
  - [x] **`/web/` 現代 PWA 版**：已完成響應式雙欄／行動版 UI、AnnaHub 與 OneBot 11 直連雙協定、keyed DOM 防閃爍、可拖曳列表欄寬、好友分組與 iOS standalone 適配（後續再補 Web Push 推播）。
  - [ ] **`/lite/` 極輕量 ES5 版**：零框架純 ES5（約 20–40 KB），支援 **iPhone 4s / iPod touch 5（iOS 9.3.5/9.3.6）**、老 iPad、舊 Android 與 **Sony Ericsson Xperia Play（Android 2.3.4 / 4.x）**（搭配 HTTP 長輪詢 Fallback 解決 Android 2.3 無標準 WS / TLS 1.2 限制），直接複用 540p H.264 Baseline MP4 與 1024px JPEG。
  - [ ] `/web/` 自動偵測老瀏覽器（缺 `fetch`/`Promise`/ES6）並導向 `/lite/`。
- [ ] **Phase 2：Linux 桌面端（`Anna.Desktop` / Avalonia UI）**：100% 複用 `Anna.Core`（.NET 10），實作 `DesktopJsonStorage`（`~/.config/AnnaMessager/`）、DBus `notify-send` 通知、`xdg-open` 與 AppImage 打包。
- [ ] **Phase 3：macOS 桌面端與自動化 CI**：與 Linux 共用 `Anna.Desktop`（Avalonia UI），透過 GitHub Actions `ubuntu-latest` / `macos-latest` 自動建置 Linux AppImage 與 macOS `.app` / `.dmg`。
- [ ] **Phase 4（可選彩蛋）：經典 / 現代原生延伸**：
  - [ ] **Xperia Play（R800i，Android 2.3.4 / API 10）純 Java 超輕量 APK**（無 .NET / 無 AndroidX，100–300 KB），綁定實體滑蓋 `D-Pad`、`×`/`○` 與 `L`/`R` 鍵切換聊天室。
  - [ ] 視 PWA 體驗評估是否啟動 `Avalonia iOS`（僅面向 iOS 15+；iOS 9–14 持續由 `/lite/` 覆蓋）。
