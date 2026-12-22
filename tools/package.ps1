# 配布用 zip を作る: dist/SyncOverlay-<版>-win-x64.zip
# 使い方: pwsh tools/package.ps1
#   -NoZip   フォルダまで作って止める(GitHub Actions で署名してから zip にするため)
#   -ZipOnly 作ってあるフォルダを zip にするだけ
param([switch]$NoZip, [switch]$ZipOnly)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$proj = Join-Path $root "app/SyncOverlay.csproj"
[xml]$x = Get-Content $proj
$ver = ($x.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
$name = "SyncOverlay-$ver-win-x64"
$dist = Join-Path $root "dist"
$out = Join-Path $dist $name

if (-not $ZipOnly) {
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $dist | Out-Null

python (Join-Path $root "tools/gen-licenses.py")
dotnet publish $proj -c Release -o $out --nologo
if ($LASTEXITCODE -ne 0) { throw "publish failed" }

# DLL は lib\ へ(exe はここから読む。一時フォルダへの展開はしない)
$lib = Join-Path $out "lib"
New-Item -ItemType Directory -Force $lib | Out-Null
Get-ChildItem $out -Filter *.dll | Move-Item -Destination $lib
# 使わないもの(部品の説明用 XML、lib と重複する runtimes\)を消す
Get-ChildItem $out -Filter *.xml | Remove-Item
if (Test-Path (Join-Path $out "runtimes")) { Remove-Item (Join-Path $out "runtimes") -Recurse -Force }
Copy-Item (Join-Path $PSScriptRoot "dist-files/はじめにお読みください.txt") $out
}
# 必要な部品がそろっているか(欠けると VR や画面が動かない)
foreach ($f in 'SyncOverlay.exe','lib/openvr_api.dll','lib/WebView2Loader.dll','LICENSE.txt','THIRD_PARTY_NOTICES.md') {
  if (-not (Test-Path (Join-Path $out $f))) { throw "missing: $f" }
}
if ($NoZip) { Write-Host "OK $out"; return }

$zip = Join-Path $dist "$name.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path $out -DestinationPath $zip -CompressionLevel Optimal
$mb = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "OK $zip ($mb MB)"
