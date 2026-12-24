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
        ? <RoomView key={room} room={room} row={rooms?.find((r) => r.id === room)} missing={!!rooms && !rooms.some((r) => r.id === room)}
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
