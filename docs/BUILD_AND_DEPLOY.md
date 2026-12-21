# 建置與部署指南

## 環境需求

| 平台 | 需求工具 |
| :--- | :--- |
| **Anna.Core / Tests / Android** | [.NET 10 SDK](https://dotnet.microsoft.com/)（含 `android` workload：`dotnet workload install android`） |
| **Anna.UWP (Win10 / WP10M)** | Visual Studio 2017 (`MSBuild 15.0`) + Windows 10 SDK `10.0.15063.0` + Windows Kits `10.0.15063.0` (`signtool.exe` / `WinAppDeployCmd.exe`) |
| **媒體轉碼代理 (可選)** | Docker / Docker Compose 或 Ubuntu + Python 3 + `ffmpeg` |

---

## 1. 執行 Core 單元測試

```powershell
dotnet test tests\Anna.Core.Tests\Anna.Core.Tests.csproj -c Release
```

## 2. 建置 Android APK（適用 Android 5.0+ 翻蓋／按鍵機）

```powershell
dotnet build src\Anna.Android\Anna.Android.csproj -c Release
```

建置完成後 APK 位於 `src\Anna.Android\bin\Release\net10.0-android\com.annanext.flip-Signed.apk`，可直接以 `adb install -r` 安裝至手機。

> **提醒**：請勿同時執行 `dotnet test` 與 `dotnet build src\Anna.Android`，避免 `Anna.Core.dll` 檔案鎖定衝突。

> **Windows 舊專案 ACL 殘留**：若 `obj\Release` 繼承沙盒 ACL 造成 `MSB3021`／`MSB3027`，不要修改系統 ACL；改用乾淨的長路徑產物目錄（例如 `-p:ArtifactsPath=C:\Users\Lacrimosa\AppData\Local\Temp\anna-release-artifacts`）並確保 `$env:TEMP` 不展開成 8.3 短名，避免 AOT 檔名不匹配。正式發布仍以 `ApplicationVersion` 遞增、同簽章 `adb install -r` 更新，保留裝置資料與伺服器設定。

---

## 3. 建置與自簽 UWP 套件（Win10/11 與 Windows 10 Mobile ARM）

為避免開發者私鑰外洩，本倉庫預設將 `AppxPackageSigningEnabled` 設為 `false`。建置後可使用本機自簽憑證（需與 `Package.appxmanifest` 內的 `Publisher` 一致，或自行修改 `Publisher` 與憑證）進行簽署：

```powershell
$msbuild = "C:\Program Files (x86)\Microsoft Visual Studio\2017\Professional\MSBuild\15.0\Bin\MSBuild.exe"

# x64 桌面版
& $msbuild "src\Anna.UWP\Anna.UWP.csproj" /p:Configuration=Debug /p:Platform=x64 /p:AppxPackageSigningEnabled=false /m /nologo /v:m

# ARM Windows 10 Mobile 版 (.NET Native)
& $msbuild "src\Anna.UWP\Anna.UWP.csproj" /p:Configuration=Release /p:Platform=ARM /p:AppxPackageSigningEnabled=false /m /nologo /v:m

# x64 Windows 10/11 Release (.NET Native，需先 Restore)
& $msbuild "src\Anna.UWP\Anna.UWP.csproj" /t:Restore /p:Configuration=Release /p:Platform=x64
& $msbuild "src\Anna.UWP\Anna.UWP.csproj" /p:Configuration=Release /p:Platform=x64 /p:AppxPackageSigningEnabled=false /m /nologo /v:m
```

### x64 Release 必要設定

`src\Anna.UWP\Properties\Default.rd.xml` 必須包含 `<Assembly Name="Newtonsoft.Json" Dynamic="Required All" />`。缺少時 Debug 可能正常，但 Release 的 .NET Native 會裁剪 Json.NET 反射中繼資料，啟動／同步時以 `FieldAccessException` 失敗，設定讀取被吞成預設值，看起來像登入頁空白或只能離線。驗收請看 `bin\x64\Release\ilc\Anna.UWP.exe` 是否實際登入、產生 `LocalState\AnnaCache\Accounts\` 快取；`ilc` 目錄通常已包含 assets，若用 early Debug 鬆散部署缺少 `Assets` 才會造成 `Frame.Navigate` 的 `TypeLoadException`。

設定檔位置為 `%LOCALAPPDATA%\Packages\AnnaNext.UWP_k517y4zwyp6q2\LocalState\AnnaCache\`；`servers.json` 必須是 JSON 陣列（PowerShell 5.1 對陣列使用 `ConvertTo-Json -InputObject` 會包成 `value/Count`，應用無法讀取）。`AccessToken` 填入 Hub 的 `ANNAHUB_CLIENT_TOKEN`，`AutoLogin` 設 true；不要提交或截圖含權杖的檔案。

### 簽署並部署至 USB 連線的 Windows 10 Mobile 手機

```powershell
$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -like "*Jacob Hsu*" } | Select-Object -First 1
$signtool = "C:\Program Files (x86)\Windows Kits\10\Bin\10.0.15063.0\x86\signtool.exe"
$armDir = "src\Anna.UWP\AppPackages\Anna.UWP_1.0.19.0_ARM_Test"
$armAppx = "$armDir\Anna.UWP_1.0.19.0_ARM.appx"

& $signtool sign /fd SHA256 /sha1 $cert.Thumbprint $armAppx

$deps = Get-ChildItem "$armDir\Dependencies\ARM\*.appx" | ForEach-Object { $_.FullName }
& "C:\Program Files (x86)\Windows Kits\10\Bin\10.0.15063.0\x86\WinAppDeployCmd.exe" update -file $armAppx -ip 127.0.0.1 -dependency $deps
```

首次安裝若裝置尚未安裝簽署用的開發憑證，需先將公開 `.cer` 匯入手機受信任的根憑證授權單位。

## 3.1 本機 x64 與 Windows Phone 發布注意事項

- 使用 `signtool.exe sign /fd SHA256 /sha1 <憑證指紋> <appx>` 簽署 ARM 與 x64 成品；Release 交付附上同一憑證的公鑰 `.cer`。
- Windows Phone 更新用 `WinAppDeployCmd.exe update -file <appx> -ip 127.0.0.1 -dependency <ARM Framework/Runtime appx>`，版次必須高於已安裝版本（`v1.0.18`→`v1.0.19`）；同版不同內容會 `0x80073cfb`，而 WDP 卸載後重裝會清掉 App 的 `LocalState\AnnaCache` 設定。
- 本機可註冊受控 loose Release 目錄：`Add-AppxPackage -Register -Path <...\ilc\AppxManifest.xml>`，不要加 `-DisableDevelopmentMode`。註冊後從 `shell:AppsFolder\AnnaNext.UWP_k517y4zwyp6q2!App` 啟動。
- 測試時曾出現 WDP 上傳的設定檔 ACL 不允許 App 讀取（`UnauthorizedAccess_IODenied_Path`）；WDP 上傳 HTTP 500 也不代表沒寫入，應在下載驗證前停止 App，勿把 WDP 可讀等同 App 可讀。
- x64 的標題／連線狀態在部分尺寸可能同時顯示 Offline 與 Connected，屬既知 UI 不一致；連線是否成功以 Hub 長連線、帳號快取更新與實際訊息為準，不要只看標籤。

---

## 4. 伺服器端 FFmpeg 轉碼代理部署

參閱 [tools/media-proxy/README.md](../tools/media-proxy/README.md)，建議於 OCI Ubuntu 伺服器上透過 Docker Compose 或 `systemd` 常駐執行。
