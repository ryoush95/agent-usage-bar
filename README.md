# AI 사용량 메뉴바 앱

Claude Code · Codex CLI · Gemini(Antigravity CLI, 기존 Gemini CLI)가 이 PC에 남긴 로컬 세션 로그를 읽어서 토큰 사용량을 macOS 메뉴바에 보여줍니다. 사용량은 이 PC의 로그만 읽으며 외부로 보내지 않습니다. 네트워크는 "업데이트 확인"을 눌렀을 때 GitHub 릴리스 조회에만 씁니다.

**[⬇ AgentUsage.dmg 다운로드](https://github.com/ryoush95/agent-usage-bar/releases/latest/download/AgentUsage.dmg)** (Apple Silicon Mac, macOS 13 이상) · [모든 릴리스](https://github.com/ryoush95/agent-usage-bar/releases)

DMG를 열고 `AgentUsage`를 `Applications` 폴더로 끌어다 놓으면 됩니다. 처음 열 때 macOS가 막으면 [아래 안내](#dmg로-배포)를 참고하세요.

## 처음 사용하기

설치한 뒤 한 번만 해 두면 됩니다. 토큰 사용량은 설정 없이 바로 보이고, **남은 한도**만 에이전트별로 준비가 필요합니다.

### 1. 앱 실행
- `/Applications/AgentUsage.app`을 열면 메뉴바에 ✨ 아이콘과 오늘 쓴 토큰 수가 나타납니다. 누르면 패널이 열립니다.
- 처음 열 때 macOS가 막으면 아래 [DMG로 배포](#dmg로-배포)의 "그래도 열기" 안내를 따르세요.
- 계속 쓰려면 패널 하단의 **"로그인 시 실행"**을 체크합니다.

### 2. Claude Code 남은 한도 연결 (상태줄 등록)
Claude Code는 남은 한도(5시간·주간)를 로그에 남기지 않고 **상태줄(statusline)** 명령에만 넘겨줍니다. 그래서 이 앱의 상태줄 명령을 Claude Code에 등록해야 한도가 보입니다.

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
- **Claude Code를 한 번 실행해야 한도가 처음 나타납니다.** Claude Code가 켜질 때·응답할 때 상태줄이 한도를 `~/.claude/agent-usage/rate-limits.json`에 저장하고, 앱은 이 파일이 바뀌는 즉시 패널에 반영합니다.
- Claude Code 화면 아래에 `Opus 5.5 | 5h 83% · 7d 67% 남음` 같은 상태줄이 생깁니다.
- Claude Code를 쓰지 않는 동안에는 마지막 값이 그대로 보입니다. (그동안 한도는 줄지 않으므로 틀린 값은 아닙니다. 초기화 시각이 지나면 앱이 100%로 표시합니다.) 다른 기기나 claude.ai 웹에서 쓴 사용량은 이 Mac에서 Claude Code를 다시 쓸 때 반영됩니다.
- 이미 다른 상태줄을 쓰고 있었다면 이 설정으로 바뀝니다. 되돌리려면 백업한 `settings.json.bak-날짜` 파일로 복원하세요.
- 앱을 `/Applications`가 아닌 곳에 두었다면 `command` 경로를 그 위치에 맞게 바꿉니다.

### 3. Gemini(Antigravity) 남은 한도
- 따로 설정할 것은 없습니다. Antigravity CLI(`agy`)에 로그인되어 있으면 앱이 5분마다(그리고 패널을 열 때) `agy usage`로 한도를 읽어 옵니다.
- Gemini 카드의 **"Antigravity의 Claude·GPT 모델"**은 agy 안에서 Claude·GPT 모델을 쓸 때 줄어드는 Antigravity 쪽 한도입니다. Claude Code 한도와는 별개입니다.

### 4. Codex 남은 한도
- 따로 설정할 것은 없습니다. Codex CLI를 한 번 쓰면 세션 로그에 한도가 기록되고 앱이 그 값을 보여 줍니다.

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
  - Codex: 가장 최근 세션 로그에 기록된 `rate_limits`
  - Claude Code: 상태줄 명령이 `~/.claude/agent-usage/rate-limits.json`에 남긴 `rate_limits` ([상태줄 등록 필요](#2-claude-code-남은-한도-연결-상태줄-등록))
- 차트 막대에 마우스를 올리면 그 시간·날짜의 합계와 에이전트별 토큰 수가 보입니다.
- 업데이트: 패널의 "업데이트 확인"을 누르면 GitHub 최신 릴리스를 확인하고, 새 버전이 있으면 "업데이트" 버튼으로 받아서 교체하고 다시 실행합니다. 자동으로 확인하거나 설치하지는 않습니다. (0.2.0부터 지원)
- 메뉴바에 오늘 사용한 전체 토큰 수가 표시되고 5분마다 갱신됩니다. 마지막으로 읽은 뒤 바뀐 파일만 다시 읽습니다.
- 합계 = 캐시 안 된 입력 + 출력 + 캐시 읽기 + 캐시 쓰기입니다. 추론 토큰은 출력에 들어 있습니다.
