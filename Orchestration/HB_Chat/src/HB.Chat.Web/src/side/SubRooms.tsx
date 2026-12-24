import { useEffect } from "react";
import type { RoomRow, SubRoomJson, SubRoomsJson } from "../api-types";
import { stateText } from "../rooms/RoomList";
import { shortTime } from "../shared/format";
import { inApp } from "../shared/nav";
import { useAction } from "../shared/useAction";
import { useRoomJson } from "../shared/useRoomJson";
import type { Subscribe } from "./live";
import type { TabProps } from "./Runs";

interface Props extends TabProps { rows: RoomRow[]; subscribe: Subscribe; onPick: (id: string) => void }

/** 총괄 방의 하위 방 현황판. 실행 상태는 방 목록 것을 그대로 쓰고, 브랜치 · 보고는 보일 때만 받는다. */
export function SubRooms({ room, shown, refresh, rows, subscribe, onPick }: Props) {
  const { data, error, reload } = useRoomJson<SubRoomsJson>(room, "SubRoomsJson", shown, refresh);
  const ids = rows.map((r) => r.id).sort().join(); // 목록 차례만 바뀌면 다시 구독하지 않는다
  useEffect(() => {
    if (!shown) return;
    const mine = new Set([room, ...ids.split(",")]);
    let timer: ReturnType<typeof setTimeout> | undefined; // 방 신호는 잦아서 1초로 모은다
    const stop = subscribe((ev) => {
      if (ev.kind !== "rooms" || !ev.text || !mine.has(ev.text)) return;
      timer ??= setTimeout(() => { timer = undefined; reload(); }, 1000);
    });
    return () => { stop(); clearTimeout(timer); };
  }, [shown, room, ids, subscribe, reload]);
  const act = useAction(room);
  const send = async (handler: string, fields?: Record<string, string>) => { if (await act.run(handler, fields)) reload(); };
  const waiting = data?.rooms.filter((r) => r.report && !r.report.delivered).length ?? 0;
  return (
    <div className="scroll">
      {error && <p className="error-line" role="alert">하위 방을 받지 못했습니다 — {error}</p>}
      {!data && !error && <p className="muted">받는 중…</p>}
      {data && (
        <>
          <label className="dock-tools" title="끄면 보고가 와도 이 방이 저절로 답하지 않습니다 — [지금 전하기]로 직접 보냅니다">
            <span>보고가 오면 이 방이 이어서 답함</span>
            <input type="checkbox" role="switch" className="switch" checked={data.wake} disabled={act.busy} onChange={(e) => void send("SubWake", { on: String(e.target.checked) })} />
          </label>
          {waiting > 0 && <div className="dock-tools"><span className="warn-text">전하지 않은 보고 {waiting}</span><button type="button" className="btn push" disabled={act.busy} onClick={() => void send("SubReports")}>지금 전하기</button></div>}
          {act.error && <p className="error-line" role="alert">{act.error}</p>}
          <ul className="sub-rooms">{data.rooms.map((r) => <Sub key={r.id} r={r} row={rows.find((x) => x.id === r.id)} onPick={onPick} />)}</ul>
        </>
      )}
    </div>
  );
}

function Sub({ r, row, onPick }: { r: SubRoomJson; row: RoomRow | undefined; onPick: (id: string) => void }) {
  const state = (row && stateText(row)) || "쉼";
  const tone = row?.activity === "Approval" ? "warn-text" : state === "실패" ? "err" : row?.activity === "Busy" ? "ok" : "muted";
  return (
    <li data-sub={r.id}>
      <div className="sub-top"><b className="cut" title={row?.title ?? r.title}>{row?.title ?? r.title}</b><span className={tone}>{state}</span><a className="btn push" href={`/v2/room/${r.id}`} onClick={inApp(() => onPick(r.id))}>열기</a></div>
      <div className="muted">
        {r.levelName}
        {r.branch && <> · <span className="mono">{r.branch}</span> · {r.ahead == null ? "커밋 수를 읽지 못함" : r.ahead ? `커밋 ${r.ahead}개` : "커밋 없음"}</>}
      </div>
      {row?.statusLine && <div className={row.needsYou ? "warn-text" : undefined}>{row.needsYou && "할 일: "}{row.statusLine}</div>}
      {r.report
        ? <details><summary><span className={r.report.blocked ? "warn-text" : undefined}>보고 · {r.report.kind}</span> <span className="muted">{shortTime(r.report.at)} · {r.report.delivered ? "전함" : "아직 전하지 않음"}</span></summary><pre>{r.report.text}</pre></details>
        : <div className="muted">아직 보고 없음</div>}
    </li>
  );
}
