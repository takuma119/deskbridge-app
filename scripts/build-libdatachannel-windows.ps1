# libdatachannel を Windows (x64) 向けにビルドする。M0-SPIKE.md §5.1 参照。
# 公式リリースのプリビルド (MSVC x64) を使う場合はこのスクリプトは不要。
param([Parameter(Mandatory=$true)][string]$Tag)
$ErrorActionPreference = "Stop"
Set-Location "$PSScriptRoot\..\third_party"
if (-not (Test-Path libdatachannel)) {
  git clone --recursive https://github.com/paullouisageneau/libdatachannel.git
}
Set-Location libdatachannel
git checkout $Tag
cmake -B build -A x64 -DUSE_GNUTLS=OFF -DUSE_NICE=OFF -DNO_WEBSOCKET=ON
cmake --build build --config Release
