import { useCallback, useEffect, useEffectEvent, useReducer, useRef, useState } from "react";
import { errorText, getJson, post } from "./api";
import type { LiveEvent, RoomRow } from "./api-types";
import { CardView } from "./ApprovalCard";
import { cardReducer } from "./cards";
import { Changes } from "./Changes";
import { RoomList, stateText } from "./RoomList";
import { useLive, useMedia } from "./useLive";

const roomInUrl = () => /^\/v2\/room\/([^/]+)/.exec(location.pathname)?.[1] ?? null;

function useTheme() {
  const load = useCallback(() => {
    getJson<{ theme: string }>("/api/appearance").then((a) => { document.documentElement.dataset.theme = a.theme; }, () => { /* 기본 어두운 색 그대로 */ });
  }, []);
  useEffect(load, [load]);
  return load;
}

/** 방 목록. 열 때 한 번 받고(없는 방이면 방 SSE가 붙지 않아 신호가 없다), 신호가 몰려 와도 0.3초에 한 번만 다시 받는다. */
function useRooms() {
  const [rooms, setRooms] = useState<RoomRow[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const load = useCallback(() => {
    timer.current ??= setTimeout(() => {
      timer.current = null;
      getJson<RoomRow[]>("/api/rooms").then((r) => { setRooms(r); setError(null); }, (e: unknown) => setError(errorText(e)));
    }, 300);
  }, []);
  useEffect(() => {
    load();
    return () => { if (timer.current) clearTimeout(timer.current); timer.current = null; };
  }, [load]);
  return { rooms, error, load };
}

export function App() {
  const [room, setRoom] = useState(roomInUrl);
  const { rooms, error, load } = useRooms();
  const loadTheme = useTheme();
  const [listOpen, setListOpen] = useState(false); // 좁은 창에서만 쓴다 — 넓으면 늘 보인다
  useEffect(() => {
    const back = () => setRoom(roomInUrl());
    addEventListener("popstate", back);
    return () => removeEventListener("popstate", back);
  }, []);
  const pick = (id: string) => {
    if (id !== room) history.pushState(null, "", `/v2/room/${id}`);
    setRoom(id);
    setListOpen(false);
  };
  const toggleList = () => setListOpen((o) => !o);
  return (
    <div className={listOpen ? "app list-open" : "app"}>
      <RoomList rooms={rooms} error={error} current={room} onPick={pick} />
      {listOpen && <button type="button" className="shade list" aria-label="방 목록 닫기" onClick={() => setListOpen(false)} />}
      {room
        ? <RoomView key={room} room={room} row={rooms?.find((r) => r.id === room)} missing={!!rooms && !rooms.some((r) => r.id === room)} onList={toggleList} onRooms={load} onTheme={loadTheme} />
        : <NoRoom onList={toggleList} onRooms={load} />}
    </div>
  );
}

function NoRoom({ onList, onRooms }: { onList: () => void; onRooms: () => void }) {
  useLive("/events", onRooms);
  return (
    <main className="main">
      <header className="hdr"><button type="button" className="btn list-btn" onClick={onList}>방 목록</button><div className="hdr-title">방을 고르세요</div></header>
    </main>
  );
}

interface RoomProps { room: string; row: RoomRow | undefined; missing: boolean; onList: () => void; onRooms: () => void; onTheme: () => void }

function RoomView({ room, row, missing, onList, onRooms, onTheme }: RoomProps) {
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
          <a className="btn" href={`/Room/${room}`} title="대화 · 질문 카드 · 모델 선택은 지금 화면에서">지금 화면</a>
          <button type="button" className={dockOpen ? "btn on" : "btn"} aria-expanded={dockOpen} onClick={() => setDockOpen(!dockOpen)}>변경</button>
        </header>
        <div className="feed">
          {trust && <TrustLine room={room} />}
          {missing ? <p className="empty">방을 찾지 못했습니다 — 지웠거나 주소가 틀렸습니다.</p>
            : waiting.length === 0 && <p className="empty">기다리는 승인이 없습니다. 승인 요청이 오면 여기에 뜹니다.<br />대화는 <a href={`/Room/${room}`}>지금 화면</a>에서 봅니다.</p>}
          {cards.map((c) => <CardView key={c.id} room={room} card={c} onClose={(id) => dispatch({ type: "close", id })} />)}
        </div>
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

/** 이 턴은 명령 카드가 뜨지 않는다는 표시와 끄기. 꺼지면 서버가 trust 알림을 보내 사라진다. */
function TrustLine({ room }: { room: string }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const off = async () => {
    setBusy(true);
    setError(null);
    try {
      await post(room, "TrustOff", {});
    } catch (e) {
      setBusy(false);
      setError(errorText(e));
    }
  };
  return (
    <div className="trust-line warn-line" role="status">
      <span>이 턴은 명령을 묻지 않습니다</span>
      <button type="button" className="btn" disabled={busy} onClick={() => void off()}>끄기</button>
      {error && <span className="error-line" role="alert">{error}</span>}
    </div>
  );
}
