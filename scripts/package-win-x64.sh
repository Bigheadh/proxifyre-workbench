#!/usr/bin/env bash
set -euo pipefail

# 在 Linux 或 macOS 环境下交叉编译 Windows x64 自包含单文件可执行包，并打包 ProxiFyre v2.8.0 核心引擎
ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DIST_DIR="$ROOT_DIR/dist/ProxiFyreWorkbench"
ZIP_OUT="$ROOT_DIR/dist/ProxiFyreWorkbench-win-x64.zip"
PF_VER="v2.8.0"
PF_ZIP_NAME="ProxiFyre-v2.8.0-x64.zip"
PF_SHA256="f4d727756cc05b9b2a46f4351db1dc14a3d93131bd4a2e493273e155033eaca0"

rm -rf "$DIST_DIR" "$ZIP_OUT"
mkdir -p "$DIST_DIR/ProxiFyre"

echo "==> [1/3] 运行核心单元测试..."
dotnet test "$ROOT_DIR/tests/ProxiFyreWorkbench.Tests/ProxiFyreWorkbench.Tests.csproj" -c Release --nologo

echo "==> [2/3] 发布 Windows x64 自包含桌面程序..."
dotnet publish "$ROOT_DIR/src/ProxiFyreWorkbench.App/ProxiFyreWorkbench.App.csproj" \
  -c Release \
  -r win-x64 \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:DebugType=none \
  -p:DebugSymbols=false \
  -o "$DIST_DIR"

echo "==> [3/3] 集成并校验 ProxiFyre $PF_VER 核心引擎..."
TMP_ZIP="$(mktemp /tmp/proxifyre-XXXXXX.zip)"
TMP_EXTRACT="$(mktemp -d /tmp/proxifyre-extract-XXXXXX)"
trap 'rm -rf "$TMP_ZIP" "$TMP_EXTRACT"' EXIT

curl -fsSL "https://github.com/wiresock/proxifyre/releases/download/${PF_VER}/${PF_ZIP_NAME}" -o "$TMP_ZIP"
ACTUAL_HASH="$(sha256sum "$TMP_ZIP" | awk '{print $1}')"
if [[ "${ACTUAL_HASH,,}" != "${PF_SHA256,,}" ]]; then
  echo "ProxiFyre SHA-256 校验失败: 期望 $PF_SHA256, 实际 $ACTUAL_HASH" >&2
  exit 1
fi

unzip -q "$TMP_ZIP" -d "$TMP_EXTRACT"
for f in ProxiFyre.exe ProxiFyre.exe.config ProxiFyre.Configuration.dll socksify.dll Topshelf.dll NLog.dll NLog.config Newtonsoft.Json.dll; do
  cp "$TMP_EXTRACT/$f" "$DIST_DIR/ProxiFyre/$f"
done

cp "$ROOT_DIR/LICENSE" "$DIST_DIR/LICENSE"
(cd "$ROOT_DIR/dist" && zip -qr "$ZIP_OUT" ProxiFyreWorkbench)
echo "构建完成: $ZIP_OUT"
