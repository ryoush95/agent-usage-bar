# AI 사용량 메뉴바 앱

Claude Code · Codex CLI · Gemini(Antigravity CLI, 기존 Gemini CLI)가 이 PC에 남긴 로컬 세션 로그를 읽어서 토큰 사용량을 macOS 메뉴바에 보여줍니다. 네트워크 요청은 보내지 않습니다.

## 빌드·실행
    ./build.sh
    open build/AgentUsage.app
    # /Applications 로 옮겨두고 패널의 "로그인 시 실행"을 켜면 로그인할 때 자동으로 실행됩니다

터미널에서 집계만 볼 때: `build/AgentUsage.app/Contents/MacOS/AgentUsage --dump`

## 읽는 로그
| 에이전트 | 위치 |
|---|---|
| Claude Code | `~/.claude/projects`, `~/.config/claude/projects`, `$CLAUDE_CONFIG_DIR/projects` |
| Codex CLI | `$CODEX_HOME/sessions` (기본값 `~/.codex/sessions`) |
| Gemini | `~/.gemini/antigravity-cli/conversations/*.db` (Antigravity CLI), `~/.gemini/tmp/*/chats/*.json` (기존 Gemini CLI) |

- 메뉴바에 오늘 사용한 전체 토큰 수가 표시되고 5분마다 갱신됩니다. 마지막으로 읽은 뒤 바뀐 파일만 다시 읽습니다.
- 합계 = 캐시 안 된 입력 + 출력 + 캐시 읽기 + 캐시 쓰기입니다. 추론 토큰은 출력에 들어 있습니다.
