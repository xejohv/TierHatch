#!/usr/bin/env bash
# 一条命令从源码产出可安装的 exe。Linux / macOS 与 CI 用这个；Windows 用 tools\build-installer.ps1。
#
#   ./tools/build-installer.sh
#
# 需要：.NET 8 SDK、makensis（Debian/Ubuntu: apt-get install nsis）、curl、unzip、sha256sum。
# 产物：out/TierHatch-<版本>-win-x64-setup.exe
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

DOTNET="${DOTNET:-dotnet}"

# EasyTier 组网内核。版本与哈希固定在这里：换版本要同时改三行，避免"本地能跑、CI 跑出另一个二进制"。
ET_VERSION="2.6.4"
DEPS_URL="${DEPS_URL:-https://github.com/EasyTier/EasyTier/releases/download/v${ET_VERSION}/easytier-windows-x86_64-v${ET_VERSION}.zip}"
DEPS_SHA256="27af91e270e554709b048bd32327fefd2dfce5062ae1e8701af7550c6f525f84"
ET_LICENSE_URL="https://raw.githubusercontent.com/EasyTier/EasyTier/v${ET_VERSION}/LICENSE"

# 只随包携带运行必需的文件。发行包里的 easytier-web.exe / easytier-web-embed.exe
# 是独立 Web 控制台，合计 45 MB，与本程序无关，不带。
ET_FILES="easytier-core.exe easytier-cli.exe wintun.dll Packet.dll WinDivert64.sys"

need() { command -v "$1" >/dev/null 2>&1 || { echo "缺少 $1" >&2; exit 1; }; }
need "$DOTNET"; need makensis; need curl; need unzip; need sha256sum

echo "== 1/5 publish 主程序"
rm -rf stage/TierHatch
"$DOTNET" publish TierHatch.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true \
  -p:EnableWindowsTargeting=true -o stage/TierHatch

echo "== 2/5 EasyTier ${ET_VERSION} 内核"
if [ ! -f stage/EasyTier/easytier-core.exe ]; then
  mkdir -p stage/EasyTier
  echo "   下载 $DEPS_URL"
  curl -fL --retry 3 -o /tmp/tierhatch-deps.zip "$DEPS_URL"
  echo "$DEPS_SHA256  /tmp/tierhatch-deps.zip" | sha256sum -c - || {
    echo "依赖包哈希不符，拒绝使用" >&2; exit 1; }
  rm -rf /tmp/tierhatch-deps && mkdir -p /tmp/tierhatch-deps
  unzip -oq /tmp/tierhatch-deps.zip -d /tmp/tierhatch-deps
  src="$(find /tmp/tierhatch-deps -maxdepth 1 -type d -name 'easytier-*' | head -1)"
  [ -n "$src" ] || { echo "依赖包内部结构异常" >&2; exit 1; }
  for f in $ET_FILES; do
    cp "$src/$f" stage/EasyTier/
  done
fi

# 逐文件校验：手头这份二进制是不是构建时固定下来的那一份。
# 注意 wintun.dll 与 Tailscale 版本里的同名文件哈希一致，官方文件本身没有变过。
while read -r hash name; do
  [ -n "$hash" ] || continue
  actual="$(sha256sum "stage/EasyTier/$name" | cut -d' ' -f1)"
  if [ "$actual" != "$hash" ]; then
    echo "哈希不符：stage/EasyTier/$name" >&2
    echo "  期望 $hash" >&2
    echo "  实际 $actual" >&2
    exit 1
  fi
done <<'HASHES'
da7eb2d24b5416f3d3407636949e964a0750e3f9dc53a828cb6799a57ead445d easytier-core.exe
d8783e851e944b44a9b71b39fd02f227ec0a2a82b3165c55ead5dd32dcde53a1 easytier-cli.exe
e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce wintun.dll
c7c03a87eac7243ccbe331554624b18803010b740e311fc8cfddb573096eacac Packet.dll
8da085332782708d8767bcace5327a6ec7283c17cfb85e40b03cd2323a90ddc2 WinDivert64.sys
HASHES

echo "== 3/5 EasyTier 许可证"
# EasyTier 是 LGPL-3.0，分发二进制必须随附许可证原文；发行 zip 里没有，单独取一份放进去。
if [ ! -s stage/EasyTier/LICENSE-EasyTier.txt ]; then
  curl -fsSL --retry 3 -o stage/EasyTier/LICENSE-EasyTier.txt "$ET_LICENSE_URL"
fi
grep -q "GNU LESSER GENERAL PUBLIC LICENSE" stage/EasyTier/LICENSE-EasyTier.txt || {
  echo "许可证文件内容异常" >&2; exit 1; }

echo "== 4/5 安装器图标"
cp Assets/tierhatch.ico stage/icon.ico

echo "== 5/5 NSIS 打包"
mkdir -p out
makensis installer/tierhatch.nsi

echo
echo "完成："
ls -l out/*win-x64-setup.exe
sha256sum out/*win-x64-setup.exe