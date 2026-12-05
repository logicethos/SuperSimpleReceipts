# Publish self-contained single-file builds on Windows.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path (Split-Path -Parent $root) "artifacts\desktop"
New-Item -ItemType Directory -Force -Path $out | Out-Null
foreach ($rid in @("win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64")) {
  dotnet publish (Join-Path $root "SSReceipts.Desktop.csproj") -c Release -r $rid --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o (Join-Path $out $rid)
}
Write-Host "win-arm64 has no Cursor bridge binary. Cursor publishes win32-x64 only."
Write-Host "Fetch bridges with publish/fetch-bridge.sh before packaging macOS and Linux."
