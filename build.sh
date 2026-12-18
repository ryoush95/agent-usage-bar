#!/bin/bash
# 메뉴바 앱 빌드: ./build.sh  → build/AgentUsage.app
set -euo pipefail
cd "$(dirname "$0")"
APP=build/AgentUsage.app
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS"
swiftc -O -swift-version 5 -parse-as-library \
  -target "$(uname -m)-apple-macos13" \
  Sources/*.swift -o "$APP/Contents/MacOS/AgentUsage"
cp Info.plist "$APP/Contents/"
codesign --force -s - "$APP" >/dev/null 2>&1
echo "빌드 완료: $(pwd)/$APP"
