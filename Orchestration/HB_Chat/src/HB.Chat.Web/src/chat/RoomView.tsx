import { useCallback, useEffect, useEffectEvent, useReducer, useRef, useState } from "react";
import type { LiveEvent, RoomRow } from "../api-types";
import { CardView } from "../cards/ApprovalCard";
import { cardReducer } from "../cards/cards";
import { TrustLine } from "../cards/TrustLine";
import { useOffscreen, WaitBar } from "../cards/WaitBar";
import { stateText } from "../rooms/RoomList";
import { useLive, useMedia } from "../shared/useLive";
import { Dock } from "../side/Dock";
import { noSideLive, sideLiveReducer, type Subscribe } from "../side/live";

const dockKey = "hbchat.side"; // 곁칸 열림 — 넓은 창에서만 기억한다 (좁으면 대화를 덮으므로 닫힌 채 시작)

interface RoomProps { room: string; row: RoomRow | undefined; missing: boolean; others: RoomRow[]; onPick: (id: string) => void; onList: () => void; onRooms: () => void; onTheme: () => void }

export function RoomView({ room, row, missing, others, onPick, onList, onRooms, onTheme }: RoomProps) {
  const [cards, dispatch] = useReducer(cardReducer, []);
  const [side, sideDispatch] = useReducer(sideLiveReducer, noSideLive);
  const [refresh, setRefresh] = useState(0); // 바뀌면 곁칸의 보이는 탭이 다시 받는다
  const [trust, setTrust] = useState(false); // '이 턴 동안 묻지 않기'가 켜져 있다
  const staleTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  const [listeners] = useState(() => new Set<(ev: LiveEvent) => void>());
  const subscribe = useCallback<Subscribe>((f) => { listeners.add(f); return () => { listeners.delete(f); }; }, [listeners]);
  // 없는 방의 SSE는 404라 다시 붙어도 소용없다 — 방 목록 알림만 받는다 (휴지통에서 되살리면 돌아온다)
  const connection = useLive(missing ? "/events" : `/events/${room}`, (ev: LiveEvent) => {
    if (missing) { onRooms(); return; }
    dispatch({ type: "event", ev });
    sideDispatch(ev);
    listeners.forEach((f) => f(ev));
    if (ev.kind === "snapshot" || ev.kind === "trust") setTrust(ev.trust === true);
    if (ev.kind === "snapshot") {
      clearTimeout(staleTimer.current);
      staleTimer.current = setTimeout(() => dispatch({ type: "drop-stale" }), 1000);
      onTheme();
    }
    if (ev.kind === "snapshot" || ev.kind === "rooms") onRooms();
    if (["snapshot", "end", "mcp", "profiles"].includes(ev.kind)) setRefresh((n) => n + 1);
    if (ev.kind === "profiles") onTheme();
  });
  useEffect(() => () => clearTimeout(staleTimer.current), []);

  const narrow = useMedia("(max-width: 1120px)");
  const startOpen = () => !narrow && localStorage.getItem(dockKey) !== "0";
  const [dock, setDock] = useState(() => ({ narrow, open: startOpen() }));
  if (dock.narrow !== narrow) setDock({ narrow, open: startOpen() }); // 너비 구간이 바뀌면 그 구간 기본으로
  const dockOpen = dock.open && !missing;
  const setDockOpen = (open: boolean) => {
    setDock({ narrow, open });
    if (!narrow) localStorage.setItem(dockKey, open ? "1" : "0");
  };
  const dockButton = useRef<HTMLButtonElement>(null);
  const closeDock = () => { setDockOpen(false); dockButton.current?.focus(); };
  const onEscape = useEffectEvent((e: KeyboardEvent) => {
    if (e.key !== "Escape" || e.isComposing || !dockOpen || document.querySelector("dialog[open]")) return;
    const at = e.target instanceof Element ? e.target : null;
    if (at?.closest(".term-host")) return; // 터미널 속 프로그램의 Esc
    if (narrow || at?.closest(".dock-host")) closeDock();
  });
  useEffect(() => {
    const key = (e: KeyboardEvent) => onEscape(e);
    addEventListener("keydown", key);
    return () => removeEventListener("keydown", key);
  }, []);

  const waiting = cards.filter((c) => !c.done);
  const offscreen = useOffscreen(waiting);
  const showCard = () => document.querySelector(`[data-card="${(offscreen[0] ?? waiting[0])?.id}"]`)?.scrollIntoView({ block: "center", behavior: "smooth" });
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
          {!missing && <button type="button" ref={dockButton} className={dockOpen ? "btn on dock-btn" : "btn dock-btn"} aria-expanded={dockOpen} onClick={() => setDockOpen(!dockOpen)}>곁칸</button>}
        </header>
        <div className="feed">
          {trust && <TrustLine room={room} />}
          {missing ? <p className="empty">방을 찾지 못했습니다 — 지웠거나 주소가 틀렸습니다.</p>
            : waiting.length === 0 && <p className="empty">기다리는 카드가 없습니다. 승인 요청이나 질문이 오면 여기에 뜹니다.<br />대화는 <a href={`/Room/${room}`}>지금 화면</a>에서 봅니다.</p>}
          {cards.map((c) => <CardView key={c.id} room={room} card={c} onClose={(id) => dispatch({ type: "close", id })} />)}
        </div>
        <WaitBar waiting={waiting} offscreen={offscreen} onShow={showCard} />
      </main>
      {dockOpen && <button type="button" className="shade dock" aria-label="곁칸 닫기" onClick={closeDock} />}
      {!missing && <Dock room={room} open={dockOpen} refresh={refresh} live={side} subscribe={subscribe} onClose={closeDock} />}
    </>
  );
}
