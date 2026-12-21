# 2026-12-21 改進說明：媒體安全、WhatsApp 歷史與可用性發布

本文件記錄 `AnnaHub`（`3db98cb` 起）與 `AnnaMessagerNext`（`107f85c` 起）這一輪改動，以及 `v1.0.19` 發布所修的桌面 Release 阻礙。內容只說明機制與驗證方式，不包含任何密碼、權杖或個人設定。

## 1. 為什麼改

- 原本 AnnaHub 的 `/media/*` 長期可匿名下載，WhatsApp sidecar 上傳端點也未強制驗證；反向代理或 STUN 公開埠一旦暴露，媒體即可能被未授權讀取。
- WhatsApp 頭像、舊歷史媒體原本只存在配對裝置端；舊圖片在初次同步後點開可能永久缺失，歷史補拉也沒有區分「完成」「可重試」「永久失敗」。
- wa-adapter 的 Dockerfile 只複製少數 Go 檔，新增頭像／按需歷史程式後會建置失敗或映像缺功能。
- Windows x64 Release 的 .NET Native 會裁剪 `Newtonsoft.Json` 反射中繼資料，造成 `JsonSerializerSettings` 靜態初始化 `FieldAccessException`；設定讀取被 catch 成預設值，連線錯誤也像莫名離線。這不是設定檔或帳號錯。

## 2. 媒體存取安全

1. **用途分離**：`ANNAHUB_CLIENT_TOKEN` 供桌面／Android／WP 連 `/ws` 與 `/media`；`ANNAHUB_ADAPTER_TOKEN` 供 sidecar 連 `/internal/adapter` 與 `/media/upload`；`ANNAHUB_MEDIA_SECRET` 是簽章金鑰。三者由環境注入，不進 repo。
2. **fail-closed**：權杖未配置或空值時，需要驗證的端點回 `503`，不會因兩邊都是空字串而通過。`/ws` 為相容舊部署，未配置時放行；一旦配置就必須帶權杖。
3. **可用的傳輸方式**：`/ws` 接受 `Authorization: Bearer …` 或 `access_token` 查詢參數，查詢參數優先萃取，避免被其他 Authorization 值遮蔽；sidecar 使用 `X-Adapter-Token`。UWP 的 `MessageWebSocket` 若 Authorization header 在舊 Windows Phone runtime 未可靠送出，可由查詢傳遞（正式部署目前用 Bearer 並已由 Android 及 WP 診斷版實證可通）。
4. **簽章 URL 與持久金鑰**：媒體 URL 有每檔 HMAC `token=`；未明示 secret 時首次啟動在 `media-cache` volume 產生隨機 `.media-signing-key`，重建容器不會讓所有 URL 失效。多實例需共享 secret。
5. **不洩漏權杖到第三方**：客戶端只對同源 Hub `/media/`（含 proxy 外層）附加 `access_token`，第三方 URL 不附加；若 URL 已有伺服器簽發的 `token=` 則保留。

部署時在 `AnnaHub/.env`（已被 `.gitignore` 排除）設定三把獨立高熵值，`docker compose --profile whatsapp up -d --build` 會同時注入 Hub 與 wa-adapter。建議不直接修改已受版本控制的 `docker-compose.override.yml`；該檔保留本機密碼／GPU 設定。

## 3. WhatsApp 頭像與歷史補拉

- **頭像**：contacts/groups 頭像可轉存 Hub 媒體快取並透過代理端點取得；更新頭像不重複上傳相同檔案。
- **初次以外的舊歷史**：`whatsmeow` 的 `ON_DEMAND` 補拉搭配 `media.resolve`／`file.resolve`，點開舊媒體時由 sidecar 解密、上傳 Hub、再以簽名 URL 回傳。近期解密索引在記憶體 LRU，重啟後第一次可能需再同步。
- **狀態機**：歷史結果區分 `complete`、`retryable`、`error`；客戶端顯示可重試錯誤而非靜默空白。協議 DTO 在 `AnnaHub.Contracts` 與客戶端保持同步。
- **映像可重現**：wa-adapter Dockerfile 改為複製 `go.mod`、`go.sum` 及所有 `*.go`，不再只覆蓋舊的兩支檔案。

## 4. AnnaMessagerNext 端改善

- 使用 AnnaHub pattern 的現有 hub history API 呈現補拉狀態，處理 `retryable` 重試，WhatsApp 頭像／媒體 URL 路徑補齊認證。
- 保留既有統一收件箱、多媒體、通知、低記憶體快取設計；核心測試 `Anna.Core.Tests` 以 Release 驗證。
- **桌面 Release 修復**：`src/Anna.UWP/Properties/Default.rd.xml` 加入 `Newtonsoft.Json Dynamic="Required All"`。先前隔離 x64 Debug 能起基本 UI，但 Release 在初始化 Json 時異常；此屬正式發布阻礙，不是測試資料問題。修復後 Release 能讀取 `servers.json`、自動登入、取得帳號目錄並寫入 QQ 快取。
- `v1.0.19` 同步 Android versionCode 19／versionName 1.0.19、UWP package/assembly 1.0.19.0、Core 1.0.19。Android 用同簽章 `adb install -r`、WP 用 `WinAppDeployCmd update` 保留原有設定。

## 5. 文件與流程

- 更新 AnnaHub `README.md`／`TODO.md`：環境變數語意改為現行的 fail-closed／`/ws` 條件強制，WhatsApp 進階項目標記完成與剩餘限制。
- 更新 AnnaMessagerNext `README.md`／`TODO.md`／`RELEASE_CONVENTIONS.md`／`docs/BUILD_AND_DEPLOY.md`：加入 v1.0.19、Release 驗收、x64 中繼資料與 JSON 陣列陷阱、WP 版本更新注意事項。
- 部署流程改為：commit → push GitHub → 遠端 `git reset --hard origin/main`（保留 `.env`、`docker-compose.override.yml`、persistent volumes）→ `docker compose --profile whatsapp build annahub wa-adapter` → `up -d --no-build`。不再用離散 SFTP 覆蓋源碼。

## 6. 驗證與已知限制

### 已驗證
- AnnaHub xUnit Release：34 passed / 0 failed（乾淨 artifacts 目錄）；Go wa-adapter 的 `go test -race ./...`、`go vet ./...` 與 Docker build 已在建置階段通過。
- 遠端 compose：Hub health 200，WhatsApp sidecar 使用新映像重新認證並連上 Hub；`/internal/adapter` WebSocket 正常，媒體上傳帶 adapter token 成功。
- Android v1.0.18 官方套件使用新客戶端權杖可顯示 `Connected` 且 QQ 群組計數／訊息即時更新；v1.0.19 最終熱修補 APK 已用同簽章 `adb install -r` 升級並保留本地快取。在 Wi-Fi 取得位址後，原本顯示 `Offline` 的同一程序按 `Sync` 便轉為 `Connected`，群組計數與最新訊息續更新；最終畫面保存於 `deploy-artifacts/2026-12-21-v1.0.19/android-v1.0.19-connected.png`。Wi-Fi 省電休眠與弱訊仍會造成暫時離線，恢復後需留給應用幾秒重連或再按一次 `Sync`。
- Android v1.0.19 熱修補：實測發現舊連線失敗後按 `Sync` 只呼叫目錄刷新，離線時會因 `WebSocket is not connected.` 在主執行緒造成未處理例外而退出。現改由 Android Activity 的 `SyncFromUiAsync` 先呼叫既有的 `EnsureConnectedAfterResumeAsync` 再刷新，並捕捉仍離線時的例外、保留快取。熱修補 APK 已安裝於 SH-02L；在沒有預設網路的實機按 `Sync`，logcat 記錄 `Sync skipped while offline`、程序存活且快取畫面保留，沒有 `FATAL EXCEPTION`；Wi-Fi 恢復後對同一個離線程序按 `Sync`，即重連成功且訊息更新。此修補只改 Android UI；x64／WP 的 v1.0.19 套件早於此提交，之後重建才包含相同保護。
- Windows Phone：v1.0.18 的 ARM 診斷版在同一裝置確認設定可讀、WebSocket 可登入並顯示 Connected；它的 App 內 RenderTargetBitmap 截圖用於交叉驗證 UI，不是最終正式版替證。v1.0.19 已用 `WinAppDeployCmd update` 安裝；更新後裝置的無線介面一度沒有 IPv4，待 Wi-Fi 重新取得位址後，以 WDP 重新啟動正式版，Hub 在 2026-12-21 05:46:05Z 收到它的 HTTP 探測（400）後，下一個 WebSocket 請求已通過認證並持續開啟；裝置程序為 `Anna.UWP.exe`，無診斷碼的正式套件在線由伺服器日誌與介面位址證實。
- 本機 x64 Release（.NET Native）：實際啟動後成功讀取設定、登入並顯示 Connected，帳號目錄與 QQ 群組快取即時更新；免安裝鬆散註冊與正式 Release 是同一份編譯輸出。

### 尚未完成／注意
- Android SH-02L 與 Lumia 950 XL 都是老舊硬體；Wi-Fi 弱訊或休眠會造成短暫離線，尤其 Lumia 的 Wi-Fi reconnect 會影響首次登入時機。部署前確認兩機有可上網路徑，不要用 `ping` 單一指標推斷。
- Windows 10 Mobile 無公開 WDP 截圖端點；本輪曾用 App 自身渲染擷取，屬診斷版能力，正式版不附診斷碼。
- x64 的共享 UI 在部分寬度曾見「Offline」與綠點「Connected」並存；不影響實際連線／同步，但列後續視覺一致工作。
- x64 v1.0.19 在實際使用時，聊天畫面曾顯示「傳送圖片失敗: Cannot access child value on Newtonsoft.Json.Linq.JValue.」的錯誤提示。此輪已確認啟動、登入、目錄與文字訊息同步可用，但尚未定位或修復圖片傳送路徑的 JSON 型別假設，列為後續回歸優先項。
- 未建立 GitHub Release、未公開發布簽章憑證以外的秘密。專案維持自簽開發部署；使用者的權杖只存在於其本機 env 與各端私有設定。

## 7. 驗收檢查清單（未來回歸）

1. `dotnet test tests/AnnaHub.Tests/AnnaHub.Tests.csproj -c Release`：全部通過；側車 `go test -race ./...`、`go vet ./...`。
2.  `/health` 回 200；無權杖 `/ws` 或不帶權杖 `/media` 被拒；帶正確客戶端權杖可用；sidecar 上傳帶 adapter token。
3. Android `dumpsys package com.annanext.flip` 的 versionName／versionCode 與 APK 一致，UI Connected 且收到新訊息。
4. WP 套件版次遞增、App 登入後 Hub 有認證成功的 `/ws` 長連線，關閉 VPN 或重啟 App 可重連。
5. x64 Release 進程路徑在 `bin\x64\Release\ilc\Anna.UWP.exe`，`Accounts\` 有新的目錄與訊息 JSON；不要只依賴空畫面或標籤。
