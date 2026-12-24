import { useCallback, useEffect, useState } from "react";
import { RoomView } from "./chat/RoomView";
import { RoomList } from "./rooms/RoomList";
import { useRooms } from "./rooms/useRooms";
import { getJson } from "./shared/api";
import { useLive } from "./shared/useLive";

const roomInUrl = () => /^\/v2\/room\/([^/]+)/.exec(location.pathname)?.[1] ?? null;

function useTheme() {
  const load = useCallback(() => {
    getJson<{ theme: string }>("/api/appearance").then((a) => { document.documentElement.dataset.theme = a.theme; }, () => { /* 기본 어두운 색 그대로 */ });
  }, []);
  useEffect(load, [load]);
  return load;
}

/** 회사 모드(표정 · 스티커 · 프로필 그림 숨김)는 브라우저에 저장된다 — 다른 창에서 바꿔도 따라간다. */
function useCompanyMode() {
  useEffect(() => {
    const apply = () => document.documentElement.classList.toggle("company", localStorage.getItem("hbchat.company") === "1");
    apply();
    addEventListener("storage", apply);
    return () => removeEventListener("storage", apply);
  }, []);
}

export function App() {
  const [room, setRoom] = useState(roomInUrl);
  const { rooms, error, load } = useRooms();
  const loadTheme = useTheme();
  useCompanyMode();
  const [listOpen, setListOpen] = useState(false); // 좁은 창에서만 쓴다 — 넓으면 늘 보인다
  useEffect(() => {
    const back = () => { setRoom(roomInUrl()); setReveal(null); };
    addEventListener("popstate", back);
    return () => removeEventListener("popstate", back);
  }, []);
  const [reveal, setReveal] = useState<{ line: number } | null>(null); // 검색에서 고른 말
  const pick = (id: string | null, line?: number) => {
    if (id !== room) history.pushState(null, "", id ? `/v2/room/${id}` : "/v2");
    setRoom(id);
    setReveal(line === undefined ? null : { line });
    setListOpen(false);
  };
  const toggleList = () => setListOpen((o) => !o);
  return (
    <div className={listOpen ? "app list-open" : "app"}>
      <RoomList rooms={rooms} error={error} current={room} onPick={pick} />
      {listOpen && <button type="button" className="shade list" aria-label="방 목록 닫기" onClick={() => setListOpen(false)} />}
      {room
        ? <RoomView key={room} room={room} row={rooms?.find((r) => r.id === room)} reveal={reveal} missing={!!rooms && !rooms.some((r) => r.id === room)}
            others={rooms?.filter((r) => r.activity === "Approval" && r.id !== room) ?? []} onPick={pick} onList={toggleList} onRooms={load} onTheme={loadTheme} />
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
