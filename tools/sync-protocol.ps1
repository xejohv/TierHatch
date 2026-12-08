<#
  从上游仓库拉取 SecureInputProtocol.cs，覆盖 Protocol\SecureInputProtocol.cs。

  -Check        只比较，不写文件；有差异时退出码 1
  -UpstreamPath 上游文件路径，默认 ..\..\Shared\SecureInputProtocol.cs
                转交给 dotnet build 时的用法：-p:SharedSourceDir=<该文件所在目录>
#>
param(
  [string]$UpstreamPath = (Join-Path $PSScriptRoot '..\..\Shared\SecureInputProtocol.cs'),
  [switch]$Check
)

$ErrorActionPreference = 'Stop'
$target = Join-Path $PSScriptRoot '..\Protocol\SecureInputProtocol.cs'
$target = [IO.Path]::GetFullPath($target)
$upstream = [IO.Path]::GetFullPath($UpstreamPath)

if (-not (Test-Path -LiteralPath $upstream)) {
  Write-Host "找不到上游文件：$upstream" -ForegroundColor Red
  Write-Host "用 -UpstreamPath 指定，例如："
  Write-Host '  pwsh tools/sync-protocol.ps1 -UpstreamPath D:\src\clipboardSync\win\Shared\SecureInputProtocol.cs'
  exit 2
}

function Hash([string]$p) {
  if (-not (Test-Path -LiteralPath $p)) { return '(缺失)' }
  (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash.ToLower()
}

$newHash = Hash $upstream
$oldHash = Hash $target

Write-Host ''
Write-Host "上游：$upstream"
Write-Host "   SHA-256 $newHash"
Write-Host "本地：$target"
Write-Host "   SHA-256 $oldHash"

if ($newHash -eq $oldHash) {
  Write-Host ''
  Write-Host '两边一致，无需更新。' -ForegroundColor Green
  exit 0
}

Write-Host ''
if (Test-Path -LiteralPath $target) {
  Write-Host '差异：' -ForegroundColor Yellow
  $git = Get-Command git -ErrorAction SilentlyContinue
  if ($git) {
    git diff --no-index --unified=3 $target $upstream
  } else {
    Write-Host '（未找到 git，无法输出逐行差异，仅给出哈希对比）'
  }
} else {
  Write-Host '本地文件缺失，将直接写入。' -ForegroundColor Yellow
}

if ($Check) {
  Write-Host ''
  Write-Host '仅比较模式（-Check），未写入文件。' -ForegroundColor Yellow
  exit 1
}

Copy-Item -LiteralPath $upstream -Destination $target -Force
Write-Host ''
Write-Host "已更新 $target" -ForegroundColor Green
Write-Host '提交前请确认差异只包含预期内的协议改动；协议改动会影响与已安装旧版本的兼容性。'
exit 0
