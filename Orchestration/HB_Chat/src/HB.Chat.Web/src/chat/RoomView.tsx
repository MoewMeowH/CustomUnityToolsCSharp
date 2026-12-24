import { useEffect, useEffectEvent, useReducer, useRef, useState } from "react";
import type { LiveEvent, RoomRow } from "../api-types";
import { CardView } from "../cards/ApprovalCard";
import { cardReducer } from "../cards/cards";
import { TrustLine } from "../cards/TrustLine";
import { WaitBar } from "../cards/WaitBar";
import { stateText } from "../rooms/RoomList";
import { useLive, useMedia } from "../shared/useLive";
import { Changes } from "../side/Changes";

interface RoomProps { room: string; row: RoomRow | undefined; missing: boolean; others: RoomRow[]; onPick: (id: string) => void; onList: () => void; onRooms: () => void; onTheme: () => void }

export function RoomView({ room, row, missing, others, onPick, onList, onRooms, onTheme }: RoomProps) {
  const [cards, dispatch] = useReducer(cardReducer, []);
  const [refresh, setRefresh] = useState(0);
  const [diffPath, setDiffPath] = useState<string | null>(null);
  const [trust, setTrust] = useState(false); // '이 턴 동안 묻지 않기'가 켜져 있다
  const staleTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  // 없는 방의 SSE는 404라 다시 붙어도 소용없다 — 방 목록 알림만 받는다 (휴지통에서 되살리면 돌아온다)
  const connection = useLive(missing ? "/events" : `/events/${room}`, (ev: LiveEvent) => {
    if (missing) { onRooms(); return; }
    dispatch({ type: "event", ev });
    if (ev.kind === "snapshot" || ev.kind === "trust") setTrust(ev.trust === true);
    if (ev.kind === "snapshot") {
      clearTimeout(staleTimer.current);
      staleTimer.current = setTimeout(() => dispatch({ type: "drop-stale" }), 1000);
      onTheme();
    }
    if (ev.kind === "snapshot" || ev.kind === "rooms") onRooms();
    if (ev.kind === "snapshot" || ev.kind === "end") setRefresh((n) => n + 1);
    if (ev.kind === "profiles") onTheme();
  });
  useEffect(() => () => clearTimeout(staleTimer.current), []);

  const narrow = useMedia("(max-width: 1120px)");
  const [dock, setDock] = useState({ narrow, open: !narrow });
  if (dock.narrow !== narrow) setDock({ narrow, open: !narrow }); // 너비 구간이 바뀌면 그 구간 기본으로
  const dockOpen = dock.open;
  const setDockOpen = (open: boolean) => setDock({ narrow, open });
  const onEscape = useEffectEvent((e: KeyboardEvent) => { if (e.key === "Escape" && narrow && dockOpen) setDockOpen(false); });
  useEffect(() => {
    const key = (e: KeyboardEvent) => onEscape(e);
    addEventListener("keydown", key);
    return () => removeEventListener("keydown", key);
  }, []);

  const waiting = cards.filter((c) => !c.done);
  const showCard = () => document.querySelector(`[data-card="${waiting[0]?.id}"]`)?.scrollIntoView({ block: "center", behavior: "smooth" });
  const title = row?.title ?? (missing ? "없는 방" : "…");
  useEffect(() => { document.title = `${waiting.length ? `(${waiting.length}) ` : ""}${title} · HB Chat`; }, [title, waiting.length]);
  // 카드가 방 목록보다 먼저 온다
  const state = waiting[0] ? (waiting[0].question ? "답 기다림" : "승인 기다림") : row ? stateText(row) : "";
  return (
    <>
      <main className="main">
        <header className="hdr">
          <button type="button" className="btn list-btn" onClick={onList}>방 목록</button>
          <div className="hdr-text">
            <h1 className="hdr-title" title={title}>{title}</h1>
            <div className={connection === "lost" ? "hdr-sub err" : waiting.length ? "hdr-sub warn" : "hdr-sub"} role="status">
              {connection === "lost" ? "연결 끊김 · 다시 시도 중" : state || (missing ? "" : "쉬는 중")}
            </div>
          </div>
          {waiting.length > 0 && <button type="button" className="wait-badge" onClick={showCard}>기다림 {waiting.length}</button>}
          {others[0] && (
            <button type="button" className="wait-badge other" title={others.map((r) => r.title).join(", ")} onClick={() => onPick(others[0]!.id)}>다른 방 {others.length}</button>
          )}
          <a className="btn" href={`/Room/${room}`} title="대화는 지금 화면에서">지금 화면</a>
          <button type="button" className={dockOpen ? "btn on" : "btn"} aria-expanded={dockOpen} onClick={() => setDockOpen(!dockOpen)}>변경</button>
        </header>
        <div className="feed">
          {trust && <TrustLine room={room} />}
          {missing ? <p className="empty">방을 찾지 못했습니다 — 지웠거나 주소가 틀렸습니다.</p>
            : waiting.length === 0 && <p className="empty">기다리는 카드가 없습니다. 승인 요청이나 질문이 오면 여기에 뜹니다.<br />대화는 <a href={`/Room/${room}`}>지금 화면</a>에서 봅니다.</p>}
          {cards.map((c) => <CardView key={c.id} room={room} card={c} onClose={(id) => dispatch({ type: "close", id })} />)}
        </div>
        <WaitBar waiting={waiting} onShow={showCard} />
      </main>
      {dockOpen && (
        <>
          <button type="button" className="shade dock" aria-label="변경 닫기" onClick={() => setDockOpen(false)} />
          <aside className={diffPath === null ? "dock-host" : "dock-host wide"} aria-label="변경">
            <div className="dock-head"><b>변경</b><button type="button" className="btn push" onClick={() => setDockOpen(false)}>닫기</button></div>
            <div className="dock-body"><Changes room={room} refresh={refresh} open={diffPath} onOpen={setDiffPath} /></div>
          </aside>
        </>
      )}
    </>
  );
}
