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
# Claude Code 상태줄 명령 (남은 한도를 앱에 전달)
swiftc -O -swift-version 5 -target arm64-apple-macos13 \
  StatusLine/main.swift -o "$APP/Contents/MacOS/agent-usage-statusline"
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
  VOL_NAME="AgentUsage $VERSION"
  DMG=build/AgentUsage.dmg   # 파일명 고정: README의 latest 다운로드 링크용
  RW_DMG=build/AgentUsage-rw.dmg
  STAGE=build/dmg
  MOUNT_DIR=""
  DEVICE=""

  cleanup_dmg() {
    if [ -n "$DEVICE" ]; then
      hdiutil detach "$DEVICE" -force >/dev/null 2>&1 || true
    fi
    rm -rf "$STAGE" "$RW_DMG"
  }
  trap cleanup_dmg EXIT

  if [ -d "/Volumes/$VOL_NAME" ]; then
    hdiutil detach "/Volumes/$VOL_NAME" >/dev/null 2>&1 || true
  fi
  rm -rf "$STAGE" "$RW_DMG" "$DMG"
  mkdir -p "$STAGE/.background"
  cp -R "$APP" "$STAGE/"
  ln -s /Applications "$STAGE/Applications"   # 끌어다 놓아 설치

  if [ -f Resources/dmg-background.png ] && [ -f Resources/dmg-background@2x.png ]; then
    tiffutil -cathidpicheck Resources/dmg-background.png Resources/dmg-background@2x.png \
      -out "$STAGE/.background/background.tiff" >/dev/null
  elif [ -f Resources/dmg-background.png ]; then
    cp Resources/dmg-background.png "$STAGE/.background/background.png"
  fi

  STAGE_MB=$(du -sm "$STAGE" | awk '{print $1}')
  DMG_MB=$((STAGE_MB + 16))
  hdiutil create -volname "$VOL_NAME" -srcfolder "$STAGE" \
    -fs HFS+ -format UDRW -size "${DMG_MB}m" -ov "$RW_DMG" >/dev/null

  ATTACH_OUT=$(hdiutil attach -readwrite -noverify -noautoopen "$RW_DMG")
  DEVICE=$(echo "$ATTACH_OUT" | awk '/^\/dev\/.*Apple_HFS/ {print $1; exit}')
  MOUNT_DIR=$(echo "$ATTACH_OUT" | awk -F'\t' '/^\/dev\/.*Apple_HFS/ {print $NF; exit}')
  DISK_NAME=$(basename "$MOUNT_DIR")

  if command -v SetFile >/dev/null 2>&1; then
    SetFile -a V "$MOUNT_DIR/.background" 2>/dev/null || true
  fi

  BG_FILE=".background:background.tiff"
  [ ! -f "$MOUNT_DIR/.background/background.tiff" ] && BG_FILE=".background:background.png"

  osascript - "$DISK_NAME" "$BG_FILE" <<'APPLESCRIPT'
on run argv
  set diskName to item 1 of argv
  set bgFile to item 2 of argv
  tell application "Finder"
    tell disk diskName
      open
      set current view of container window to icon view
      set toolbar visible of container window to false
      set statusbar visible of container window to false
      try
        set pathbar visible of container window to false
        set sidebar width of container window to 0
      end try
      set the bounds of container window to {200, 140, 860, 568}
      set viewOptions to the icon view options of container window
      set arrangement of viewOptions to not arranged
      set icon size of viewOptions to 128
      set text size of viewOptions to 13
      set background picture of viewOptions to file bgFile
      set position of item "AgentUsage.app" of container window to {180, 172}
      set position of item "Applications" of container window to {480, 172}
      -- 숨김 파일 표시를 켠 Mac에서도 아이콘과 겹치지 않게 창 아래 밖으로 보낸다 (가로 스크롤이 안 생기게 x는 창 안쪽)
      repeat with hiddenName in {".background", ".DS_Store", ".fseventsd", ".Trashes"}
        try
          set position of item (hiddenName as text) of container window to {180, 700}
        end try
      end repeat
      update without registering applications
      delay 1
      close
      open
      delay 1
      close
    end tell
  end tell
end run
APPLESCRIPT

  if [ -f Resources/AppIcon.icns ]; then
    cp Resources/AppIcon.icns "$MOUNT_DIR/.VolumeIcon.icns"
    if command -v SetFile >/dev/null 2>&1; then
      SetFile -a C "$MOUNT_DIR"
    fi
  fi

  rm -rf "$MOUNT_DIR/.fseventsd"   # 마운트 때 생기는 시스템 폴더, 배포본엔 불필요
  sync
  for _ in 1 2 3 4 5; do
    if hdiutil detach "$DEVICE" >/dev/null 2>&1; then
      DEVICE=""
      break
    fi
    sleep 1
  done

  hdiutil convert "$RW_DMG" -format UDZO -imagekey zlib-level=9 -ov -o "$DMG" >/dev/null
  rm -rf "$STAGE" "$RW_DMG"
  trap - EXIT
  echo "DMG 생성: $(pwd)/$DMG"
fi
