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

---

## 3. 建置與自簽 UWP 套件（Win10/11 與 Windows 10 Mobile ARM）

為避免開發者私鑰外洩，本倉庫預設將 `AppxPackageSigningEnabled` 設為 `false`。建置後可使用本機自簽憑證（需與 `Package.appxmanifest` 內的 `Publisher` 一致，或自行修改 `Publisher` 與憑證）進行簽署：

```powershell
$msbuild = "C:\Program Files (x86)\Microsoft Visual Studio\2017\Professional\MSBuild\15.0\Bin\MSBuild.exe"

# x64 桌面版
& $msbuild "src\Anna.UWP\Anna.UWP.csproj" /p:Configuration=Debug /p:Platform=x64 /p:AppxPackageSigningEnabled=false /m /nologo /v:m

# ARM Windows 10 Mobile 版 (.NET Native)
& $msbuild "src\Anna.UWP\Anna.UWP.csproj" /p:Configuration=Release /p:Platform=ARM /p:AppxPackageSigningEnabled=false /m /nologo /v:m
```

### 簽署並部署至 USB 連線的 Windows 10 Mobile 手機

```powershell
$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -like "*Jacob Hsu*" } | Select-Object -First 1
$signtool = "C:\Program Files (x86)\Windows Kits\10\Bin\10.0.15063.0\x86\signtool.exe"
$armDir = "src\Anna.UWP\AppPackages\Anna.UWP_1.0.13.0_ARM_Test"
$armAppx = "$armDir\Anna.UWP_1.0.13.0_ARM.appx"

& $signtool sign /fd SHA256 /sha1 $cert.Thumbprint $armAppx

$deps = Get-ChildItem "$armDir\Dependencies\ARM\*.appx" | ForEach-Object { $_.FullName }
& "C:\Program Files (x86)\Windows Kits\10\Bin\10.0.15063.0\x86\WinAppDeployCmd.exe" update -file $armAppx -ip 127.0.0.1 -dependency $deps
```

首次安裝若裝置尚未安裝簽署用的開發憑證，需先將公開 `.cer` 匯入手機受信任的根憑證授權單位。

---

## 4. 伺服器端 FFmpeg 轉碼代理部署

參閱 [tools/media-proxy/README.md](../tools/media-proxy/README.md)，建議於 OCI Ubuntu 伺服器上透過 Docker Compose 或 `systemd` 常駐執行。
