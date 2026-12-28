#!/bin/bash
# Windows용 AgentUsage 빌드 (macOS·Linux·Windows(Git Bash) 어디서나, .NET 8 SDK 필요)
#   ./windows/build.sh          → build/windows/AgentUsage-windows-x64.zip
#   RID=win-arm64 ./windows/build.sh   → ARM용
set -euo pipefail
cd "$(dirname "$0")"
DOTNET="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
RID="${RID:-win-x64}"
OUT="../build/windows/$RID"
ZIP="../build/windows/AgentUsage-${RID#win-}.zip"
[ "$RID" = "win-x64" ] && ZIP="../build/windows/AgentUsage-windows-x64.zip"
[ "$RID" = "win-arm64" ] && ZIP="../build/windows/AgentUsage-windows-arm64.zip"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

rm -rf "$OUT" && mkdir -p "$OUT"
COMMON=(-c Release -r "$RID" --self-contained true -p:PublishSingleFile=true
        -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
        -p:DebugType=none -o "$OUT")

"$DOTNET" publish AgentUsage/AgentUsage.csproj "${COMMON[@]}"
# 상태줄 명령은 자주 실행되므로 필요 없는 부분을 잘라 작게 만든다
"$DOTNET" publish StatusLine/StatusLine.csproj "${COMMON[@]}" -p:PublishTrimmed=true

rm -f "$ZIP"
if command -v zip >/dev/null; then
  (cd "$OUT" && zip -q -9 "$OLDPWD/$ZIP" AgentUsage.exe agent-usage-statusline.exe)
elif command -v powershell.exe >/dev/null; then
  # Windows의 Git Bash에는 zip이 없다. 경로 변환이 필요 없게 상대 경로만 넘긴다
  (cd "$OUT" && powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \
    "\$ErrorActionPreference='Stop'; Compress-Archive -Path AgentUsage.exe,agent-usage-statusline.exe -DestinationPath '../$(basename "$ZIP")' -CompressionLevel Optimal -Force")
else
  echo "zip 또는 powershell.exe가 필요합니다." >&2; exit 1
fi
ls -lh "$OUT"/*.exe "$ZIP"
