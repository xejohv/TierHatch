# TierHatch 一条命令构建安装包（Windows 本机）
#   pwsh -File tools\build-installer.ps1
# 需要：.NET 8 SDK、NSIS（makensis 在 PATH 里）、PowerShell 7。
# 产物：out\TierHatch-<版本>-win-x64-setup.exe

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot
Set-Location $Root

# EasyTier 组网内核。版本与哈希固定，换版本要同时改这三行。
$EtVersion = '2.6.4'
$DepsUrl = "https://github.com/EasyTier/EasyTier/releases/download/v$EtVersion/easytier-windows-x86_64-v$EtVersion.zip"
$DepsSha256 = '27af91e270e554709b048bd32327fefd2dfce5062ae1e8701af7550c6f525f84'
$EtLicenseUrl = "https://raw.githubusercontent.com/EasyTier/EasyTier/v$EtVersion/LICENSE"

# 只带运行必需的文件：发行包里的 easytier-web*.exe 是独立 Web 控制台，共 45 MB，与本程序无关。
$keep = @('easytier-core.exe', 'easytier-cli.exe', 'wintun.dll', 'Packet.dll', 'WinDivert64.sys')

$hashes = @{
  'easytier-core.exe' = 'da7eb2d24b5416f3d3407636949e964a0750e3f9dc53a828cb6799a57ead445d'
  'easytier-cli.exe'  = 'd8783e851e944b44a9b71b39fd02f227ec0a2a82b3165c55ead5dd32dcde53a1'
  'wintun.dll'        = 'e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce'
  'Packet.dll'        = 'c7c03a87eac7243ccbe331554624b18803010b740e311fc8cfddb573096eacac'
  'WinDivert64.sys'   = '8da085332782708d8767bcace5327a6ec7283c17cfb85e40b03cd2323a90ddc2'
}

Write-Host '== 1/5 publish 主程序'
Remove-Item -Recurse -Force 'stage\TierHatch' -ErrorAction SilentlyContinue
dotnet publish TierHatch.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
  -p:EnableWindowsTargeting=true -o stage\TierHatch
if ($LASTEXITCODE -ne 0) { throw 'publish 失败' }

Write-Host "== 2/5 EasyTier $EtVersion 内核"
if (-not (Test-Path 'stage\EasyTier\easytier-core.exe')) {
  New-Item -ItemType Directory -Force 'stage\EasyTier' | Out-Null
  $zip = Join-Path $env:TEMP "tierhatch-deps-$EtVersion.zip"
  $unpack = Join-Path $env:TEMP "tierhatch-deps-$EtVersion"
  Invoke-WebRequest -Uri $DepsUrl -OutFile $zip -UseBasicParsing
  $actual = (Get-FileHash -Algorithm SHA256 $zip).Hash.ToLower()
  if ($actual -ne $DepsSha256) { throw "依赖包哈希不符：$actual" }

  Remove-Item -Recurse -Force $unpack -ErrorAction SilentlyContinue
  Expand-Archive -Path $zip -DestinationPath $unpack -Force
  $src = Get-ChildItem $unpack -Directory -Filter 'easytier-*' | Select-Object -First 1
  if (-not $src) { throw '依赖包内部结构异常' }
  foreach ($f in $keep) { Copy-Item (Join-Path $src.FullName $f) 'stage\EasyTier\' -Force }
}

foreach ($name in $hashes.Keys) {
  $actual = (Get-FileHash -Algorithm SHA256 "stage\EasyTier\$name").Hash.ToLower()
  if ($actual -ne $hashes[$name]) { throw "哈希不符：stage\EasyTier\$name" }
}
Write-Host '   5 个文件校验通过'

Write-Host '== 3/5 EasyTier 许可证'
# EasyTier 是 LGPL-3.0，分发二进制必须随附许可证原文；发行 zip 里没有，单独取一份。
$license = 'stage\EasyTier\LICENSE-EasyTier.txt'
if (-not (Test-Path $license) -or (Get-Item $license).Length -eq 0) {
  Invoke-WebRequest -Uri $EtLicenseUrl -OutFile $license -UseBasicParsing
}
if (-not (Select-String -Path $license -Pattern 'GNU LESSER GENERAL PUBLIC LICENSE' -Quiet)) {
  throw '许可证文件内容异常'
}

Write-Host '== 4/5 安装器图标'
Copy-Item 'Assets\tierhatch.ico' 'stage\icon.ico' -Force

Write-Host '== 5/5 NSIS 打包'
New-Item -ItemType Directory -Force 'out' | Out-Null
makensis installer\tierhatch.nsi
if ($LASTEXITCODE -ne 0) { throw 'makensis 失败' }

Write-Host ''
Write-Host '完成：'
Get-ChildItem 'out\*win-x64-setup.exe' | Format-Table Name, Length
Get-ChildItem 'out\*win-x64-setup.exe' | ForEach-Object { (Get-FileHash -Algorithm SHA256 $_.FullName).Hash }