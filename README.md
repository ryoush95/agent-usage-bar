# AI 사용량 메뉴바 앱

Claude Code · Codex CLI · Gemini(Antigravity CLI, 기존 Gemini CLI)가 이 PC에 남긴 로컬 세션 로그를 읽어서 토큰 사용량을 macOS 메뉴바에 보여줍니다. 네트워크 요청은 보내지 않습니다.

**[⬇ AgentUsage.dmg 다운로드](https://github.com/ryoush95/agent-usage-bar/releases/latest/download/AgentUsage.dmg)** (Apple Silicon Mac, macOS 13 이상) · [모든 릴리스](https://github.com/ryoush95/agent-usage-bar/releases)

DMG를 열고 `AgentUsage`를 `Applications` 폴더로 끌어다 놓으면 됩니다. 처음 열 때 macOS가 막으면 [아래 안내](#dmg로-배포)를 참고하세요.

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

- 메뉴바에 오늘 사용한 전체 토큰 수가 표시되고 5분마다 갱신됩니다. 마지막으로 읽은 뒤 바뀐 파일만 다시 읽습니다.
- 합계 = 캐시 안 된 입력 + 출력 + 캐시 읽기 + 캐시 쓰기입니다. 추론 토큰은 출력에 들어 있습니다.
