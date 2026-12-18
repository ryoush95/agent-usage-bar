# AI 사용량 메뉴바 앱

Claude Code · Codex CLI · Gemini(Antigravity CLI, 기존 Gemini CLI)가 이 PC에 남긴 로컬 세션 로그를 읽어서 토큰 사용량을 macOS 메뉴바에 보여줍니다. 네트워크 요청은 보내지 않습니다.

## 요구 사항
- **Apple Silicon(M1 이상) Mac 전용**입니다. Intel Mac에서는 빌드되지 않습니다.
- macOS 13(Ventura) 이상
- Xcode Command Line Tools (`xcode-select --install`)

## 설치·실행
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

## 읽는 로그
| 에이전트 | 위치 |
|---|---|
| Claude Code | `~/.claude/projects`, `~/.config/claude/projects`, `$CLAUDE_CONFIG_DIR/projects` |
| Codex CLI | `$CODEX_HOME/sessions` (기본값 `~/.codex/sessions`) |
| Gemini | `~/.gemini/antigravity-cli/conversations/*.db` (Antigravity CLI), `~/.gemini/tmp/*/chats/*.json` (기존 Gemini CLI) |

- 메뉴바에 오늘 사용한 전체 토큰 수가 표시되고 5분마다 갱신됩니다. 마지막으로 읽은 뒤 바뀐 파일만 다시 읽습니다.
- 합계 = 캐시 안 된 입력 + 출력 + 캐시 읽기 + 캐시 쓰기입니다. 추론 토큰은 출력에 들어 있습니다.
