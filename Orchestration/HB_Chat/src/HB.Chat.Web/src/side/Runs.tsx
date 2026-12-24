import type { SideRun } from "../api-types";
import { shortTime } from "../shared/format";
import { useRoomJson } from "../shared/useRoomJson";

export interface TabProps { room: string; shown: boolean; refresh: number }

export function Runs({ room, shown, refresh }: TabProps) {
  const { data, error } = useRoomJson<SideRun[]>(room, "SideRunsJson", shown, refresh);
  return (
    <div className="scroll">
      {error && <p className="error-line" role="alert">외부 실행을 받지 못했습니다 — {error}</p>}
      {!data && !error && <p className="muted">받는 중…</p>}
      {data?.length === 0 && <p className="muted">이 방에서 부른 외부 에이전트 실행(run_mode)이 없습니다.</p>}
      <ul className="rows">
        {data?.map((r) => (
          <li key={r.runId}>
            <span className="mono">{r.mode}</span>
            <span className="muted">{shortTime(r.at)} · 응답 {r.replies}{r.errors > 0 && <> · <span className="err">실패 {r.errors}</span></>}</span>
            {r.link ? <a className="mono" href={r.link} target="_blank" rel="noopener" title="대시보드 실행 화면">{r.runId}</a> : <span className="mono muted">{r.runId}</span>}
          </li>
        ))}
      </ul>
    </div>
  );
}
