# AI 사용량 메뉴바 앱

Claude Code · Codex CLI · Gemini(Antigravity CLI, 기존 Gemini CLI)가 이 PC에 남긴 로컬 세션 로그를 읽어서 토큰 사용량을 macOS 메뉴바에 보여줍니다. 사용량은 이 PC의 로그만 읽으며 외부로 보내지 않습니다. 앱이 직접 네트워크를 쓰는 것은 "업데이트 확인"과 업데이트 받기(GitHub)뿐입니다. 남은 한도를 조회할 때는 설치된 공식 CLI(Gemini는 `agy`, Codex는 `codex`, macOS의 Claude Code는 `claude`)를 실행하며, 이 CLI가 각자의 로그인으로 해당 서비스에 접속합니다.

**[⬇ AgentUsage.dmg 다운로드](https://github.com/ryoush95/agent-usage-bar/releases/latest/download/AgentUsage.dmg)** (Apple Silicon Mac, macOS 13 이상) · [모든 릴리스](https://github.com/ryoush95/agent-usage-bar/releases)

DMG를 열고 `AgentUsage`를 `Applications` 폴더로 끌어다 놓으면 됩니다. 처음 열 때 macOS가 막으면 [아래 안내](#dmg로-배포)를 참고하세요.

**[⬇ Windows용 zip 다운로드](https://github.com/ryoush95/agent-usage-bar/releases/latest/download/AgentUsage-windows-x64.zip)** (Windows 10/11 x64, 시험판) · 설치 방법은 [Windows 버전](#windows-버전)을 참고하세요.

## 처음 사용하기

설치한 뒤 한 번만 해 두면 됩니다. 토큰 사용량은 설정 없이 바로 보이고, **남은 한도**는 각 CLI에 로그인되어 있으면 나타납니다. (Windows의 Claude Code만 상태줄 등록이 필요합니다)

### 1. 앱 실행
- `/Applications/AgentUsage.app`을 열면 메뉴바에 ✨ 아이콘과 오늘 쓴 토큰 수가 나타납니다. 누르면 패널이 열립니다.
- 처음 열 때 macOS가 막으면 아래 [DMG로 배포](#dmg로-배포)의 "그래도 열기" 안내를 따르세요.
- 계속 쓰려면 패널 하단의 **"로그인 시 실행"**을 체크합니다.
- 한도가 다시 찼을 때 알림을 받으려면 패널 하단의 **"초기화 알림"**을 체크하고 macOS가 묻는 알림 권한을 허용합니다. **20%보다 적게 남았던 한도**가 초기화될 때만 알립니다. (macOS만, 앱이 `/Applications`에 있어야 합니다)

### 2. Claude Code 남은 한도
- **macOS**: 따로 설정할 것은 없습니다. Claude Code에 로그인되어 있으면 앱이 5분마다 `claude -p "/usage"`로 현재 한도를 조회합니다. 모델을 호출하지 않으므로 한도를 쓰지 않고, 대화 기록도 남기지 않습니다. 다른 기기나 claude.ai 웹에서 쓴 사용량도 반영됩니다. 이 조회를 지원하지 않는 이전 버전의 Claude Code에서는 한도가 나오지 않으니, Claude Code를 업데이트하거나 아래의 상태줄을 등록하세요. (2.1.358에서 확인)
- **Windows**: 아래의 상태줄 등록이 필요합니다. ([Windows 버전](#windows-버전)의 메뉴로 등록합니다)

#### 상태줄 등록 (macOS에서는 선택)
Claude Code는 **상태줄(statusline)** 명령에도 남은 한도를 넘겨줍니다. 이 앱의 상태줄 명령을 등록하면 Claude Code를 쓰는 동안 5분을 기다리지 않고 바로 반영되고, `/usage` 조회에 실패해도 한도가 보입니다.

`~/.claude/settings.json`에 아래 항목을 추가합니다. (파일이 없으면 `{ }` 안에 이 항목만 넣어 새로 만듭니다)

```json
"statusLine": {
  "type": "command",
  "command": "/Applications/AgentUsage.app/Contents/MacOS/agent-usage-statusline"
}
```

또는 터미널에서 한 번에 등록할 수 있습니다. 기존 설정은 `settings.json.bak-날짜`로 백업됩니다.

```bash
F=~/.claude/settings.json; [ -f "$F" ] || echo '{}' > "$F"
cp "$F" "$F.bak-$(date +%Y%m%d-%H%M%S)"
/usr/bin/python3 - "$F" <<'PY'
import json, sys
p = sys.argv[1]; d = json.load(open(p))
d["statusLine"] = {"type": "command",
                   "command": "/Applications/AgentUsage.app/Contents/MacOS/agent-usage-statusline"}
json.dump(d, open(p, "w"), indent=2, ensure_ascii=False)
PY
```

등록한 뒤에는:
- Claude Code가 켜질 때·응답할 때 상태줄이 한도를 `~/.claude/agent-usage/rate-limits.json`에 저장하고, 앱은 이 파일이 바뀌는 즉시 패널에 반영합니다.
- Claude Code 화면 아래에 `Opus 5.5 | 5h 83% · 7d 67% 남음` 같은 상태줄이 생깁니다.
- 상태줄 값만 쓰는 경우(Windows, 또는 `/usage` 조회 실패) Claude Code를 쓰지 않는 동안에는 마지막 값이 그대로 보이고, 초기화 시각이 지나면 100%로 표시됩니다. 다른 기기나 웹에서 쓴 사용량은 이 PC에서 Claude Code를 다시 쓸 때 반영됩니다.
- 이미 다른 상태줄을 쓰고 있었다면 이 설정으로 바뀝니다. 되돌리려면 백업한 `settings.json.bak-날짜` 파일로 복원하세요.
- 앱을 `/Applications`가 아닌 곳에 두었다면 `command` 경로를 그 위치에 맞게 바꿉니다.

### 3. Gemini(Antigravity) 남은 한도
- 따로 설정할 것은 없습니다. Antigravity CLI(`agy`)에 로그인되어 있으면 앱이 5분마다 `agy usage`로 한도를 읽어 옵니다.
- Gemini 카드의 **"Antigravity의 Claude·GPT 모델"**은 agy 안에서 Claude·GPT 모델을 쓸 때 줄어드는 Antigravity 쪽 한도입니다. Claude Code 한도와는 별개입니다.

### 4. Codex 남은 한도
- 따로 설정할 것은 없습니다. Codex CLI에 로그인되어 있으면 앱이 5분마다 `codex app-server`로 현재 한도를 조회합니다. 모델을 호출하지 않으므로 한도를 쓰지 않습니다.
- 조회에 실패하면 마지막 조회 결과와 세션 로그 중 더 최근 값을 보여 줍니다.
- 한도나 크레딧 소진 등으로 쓸 수 없으면 카드에 "사용 불가"와 이유가 표시됩니다. macOS에서는 마지막으로 확인한 남은 비율과 초기화 시각도 함께 보여 줍니다.

## 요구 사항
- **Apple Silicon(M1 이상) Mac 전용**입니다. Intel Mac에서는 빌드되지 않습니다.
- macOS 13(Ventura) 이상
- 소스에서 빌드할 때만: Xcode Command Line Tools (`xcode-select --install`)

## 소스에서 빌드·설치
    git clone https://github.com/ryoush95/agent-usage-bar.git
    cd agent-usage-bar
    ./build.sh install

`/Applications/AgentUsage.app`에 설치되고 바로 실행됩니다. 메뉴바 아이콘을 누르면 패널이 열립니다.
- 다시 실행할 때: Spotlight(⌘+Space)에서 `AgentUsage`로 검색
- 자동 실행: 패널 하단의 **"로그인 시 실행"** 체크
- 업데이트: `git pull && ./build.sh install`
- 빌드만 하려면: `./build.sh` → `build/AgentUsage.app`
- 터미널에서 집계만 보려면: `/Applications/AgentUsage.app/Contents/MacOS/AgentUsage --dump`
- 삭제: 패널에서 종료한 뒤 `/Applications/AgentUsage.app` 삭제

## DMG로 배포
    ./build.sh dmg   # → build/AgentUsage.dmg

받는 사람은 DMG를 열고 `AgentUsage`를 `Applications` 폴더로 끌어다 놓으면 됩니다.
Apple 개발자 인증서로 서명·공증하지 않은 앱이라 처음 열 때 macOS가 막습니다. 이때는
**시스템 설정 → 개인정보 보호 및 보안 → "그래도 열기"**를 누르거나 아래를 실행합니다.

    xattr -dr com.apple.quarantine /Applications/AgentUsage.app

## 읽는 로그
| 에이전트 | 위치 |
|---|---|
| Claude Code | `~/.claude/projects`, `~/.config/claude/projects`, `$CLAUDE_CONFIG_DIR/projects` |
| Codex CLI | `$CODEX_HOME/sessions` (기본값 `~/.codex/sessions`) |
| Gemini | `~/.gemini/antigravity-cli/conversations/*.db` (Antigravity CLI), `~/.gemini/tmp/*/chats/*.json` (기존 Gemini CLI) |

- 남은 한도: 에이전트 카드에 5시간·주간 한도가 얼마나 남았는지와 초기화까지 남은 시간이 표시됩니다.
  - Gemini(Antigravity): `agy usage --json` 결과 (모델 그룹별)
  - Codex: `codex app-server` 실시간 조회 (실패하면 세션 로그에 기록된 `rate_limits`)
  - Claude Code: macOS는 `claude -p "/usage"` 조회와 상태줄 명령이 `~/.claude/agent-usage/rate-limits.json`에 남긴 `rate_limits` 중 더 새로운 값, Windows는 상태줄 값만 ([설정 방법](#2-claude-code-남은-한도))
- 차트 막대에 마우스를 올리면 그 시간·날짜의 합계와 에이전트별 토큰 수가 보입니다.
- 업데이트: 패널의 "업데이트 확인"을 누르면 GitHub 최신 릴리스를 확인하고, 새 버전이 있으면 "업데이트" 버튼으로 받아서 교체하고 다시 실행합니다. 자동으로 확인하거나 설치하지는 않습니다. (0.2.0부터 지원)
- 메뉴바에 오늘 사용한 전체 토큰 수가 표시되고 5분마다 갱신됩니다. 마지막으로 읽은 뒤 바뀐 파일만 다시 읽습니다.
- 합계 = 캐시 안 된 입력 + 출력 + 캐시 읽기 + 캐시 쓰기입니다. 추론 토큰은 출력에 들어 있습니다.

## Windows 버전
`windows/` 폴더에 있는 트레이 앱입니다. 작업 표시줄 알림 영역 아이콘을 누르면 macOS와 같은 내용의 패널이 뜹니다. 오른쪽 클릭 메뉴에는 새로고침, Claude Code 상태줄 등록, 로그인 시 실행, 종료가 있습니다.

> Windows 11(x64)에서 로그 읽기·남은 한도·상태줄 동작을 확인했습니다. Windows 10과 ARM용 Windows에서는 아직 실행해 보지 않았습니다.

### 설치
1. `AgentUsage-windows-x64.zip`을 풀어서 `AgentUsage.exe`와 `agent-usage-statusline.exe`를 **같은 폴더**에 둡니다.
   옮기지 않을 위치를 권장합니다. 예: `%LOCALAPPDATA%\Programs\AgentUsage`
2. `AgentUsage.exe`를 실행합니다. 서명하지 않은 앱이라 SmartScreen이 막으면 **추가 정보 → 실행**을 누르세요.
3. 아이콘이 `^`(숨겨진 아이콘) 안에 들어가 있으면 작업 표시줄로 끌어내 두면 편합니다.
4. Claude Code 남은 한도: 트레이 아이콘 오른쪽 클릭 → **Claude Code 상태줄 등록…** (또는 패널의 "Claude Code 상태줄 등록" 링크).
   `%USERPROFILE%\.claude\settings.json`에 상태줄 명령이 등록되고, 원래 파일은 `settings.json.bak-날짜`로 백업됩니다. 등록한 뒤 Claude Code를 한 번 실행하면 한도가 나타납니다. `CLAUDE_CONFIG_DIR`을 쓴다면 그 폴더의 `settings.json`에 등록되며, 앱도 같은 값을 읽도록 사용자 환경 변수로 설정해야 합니다. 앱 폴더를 옮기면 다시 등록하세요.
5. Gemini(Antigravity)는 `agy`가, Codex는 `codex`가 PATH나 기본 설치 위치에 있고 로그인되어 있으면 따로 설정할 것이 없습니다.

설치 프로그램이 따로 없어서 .NET을 설치하지 않아도 실행됩니다(.NET 포함 단일 exe, 약 63MB). 지우려면 폴더를 지우고, 로그인 시 실행을 켰다면 먼저 꺼 주세요.

### 빌드
.NET 8 SDK가 필요합니다. macOS에서도 Windows용으로 빌드할 수 있습니다.

    ./windows/build.sh                  # → build/windows/AgentUsage-windows-x64.zip
    RID=win-arm64 ./windows/build.sh    # ARM용 Windows

로그 읽기 로직만 macOS·Linux에서 확인하려면:

    dotnet run --project windows/CoreCheck            # macOS 버전 --dump 와 같은 형식으로 출력

### 업데이트
패널의 "업데이트 확인"은 GitHub 최신 릴리스에 `AgentUsage-windows-x64.zip`이 있을 때만 새 버전으로 알려 줍니다. "업데이트"를 누르면 zip을 받아 SHA-256을 확인하고, 앱을 종료한 뒤 같은 폴더의 exe 두 개를 교체하고 다시 실행합니다. 교체에 실패하거나 새 버전이 실행되지 않으면 이전 버전으로 되돌립니다. 자동으로 확인하거나 설치하지는 않습니다.
0.2.1에는 이 기능이 없어서("다운로드"만 있음) 0.2.1을 쓰고 있다면 최신 버전을 한 번 직접 받아 교체해야 합니다. `Program Files`처럼 쓰기 권한이 없는 폴더에 두면 업데이트할 수 없습니다.
릴리스를 올릴 때 macOS용 `AgentUsage.dmg`와 함께 이 zip도 올려야 양쪽 업데이트 확인이 모두 동작합니다.
