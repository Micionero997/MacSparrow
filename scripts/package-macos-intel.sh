#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT_RAW="$ROOT_DIR/publish/osx-x64-raw"
APP_BUNDLE="$ROOT_DIR/publish/osx-x64/MacSparrow.app"

rm -rf "$OUT_RAW" "$APP_BUNDLE"

dotnet publish "$ROOT_DIR/src/MacSparrow.App/MacSparrow.App.csproj" \
  -c Release \
  -r osx-x64 \
  --self-contained true \
  -p:PublishSingleFile=false \
  -p:DebugType=embedded \
  -o "$OUT_RAW"

mkdir -p "$APP_BUNDLE/Contents/MacOS" "$APP_BUNDLE/Contents/Resources"
cp "$ROOT_DIR/macos/Info.plist" "$APP_BUNDLE/Contents/Info.plist"
cp -R "$OUT_RAW/"* "$APP_BUNDLE/Contents/MacOS/"
chmod +x "$APP_BUNDLE/Contents/MacOS/MacSparrow"
rm -rf "$OUT_RAW"

echo "Bundle Mac Intel creato in: $APP_BUNDLE"
