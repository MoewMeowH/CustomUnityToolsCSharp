import { useCallback, useEffect, useEffectEvent, useRef, useState, type ReactNode } from "react";
import { RoomView } from "./chat/RoomView";
import { NewRoom } from "./home/NewRoom";
import { Trash } from "./home/Trash";
import { RoomList } from "./rooms/RoomList";
import { RoomsContext, useRooms } from "./rooms/useRooms";
import { Settings } from "./settings/Settings";
import { getJson } from "./shared/api";
import { mini, roomPage, type Go } from "./shared/nav";
import { useStoredFlag } from "./shared/stored";
import { useLive, useMedia } from "./shared/useLive";

type Place = { view: "home" | "trash" | "settings"; room: null; hash: string } | { view: "room"; room: string; hash: string };

function placeInUrl(): Place {
  const room = /^\/Room\/([^/]+)/i.exec(location.pathname)?.[1];
  const { hash } = location;
  if (room) return { view: "room", room, hash };
  const trash = ["1", "true"].includes(new URLSearchParams(location.search).get("trash") ?? "");
  return { view: /^\/Settings\/?$/i.test(location.pathname) ? "settings" : trash ? "trash" : "home", room: null, hash };
}

/** 테마. load는 바로, soon은 방 신호처럼 몰려 오는 때에 0.3초에 한 번만 다시 읽는다. */
function useTheme() {
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const seq = useRef(0);
  const shown = useRef(0); // 지금 보이는 답이 몇 번째 요청의 것인가 — 늦게 온 옛 답이 덮지 않게
  const load = useCallback(() => {
    const mine = ++seq.current;
    getJson<{ theme: string }>("/api/appearance").then((a) => { if (mine > shown.current) { shown.current = mine; document.documentElement.dataset.theme = a.theme; } }, () => { /* 기본 어두운 색 그대로 */ });
  }, []);
  const soon = useCallback(() => { timer.current ??= setTimeout(() => { timer.current = null; load(); }, 300); }, [load]);
  useEffect(() => {
    load();
    return () => { if (timer.current) clearTimeout(timer.current); timer.current = null; };
  }, [load]);
  return { load, soon };
}

export function App() {
  const [place, setPlace] = useState(placeInUrl);
  const { room } = place;
  const { rooms, error, side, limits, load } = useRooms();
  const { load: loadTheme, soon: themeSoon } = useTheme();
  const [company, setCompany] = useStoredFlag("hbchat.company", false); // 표정 · 스티커 · 프로필 그림 숨김
  useEffect(() => { document.documentElement.classList.toggle("company", company); }, [company]);

  const narrow = useMedia("(max-width: 760px)");
  const [listOpen, setListOpen] = useState(false); // 좁은 창: 목록이 겹쳐 열린다
  const [listShown, setListShown] = useStoredFlag("hbchat.rooms", true); // 넓은 창: 접을 수 있다 (Ctrl+B)
  const search = useRef<HTMLInputElement>(null);
  const showList = (show: boolean) => {
    const at = document.activeElement;
    if (narrow) setListOpen(show); else setListShown(show);
    // 사라진 단추에 초점이 남지 않게만 옮긴다 — 입력칸에서 Ctrl+B를 누른 경우는 그대로
    if (at?.closest(".sidebar, .list-btn")) requestAnimationFrame(() => (show ? search.current : document.querySelector<HTMLElement>(".list-btn"))?.focus());
  };
  const onKey = useEffectEvent((e: KeyboardEvent) => {
    if (mini || e.code !== "KeyB" || !e.ctrlKey || e.shiftKey || e.altKey || e.metaKey || narrow) return; // 한글 입력 중에도 되게 code로
    if (e.target instanceof Element && e.target.closest(".term-host")) return; // 터미널 속 프로그램의 입력
    e.preventDefault();
    if (!e.repeat) showList(!listShown);
  });
  useEffect(() => {
    const key = (e: KeyboardEvent) => onKey(e);
    addEventListener("keydown", key);
    return () => removeEventListener("keydown", key);
  }, []);

  const [reveal, setReveal] = useState<{ line: number } | null>(null); // 검색에서 고른 말
  useEffect(() => {
    const back = () => { setPlace(placeInUrl()); setReveal(null); setListOpen(false); };
    addEventListener("popstate", back); // 주소의 #만 바뀌어도 온다
    return () => removeEventListener("popstate", back);
  }, []);
  const go: Go = (url) => {
    if (url !== location.pathname + location.search + location.hash) history.pushState(null, "", url);
    setPlace(placeInUrl());
    setReveal(null);
    setListOpen(false);
  };
  const pick = (id: string | null, line?: number) => {
    go(id ? roomPage(id) : "/");
    if (line !== undefined) setReveal({ line });
  };
  const onList = () => showList(narrow ? !listOpen : true);
  const page = { onList, onRooms: load, onTheme: themeSoon };
  return (
    <div className={`app${mini ? " mini" : ""}${listOpen ? " list-open" : ""}${listShown ? "" : " rooms-hidden"}`}>
      {!mini && <RoomList rooms={rooms} error={error} side={side} limits={limits} current={room}
        company={company} onCompany={setCompany} search={search} onPick={pick} onHide={() => showList(false)} onReload={load} go={go} />}
      {listOpen && <button type="button" className="shade list" aria-label="방 목록 닫기" onClick={() => setListOpen(false)} />}
      <RoomsContext value={rooms}>{place.view === "room"
        ? <RoomView key={place.room} room={place.room} row={rooms?.find((r) => r.id === room)} reveal={reveal} missing={!!rooms && !rooms.some((r) => r.id === room)}
            others={rooms?.filter((r) => r.activity === "Approval" && r.id !== room) ?? []} subs={rooms?.filter((r) => r.lead === room) ?? []} onPick={pick} onList={onList} onRooms={load} onTheme={loadTheme} />
        : place.view === "trash" ? <Page title="휴지통" {...page}><Trash count={side?.trash} onPick={pick} onRooms={load} go={go} /></Page>
        : place.view === "settings" ? <Page title="설정" {...page}><Settings place={place} warn={!!side?.cliBanner} onTheme={loadTheme} go={go} /></Page>
        : <Page title="새 방" {...page}><NewRoom onPick={pick} go={go} /></Page>}</RoomsContext>
    </div>
  );
}

/** 방이 아닌 화면의 틀. 방 SSE가 없으니 앱 전체 알림에 붙는다. */
function Page({ title, onList, onRooms, onTheme, children }: { title: string; onList: () => void; onRooms: () => void; onTheme: () => void; children: ReactNode }) {
  useLive("/events", () => { onRooms(); onTheme(); }); // 테마가 바뀐 것도 방 신호로 온다
  useEffect(() => { document.title = `${title} · HB Chat`; }, [title]);
  return (
    <main className="main">
      <header className="hdr"><button type="button" className="btn list-btn" onClick={onList}>방 목록</button><h1 className="hdr-title">{title}</h1></header>
      <div className="page"><div className="page-in">{children}</div></div>
    </main>
  );
}
