import type { SideRun } from "../api-types";
import type { Spot } from "../chat/Find";
import { shortTime } from "../shared/format";
import { useRoomJson } from "../shared/useRoomJson";
import { Opinions } from "./Opinions";

export interface TabProps { room: string; shown: boolean; refresh: number }
type Open = { id: string } | null;

/** 외부 실행 탭: 실행 목록 → 누르면 답과 판정을 나란히. */
export function Runs({ room, shown, refresh, open, onOpen, onGo }: TabProps & { open: Open; onOpen: (run: Open) => void; onGo: (spot: Spot) => void }) {
  const { data, error } = useRoomJson<SideRun[]>(room, "SideRunsJson", shown && open === null, refresh);
  return (
    <>
      <div className="scroll" hidden={open !== null}>
        {error && <p className="error-line" role="alert">외부 실행을 받지 못했어요 — {error}</p>}
        {!data && !error && <p className="muted">받는 중…</p>}
        {data?.length === 0 && <p className="muted">이 방에서 부른 외부 에이전트 실행(run_mode)이 없어요.</p>}
        <ul className="rows">
          {data?.map((r) => (
            <li key={r.runId}>
              <button type="button" className="link mono" title="답과 판정을 나란히 보기" onClick={() => onOpen({ id: r.runId })}>{r.mode}</button>
              <span className="muted">{shortTime(r.at)} · 응답 {r.replies}{r.errors > 0 && <> · <span className="err">실패 {r.errors}</span></>}</span>
              {r.link ? <a className="mono" href={r.link} target="_blank" rel="noopener" title="대시보드 실행 화면">{r.runId}</a> : <span className="mono muted">{r.runId}</span>}
            </li>
          ))}
        </ul>
      </div>
      {open && <Opinions key={open.id} room={room} run={open.id} shown={shown} refresh={refresh} onBack={() => onOpen(null)} onGo={onGo} />}
    </>
  );
}
