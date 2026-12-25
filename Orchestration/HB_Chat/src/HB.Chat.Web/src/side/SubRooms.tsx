import { useEffect, useRef, useState } from "react";
import type { RoomRow, SubRoomJson, SubRoomsJson } from "../api-types";
import { stateText } from "../rooms/RoomList";
import { shortTime } from "../shared/format";
import { inApp, roomPage } from "../shared/nav";
import { useAction } from "../shared/useAction";
import { useRoomJson } from "../shared/useRoomJson";
import type { Subscribe } from "./live";
import type { TabProps } from "./Runs";
import { emptyDraft, subRequest, SubPicker, usePicks, type SubChoice, type SubDraft } from "./SubPicker";

interface Props extends TabProps { rows: RoomRow[]; inWorktree: boolean; subscribe: Subscribe; onPick: (id: string) => void }

/** 하위 방 현황판과 더하기 · 빼기. 실행 상태는 방 목록 것을 그대로 쓰고, 브랜치 · 보고는 보일 때만 받는다. */
export function SubRooms({ room, shown, refresh, rows, inWorktree, subscribe, onPick }: Props) {
  const { data, error, reload } = useRoomJson<SubRoomsJson>(room, "SubRoomsJson", shown, refresh);
  const ids = rows.map((r) => r.id).sort().join();
  const got = data?.rooms.map((r) => r.id).sort().join();
  const mine = useRef(new Set<string>()); // 하위 방이 늘고 줄어도 구독은 그대로 — 모으던 신호를 버리지 않게
  useEffect(() => { mine.current = new Set([room, ...ids.split(","), ...(got ?? "").split(",")]); }, [room, ids, got]);
  useEffect(() => {
    if (!shown) return;
    let timer: ReturnType<typeof setTimeout> | undefined; // 방 신호는 잦아서 1초로 모은다
    const stop = subscribe((ev) => {
      if (ev.kind !== "rooms" || !ev.text || !mine.current.has(ev.text)) return;
      timer ??= setTimeout(() => { timer = undefined; reload(); }, 1000);
    });
    return () => { stop(); clearTimeout(timer); };
  }, [shown, subscribe, reload]);
  const stale = shown && got !== undefined && got !== ids; // 방 목록에서 하위 방이 늘거나 줄었다
  useEffect(() => { if (stale) reload(); }, [stale, ids, reload]);
  const act = useAction(room);
  const send = async (handler: string, fields?: Record<string, string>) => { if (await act.run(handler, fields)) reload(); };
  const waiting = data?.rooms.filter((r) => r.report && !r.report.delivered).length ?? 0;
  return (
    <div className="scroll">
      {error && <p className="error-line" role="alert">하위 방을 받지 못했어요 — {error}</p>}
      {!data && !error && <p className="muted">받는 중…</p>}
      {data && (
        <>
          {data.rooms.length === 0 && <p className="muted">하위 방이 없어요. 큰 일을 나눠 맡길 방을 더하면 이 방이 총괄 방이 돼요. 하위 방은 끝나거나 막히면 이 방에 보고해요.</p>}
          {data.rooms.length > 0 && <label className="dock-tools" title="끄면 보고가 와도 저절로 답하지 않아요. [지금 전하기]로 보내요">
            <span>보고가 오면 이 방이 이어서 답함</span>
            <input type="checkbox" role="switch" className="switch" checked={data.wake} disabled={act.busy} onChange={(e) => void send("SubWake", { on: String(e.target.checked) })} />
          </label>}
          {waiting > 0 && <div className="dock-tools"><span className="warn-text">전하지 않은 보고 {waiting}</span><button type="button" className="btn push" disabled={act.busy} onClick={() => void send("SubReports")}>지금 전하기</button></div>}
          <Adder room={room} shown={shown} inWorktree={inWorktree} onAdded={reload} />
          {act.error && <p className="error-line" role="alert">{act.error}</p>}
          <ul className="sub-rooms">{data.rooms.map((r) => <Sub key={r.id} r={r} row={rows.find((x) => x.id === r.id)} busy={act.busy} onPick={onPick} onRemove={() => void send("SubUnlink", { room: r.id })} />)}</ul>
        </>
      )}
    </div>
  );
}

/** [하위 방 더하기]와 고르는 칸. 하나를 더하면 닫혀 현황판에 바로 보인다. */
function Adder({ room, shown, inWorktree, onAdded }: { room: string; shown: boolean; inWorktree: boolean; onAdded: () => void }) {
  const [open, setOpen] = useState(false);
  const [draft, setDraft] = useState(emptyDraft); // 닫아도 쓰던 것은 남는다
  if (!open) return <div className="dock-tools"><button type="button" className="btn" onClick={() => setOpen(true)}>하위 방 더하기</button></div>;
  return <AddForm room={room} shown={shown} inWorktree={inWorktree} draft={draft} setDraft={setDraft} onAdded={onAdded} onClose={() => setOpen(false)} />;
}

function AddForm({ room, shown, inWorktree, draft, setDraft, onAdded, onClose }: { room: string; shown: boolean; inWorktree: boolean; draft: SubDraft; setDraft: (d: SubDraft) => void; onAdded: () => void; onClose: () => void }) {
  const list = usePicks(`lead=${room}`, shown);
  const act = useAction(room);
  const add = async (c: SubChoice) => {
    if (c.id && !confirm(`"${c.title}" 방을 이 방의 하위 방으로 넣을까요?\n방과 대화는 그대로예요. 끝나거나 막히면 이 방에 보고하고, 뺄 때까지 그 방에서는 새 방을 열 수 없어요.${c.willAsk ? "\n이 방처럼 그 방도 외부 요청 전에 묻게 돼요. 빼도 그대로예요." : ""}`)) return;
    if (!(await act.run(...subRequest(c)))) { list.reload(); return; }
    onClose();
    if (!c.id) setDraft(emptyDraft);
    onAdded();
  };
  return (
    <div className="sub-add">
      <div className="sub-top"><b className="cut">하위 방 더하기</b><button type="button" className="btn push" disabled={act.busy} onClick={onClose}>닫기</button></div>
      {act.error && <p className="error-line" role="alert">{act.error}</p>}
      <SubPicker list={list} draft={draft} setDraft={setDraft} busy={act.busy} newLabel="만들기" roomLabel="넣기" onAdd={(c) => void add(c)}
        note={inWorktree ? "이 방의 워크트리가 아니라 원래 폴더에서 시작해요." : undefined} />
    </div>
  );
}

function Sub({ r, row, busy, onPick, onRemove }: { r: SubRoomJson; row: RoomRow | undefined; busy: boolean; onPick: (id: string) => void; onRemove: () => void }) {
  const title = row?.title ?? r.title;
  const working = !!row && (row.activity !== "Idle" || row.background > 0);
  const remove = () => {
    const lost = r.report && !r.report.delivered ? "\n아직 전하지 않은 보고가 있어요. 빼면 전해지지 않아요." : "";
    if (confirm(`"${title}" 방을 하위 방에서 뺄까요?\n방과 대화는 그대로 남아요.${lost}`)) onRemove();
  };
  const state = (row && stateText(row)) || "쉼";
  const tone = row?.activity === "Approval" ? "warn-text" : state === "실패" ? "err" : row?.activity === "Busy" ? "ok" : "muted";
  return (
    <li data-sub={r.id}>
      <div className="sub-top"><b className="cut" title={title}>{title}</b><span className={tone}>{state}</span><a className="btn push" href={roomPage(r.id)} onClick={inApp(() => onPick(r.id))}>열기</a><button type="button" className="btn" disabled={busy || working} title={working ? "하던 일이 끝나면 뺄 수 있어요" : "하위 방에서 빼기 — 방과 대화는 남아요"} onClick={remove}>빼기</button></div>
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
