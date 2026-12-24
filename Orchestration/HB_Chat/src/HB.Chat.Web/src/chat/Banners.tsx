import type { ChatJson } from "../api-types";
import { useAction } from "../shared/useAction";

/** 대화 맨 위 안내: 휴지통 · 갈래 · 앱 단계 · 카드 없이 도는 명령. */
export function Banners({ room, chat, onRestored }: { room: string; chat: ChatJson; onRestored: () => void }) {
  const { busy, error, run } = useAction(room);
  const app = chat.level === "App";
  return (
    <>
      {chat.trashDays != null && (
        <div className="banner warn">
          휴지통에 있는 방입니다 — {chat.trashDays}일 뒤 방 목록에서 완전히 지웁니다 (세션 기록은 남음). 말을 보내려면 되살리세요.{" "}
          <button type="button" className="btn" disabled={busy} onClick={() => void run("Restore").then((ok) => { if (ok) onRestored(); })}>되살리기</button>
          {error && <div className="error-line" role="alert">{error}</div>}
        </div>
      )}
      {chat.forkOf && (
        <div className="banner">
          갈래 방 — 첫 말을 보낼 때 원래 방(세션 <span className="mono">{chat.forkOf}</span>)의 <b>그때까지</b> 대화를 이어받습니다.
          {chat.forkSourceGrew && <div className="warn-line">원래 방이 이 갈래를 만든 뒤로 더 진행됐습니다 — 그 뒤 대화도 함께 이어받습니다.</div>}
        </div>
      )}
      {app && (
        <div className="banner">
          {chat.codex ? "Codex 앱 단계 — 작업 폴더 편집 · 샌드박스 안 명령은 묻지 않습니다. 샌드박스 밖 명령 · 작업 폴더 밖 쓰기 · 외부 에이전트 · 터미널은 카드로 묻습니다."
            : "앱 단계 — 편집 · 명령을 묻지 않고 실행합니다. 외부 에이전트 · 터미널 · 지휘자 브라우저만 카드로 묻습니다."}
        </div>
      )}
      {chat.level === "Command" && chat.inheritedRules.length > 0 && (
        <details className="banner" open>
          <summary>카드 없이 실행되는 명령 — 작업 폴더 설정 {chat.inheritedRules.length}개</summary>
          <p className="muted">작업 폴더 · 사용자 설정이 미리 허용 (이 앱에서는 못 지움 — 그 settings 파일에서):</p>
          <ul>{chat.inheritedRules.map((r) => <li key={`${r.source}\n${r.rule}`}><code className="mono">{r.rule}</code> <span className="muted">{r.source}</span></li>)}</ul>
        </details>
      )}
    </>
  );
}
