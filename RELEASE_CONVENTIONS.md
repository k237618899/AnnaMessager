# Release 產物與發布約束規範

每次發布新的 `AnnaMessagerNext` GitHub Release 時，必須嚴格遵守以下規範。

## 1. 版本號同步
- Git Tag 使用 `vX.Y.Z` 格式（例如 `v1.0.18`）。
- 建置前必須先同步各平台內部版本號，禁止 Tag 與套件內部版本不一致：
  - **UWP** (`src/Anna.UWP/Package.appxmanifest`): `Identity/@Version` = `X.Y.Z.0`
  - **Android** (`src/Anna.Android/Anna.Android.csproj`): `ApplicationDisplayVersion` = `X.Y.Z`、`ApplicationVersion` = 遞增整數

## 2. 產物命名規範
禁止直接上傳建置輸出的原始檔名（例如 `com.annanext.flip-Signed.apk`、`Anna.UWP_1.0.18.0_x64.appx`）。所有上傳至 GitHub Release 的檔案必須重新命名為：

| 平台 | 檔名格式 | 範例 |
| :--- | :--- | :--- |
| Android (SH-02L / 翻蓋機) | `AnnaMessagerNext-Android-vX.Y.Z.apk` | `AnnaMessagerNext-Android-v1.0.18.apk` |
| Windows 10 Mobile (ARM) | `AnnaMessagerNext-WP10M-ARM-vX.Y.Z.appx` | `AnnaMessagerNext-WP10M-ARM-v1.0.18.appx` |
| Windows 10/11 Desktop (x64) | `AnnaMessagerNext-Win10-x64-vX.Y.Z.appx` | `AnnaMessagerNext-Win10-x64-v1.0.18.appx` |
| Windows 10/11 Desktop (x86) | `AnnaMessagerNext-Win10-x86-vX.Y.Z.appx` | `AnnaMessagerNext-Win10-x86-v1.0.18.appx` |
| UWP 自簽憑證（共用） | `AnnaMessagerNext-vX.Y.Z.cer` | `AnnaMessagerNext-v1.0.18.cer` |

## 3. 簽章與憑證
- 所有 UWP 套件（ARM / x64 / x86）必須使用同一張簽章憑證簽署。
- Release 必須同時附上 `.cer` 公鑰憑證，並在說明中附上 Windows 側載信任憑證的步驟。
- **x64 Release 必須用 .NET Native 成品驗收**：確認 `Default.rd.xml` 保留 `Newtonsoft.Json`，實際啟動後能讀寫 `servers.json`／`preferences.json`、登入並產生帳號快取；不可只用 Debug 或離線畫面判定通過。
- 部署時使用 `C:\Users\Lacrimosa\.anna-hub\remote-annahub.env` 的 `ANNAHUB_CLIENT_TOKEN` 配置各端，或在使用者監督下由 UI 輸入。權杖、Teams token 與密碼不得寫入提交、Release Notes、log 或截圖。
- 同版重建的 WP 套件不能直接以 WinAppDeploy `update` 覆蓋不同內容；發布修復請遞增版次（目前 x64 修復版為 `v1.0.19`）。

## 4. Release Notes 發布方式
- **禁止** 在 PowerShell 中直接透過 inline `--notes @" ... "@` 傳遞多行說明（容易被 shell 截斷為 `@`）。
- 必須先將 Release Notes 寫入獨立的 UTF-8 `.md` 檔案，再使用：
  ```powershell
  gh release create vX.Y.Z ... --notes-file path/to/release-notes.md
  ```
- 發布後必須立刻執行 `gh release view vX.Y.Z --json body,assets` 驗證：
  1. `body` 非空且內容完整。
  2. 所有預期產物皆已上傳且檔名完全符合上表。
