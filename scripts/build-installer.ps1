# Build MusicPlayer installer (dotnet publish + Inno Setup)
# Usage:
#   powershell -ExecutionPolicy Bypass -File scripts\build-installer.ps1
#
# 手順の本体は共通基盤の Shared\scripts\Build-WinUiInstaller.ps1（全アプリ共通）。
# ここにはこのアプリ固有の値だけを書く。版は csproj の <Version> だけを書き換える（ここと .iss には書かない）。

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

# 共通基盤を Template（正本）から同期してから作る（リリースが古い Shared で作られないように）
& (Join-Path $PSScriptRoot "sync-shared.ps1")
$shared = Join-Path $root "Shared"

# ffmpeg は publish 出力（ffmpeg\ffmpeg.exe）に同梱する。無ければ先に取ってくる（このアプリ固有の手順）
if (-not (Test-Path (Join-Path $root "ThirdParty\ffmpeg\ffmpeg.exe"))) {
    Write-Host "==> Fetch ffmpeg"
    & (Join-Path $PSScriptRoot "fetch-ffmpeg.ps1")
}

& (Join-Path $shared "scripts\Build-WinUiInstaller.ps1") `
    -Root $root `
    -Csproj "MusicPlayer.csproj" `
    -Iss "installer\MusicPlayer.iss" `
    -ExeName "MusicPlayer.exe"
