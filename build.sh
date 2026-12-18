#!/bin/bash
# 빌드:            ./build.sh          → build/AgentUsage.app
# 빌드 + 설치:     ./build.sh install  → /Applications/AgentUsage.app 에 복사 후 실행
# 배포용 DMG:      ./build.sh dmg      → build/AgentUsage.dmg
# Apple Silicon(arm64) 전용, macOS 13 이상
set -euo pipefail
cd "$(dirname "$0")"

if [ "$(uname -m)" != "arm64" ]; then
  echo "이 앱은 Apple Silicon(M1 이상) Mac 전용입니다." >&2
  exit 1
fi

APP=build/AgentUsage.app
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
swiftc -O -swift-version 5 -parse-as-library \
  -target arm64-apple-macos13 \
  Sources/*.swift -o "$APP/Contents/MacOS/AgentUsage"
cp Info.plist "$APP/Contents/"
cp -R Resources/*.lproj Resources/AppIcon.icns "$APP/Contents/Resources/"
codesign --force -s - "$APP" >/dev/null 2>&1
echo "빌드 완료: $(pwd)/$APP"

if [ "${1:-}" = "install" ]; then
  DEST=/Applications/AgentUsage.app
  pkill -x AgentUsage 2>/dev/null && sleep 1 || true
  rm -rf "$DEST"
  cp -R "$APP" "$DEST"
  mdimport "$DEST" 2>/dev/null || true   # Spotlight에 바로 등록
  open "$DEST"
  echo "설치 완료: $DEST (Spotlight에서 'AgentUsage'로 검색)"
fi

if [ "${1:-}" = "dmg" ]; then
  VERSION=$(/usr/libexec/PlistBuddy -c "Print CFBundleShortVersionString" Info.plist)
  DMG=build/AgentUsage.dmg   # 파일명 고정: README의 latest 다운로드 링크용
  STAGE=build/dmg
  rm -rf "$STAGE" "$DMG"
  mkdir -p "$STAGE"
  cp -R "$APP" "$STAGE/"
  ln -s /Applications "$STAGE/Applications"   # 끌어다 놓아 설치
  hdiutil create -volname "AgentUsage $VERSION" -srcfolder "$STAGE" \
    -fs HFS+ -format UDZO -ov "$DMG" >/dev/null
  rm -rf "$STAGE"
  echo "DMG 생성: $(pwd)/$DMG"
fi
