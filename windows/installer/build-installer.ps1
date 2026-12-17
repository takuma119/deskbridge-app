# DeskBridge Windows インストーラーをビルドする。
# 前提: .NET 8 SDK、windows/native/datachannel.dll 配置済み（windows/README.md 参照）、
#       Inno Setup 6（なければ winget で導入を試み、失敗したら zip 配布にフォールバック）。
# 使い方: powershell -ExecutionPolicy Bypass -File windows\installer\build-installer.ps1
$ErrorActionPreference = "Stop"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..\..")
$version = "0.1.0"
$workDir = Join-Path $env:TEMP "deskbridge-installer"
$publishDir = Join-Path $workDir "publish"
$outputDir = Join-Path $repoRoot "dist"
New-Item -ItemType Directory -Force $publishDir, $outputDir | Out-Null

# 自己完結型 publish（.NET ランタイム同梱、x64）
dotnet publish (Join-Path $repoRoot "windows\DeskBridge.Client\DeskBridge.Client.csproj") `
  -c Release -r win-x64 --self-contained true `
  -p:PublishReadyToRun=true -p:DebugType=none -p:Version=$version `
  -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# datachannel.dll は csproj のコピー対象だが publish に含まれない場合に備えて明示配置
$dll = Join-Path $repoRoot "windows\native\datachannel.dll"
if (-not (Test-Path $dll)) { throw "datachannel.dll がありません: $dll" }
Copy-Item $dll $publishDir -Force
Copy-Item (Join-Path $repoRoot "LICENSE") (Join-Path $publishDir "LICENSE.txt") -Force
Copy-Item (Join-Path $PSScriptRoot "THIRD-PARTY-NOTICES.txt") $publishDir -Force

# Inno Setup を探す（なければ winget で導入を試みる）
$iscc = @(
  "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
  "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
  "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
  winget install --id JRSoftware.InnoSetup -e --silent `
    --accept-package-agreements --accept-source-agreements
  $iscc = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
  ) | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if ($iscc) {
  & $iscc "/DSourceDir=$publishDir" "/DOutputDir=$outputDir" `
    (Join-Path $PSScriptRoot "DeskBridge.iss")
  if ($LASTEXITCODE -ne 0) { throw "ISCC failed" }
} else {
  # フォールバック: zip + セットアップスクリプト
  Write-Warning "Inno Setup が使えないため zip 配布を作成します"
  $setupPs1 = @'
# DeskBridge セットアップ（zip 版）: %LocalAppData%\Programs\DeskBridge へ配置し、
# スタートメニューにショートカットを作成する。アンインストールはフォルダ削除のみ。
$ErrorActionPreference = "Stop"
$dest = Join-Path $env:LOCALAPPDATA "Programs\DeskBridge"
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item (Join-Path $PSScriptRoot "*") $dest -Recurse -Force -Exclude "setup.ps1"
$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut((Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\DeskBridge.lnk"))
$link.TargetPath = Join-Path $dest "DeskBridge.Client.exe"
$link.Save()
Write-Host "インストール完了: $dest"
'@
  Set-Content (Join-Path $publishDir "setup.ps1") $setupPs1 -Encoding UTF8
  Compress-Archive -Path (Join-Path $publishDir "*") `
    -DestinationPath (Join-Path $outputDir "DeskBridge-$version-windows-x64.zip") -Force
}

Get-ChildItem $outputDir | Select-Object Name, Length
