import { useCallback, useEffect, useEffectEvent, useReducer, useRef, useState } from "react";
import type { ChatJson, LiveEvent, RoomRow } from "../api-types";
import { cardReducer } from "../cards/cards";
import { useOffscreen, WaitBar } from "../cards/WaitBar";
import { stateText } from "../rooms/RoomList";
import { post } from "../shared/api";
import { mini } from "../shared/nav";
import { useLive, useMedia } from "../shared/useLive";
import { useRoomJson } from "../shared/useRoomJson";
import { Dock } from "../side/Dock";
import { noSideLive, sideLiveReducer, type AskRest, type Subscribe } from "../side/live";
import { useRepoPeers } from "../side/useRepoPeers";
import { Banners } from "./Banners";
import { Composer, type ComposerHandle } from "./Composer";
import { giveBack } from "./draft";
import type { FileAt } from "./fileRefs";
import { Find, type Spot } from "./Find";
import { Header, MiniHeader } from "./Header";
import { InsertContext } from "./insert";
import { ChatStore } from "./store";
import { Talk, useChat } from "./Talk";

const dockKey = "hbchat.side"; // 곁칸 열림 — 넓은 창에서만 기억한다 (좁으면 대화를 덮으므로 닫힌 채 시작)

interface RoomProps {
  room: string; row: RoomRow | undefined; missing: boolean; others: RoomRow[]; subs: RoomRow[]; reveal: { line: number } | null;
  onPick: (id: string | null) => void; onList: () => void; onRooms: () => void; onTheme: () => void;
}

export function RoomView({ room, row, missing, others, subs, reveal, onPick, onList, onRooms, onTheme }: RoomProps) {
  const [store] = useState(() => new ChatStore(room));
  const [ready, setReady] = useState(false);
  const [cards, dispatch] = useReducer(cardReducer, []);
  const [side, sideDispatch] = useReducer(sideLiveReducer, noSideLive);
  const [refresh, setRefresh] = useState(0); // 바뀌면 방 정보 · 명령 목록과 곁칸의 보이는 탭이 다시 받는다
  const { data: chat, error: chatError, setData: setChat, reload: reloadInfo } = useRoomJson<ChatJson>(room, "ChatJson", true, refresh);
  const gone = missing && !chat && !!chatError; // 목록에 없어도 휴지통에 있는 방 · 방금 만든 방은 열린다
  const [trust, setTrust] = useState(false); // '이 턴 동안 묻지 않기'가 켜져 있다
  const staleTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  const infoTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  const composer = useRef<ComposerHandle>(null);
  const [listeners] = useState(() => new Set<(ev: LiveEvent) => void>());
  const subscribe = useCallback<Subscribe>((f) => { listeners.add(f); return () => { listeners.delete(f); }; }, [listeners]);
  const [spot, setSpot] = useState<{ from: typeof reveal; to: Spot | null }>({ from: reveal, to: reveal }); // 전체 검색과 방 안 찾기 중 나중에 고른 말
  if (spot.from !== reveal) setSpot({ from: reveal, to: reveal });
  const [finding, setFinding] = useState(0); // 0이면 닫힘. Ctrl+F를 누를 때마다 는다
  const closeFind = () => { setFinding(0); setSpot({ from: reveal, to: null }); composer.current?.focus(); };
  const patchChat = (saved: Partial<ChatJson>) => setChat((c) => c && { ...c, ...saved });
  const reloadChat = () => setRefresh((n) => n + 1);

  useEffect(() => {
    store.open();
    store.onReturned = (prompt, id) => {
      if (giveBack(room, prompt) && id) post(room, "DropUnsent", { queued: id }).catch(() => { /* 목록에도 남는다 — 거기서 지울 수 있다 */ });
    };
    void store.load().then(() => setReady(true));
    return () => store.close();
  }, [store, room]);
  // 없는 방의 SSE는 404라 다시 붙어도 소용없다 — 방 목록 알림만 받는다. 기록을 먼저 받고 붙어야 그 사이의 말이 빠지지 않는다
  const connection = useLive(gone ? "/events" : ready && (chat || !missing) ? `/events/${room}` : null, (ev: LiveEvent) => {
    if (gone) { onRooms(); return; }
    if (ev.kind === "approval-done" && ev.text === "허용" && cards.some((c) => c.id === ev.approval?.id && c.approval?.plan)) patchChat({ planNext: { on: false } }); // 서버도 끈다
    dispatch({ type: "event", ev });
    sideDispatch(ev);
    store.push(ev);
    listeners.forEach((f) => f(ev));
    if (ev.kind === "snapshot" || ev.kind === "trust") setTrust(ev.trust === true);
    if (ev.kind === "snapshot") {
      clearTimeout(staleTimer.current);
      staleTimer.current = setTimeout(() => dispatch({ type: "drop-stale" }), 1000);
      onTheme();
    }
    if (ev.kind === "snapshot" || ev.kind === "rooms") onRooms();
    if (ev.kind === "rooms" && ev.text === room) { // 다른 창에서 스위치 · 이름을 바꿨을 수 있다. 턴 중에는 자주 와서 모아 받는다
      clearTimeout(infoTimer.current);
      infoTimer.current = setTimeout(reloadInfo, 300);
    }
    if (["snapshot", "end", "mcp", "profiles", "reload"].includes(ev.kind)) reloadChat();
    if (ev.kind === "profiles") {
      onTheme();
      store.refresh();
    }
  });
  useEffect(() => () => { clearTimeout(staleTimer.current); clearTimeout(infoTimer.current); }, []);

  const narrow = useMedia("(max-width: 1120px)"); // 곁칸이 대화 위에 겹친다
  const railHides = useMedia("(max-width: 760px)");
  const startOpen = () => !narrow && localStorage.getItem(dockKey) !== "0";
  const [dock, setDock] = useState(() => ({ narrow, open: startOpen() }));
  if (dock.narrow !== narrow) setDock({ narrow, open: startOpen() }); // 너비 구간이 바뀌면 그 구간 기본으로
  const dockOpen = dock.open && !gone && !mini;
  const setDockOpen = (open: boolean) => {
    setDock({ narrow, open });
    if (!narrow) localStorage.setItem(dockKey, open ? "1" : "0");
  };
  const [file, setFile] = useState<FileAt | null>(null); // 대화에서 누른 파일 — 곁칸 문서 탭에
  const openFile = (at: FileAt) => { setFile(at); if (!mini) setDockOpen(true); };
  const [run, setRun] = useState<{ id: string } | null>(null); // 곁칸에서 나란히 볼 외부 실행
  const openRun = (id: string) => { setRun({ id }); setDockOpen(true); };
  const goTo = (to: Spot) => {
    if (narrow) setDockOpen(false); // 좁으면 곁칸이 대화를 덮는다
    setSpot({ from: reveal, to });
  };
  const openFind = () => {
    if (narrow) setDockOpen(false); // 좁으면 곁칸이 띠를 덮는다
    setFinding((n) => n + 1);
  };
  const dockButton = useRef<HTMLButtonElement>(null);
  const closeDock = () => { setDockOpen(false); dockButton.current?.focus(); };
  const onEscape = useEffectEvent((e: KeyboardEvent) => {
    if (e.key !== "Escape" || e.isComposing || !dockOpen || document.querySelector("dialog[open]")) return;
    const at = e.target instanceof Element ? e.target : null;
    if (at?.closest(".term-host")) return; // 터미널 속 프로그램의 Esc
    if (narrow || at?.closest(".dock-wrap")) closeDock();
  });
  const onFindKey = useEffectEvent((e: KeyboardEvent) => {
    if (e.code !== "KeyF" || !e.ctrlKey || e.shiftKey || e.altKey || e.metaKey || gone || document.querySelector("dialog[open]")) return; // 한글 입력 중에도 되게 code로
    if (e.target instanceof Element && e.target.closest(".term-host, .find")) return; // 터미널 속 프로그램의 입력 · 띠에서 한 번 더 누르면 브라우저 찾기
    e.preventDefault();
    if (!e.repeat) openFind();
  });
  useEffect(() => {
    const key = (e: KeyboardEvent) => { onEscape(e); onFindKey(e); };
    addEventListener("keydown", key);
    return () => removeEventListener("keydown", key);
  }, []);

  const waiting = cards.filter((c) => !c.done);
  const offscreen = useOffscreen(waiting);
  const showCard = () => document.querySelector(`[data-card="${(offscreen[0] ?? waiting[0])?.id}"]`)?.scrollIntoView({ block: "center", behavior: "smooth" });
  const title = row?.title ?? chat?.title ?? (gone ? "없는 방" : "…");
  useEffect(() => { document.title = `${waiting.length ? `(${waiting.length}) ` : ""}${title} · HB Chat`; }, [title, waiting.length]);

  const busy = useChat(store, (s) => s.busy);
  const ran = useChat(store, (s) => s.ran);
  const queue = useChat(store, (s) => s.queue);
  const unsent = useChat(store, (s) => s.unsent);
  const face = useChat(store, (s) => s.face);
  const status = useChat(store, (s) => s.status);
  const notice = useChat(store, (s) => s.notice);
  const peers = useRepoPeers(room, subscribe);
  const askRest: AskRest = () => {
    const n = side.tasks.length;
    if (n === 0) return async () => {};
    if (!confirm(`백그라운드 작업 ${n}개가 돌고 있어요.\n이 설정을 바꾸면 그 작업을 끝내고(답하는 중이면 그 답이 끝난 뒤) 다음 말부터 새로 시작해요. 바꿀까요?`)) return null;
    return () => post(room, "EndRest", {});
  };
  const insert = (text: string) => {
    if (narrow) setDockOpen(false); // 좁으면 곁칸이 입력칸을 덮는다
    composer.current?.insert(text);
  };
  const feed = useRef<HTMLDivElement>(null);
  const [dropping, setDropping] = useState(false);
  const drop = useEffectEvent((files: FileList) => composer.current?.upload([...files]));
  useEffect(() => { // 창 전체에서 받는다 — 곁칸 · 방 목록 위에 놓으면 브라우저가 그 파일을 열어 화면이 넘어간다
    const over = (e: DragEvent) => { if (e.dataTransfer?.types.includes("Files")) { e.preventDefault(); setDropping(true); } };
    const leave = (e: DragEvent) => { if (!e.relatedTarget) setDropping(false); }; // 창 밖으로
    const put = (e: DragEvent) => {
      setDropping(false);
      if (!e.dataTransfer?.types.includes("Files")) return;
      e.preventDefault();
      drop(e.dataTransfer.files);
    };
    addEventListener("dragover", over);
    addEventListener("dragleave", leave);
    addEventListener("drop", put);
    return () => { removeEventListener("dragover", over); removeEventListener("dragleave", leave); removeEventListener("drop", put); };
  }, []);

  // 카드가 방 목록보다 먼저 온다
  const alert = connection === "lost" ? { text: "연결 끊김 · 다시 시도 중", tone: "err" as const }
    : waiting[0] ? { text: waiting[0].question ? "답 기다림" : "승인 기다림", tone: "warn" as const } : null;
  const idle = gone ? "" : (row && stateText(row)) || "쉬는 중";
  const othersBadge = others[0] ? { title: others.map((r) => r.title).join(", "), count: others.length, onOpen: () => onPick(others[0]!.id) } : null;
  return (
    <>
      <main className={dropping ? "main dropping" : "main"}>
        {mini ? <MiniHeader title={title} alert={alert} idle={idle} others={othersBadge} /> : <Header room={room} title={title} chat={chat} gone={gone} face={face} status={status} alert={alert} idle={idle}
          waiting={waiting.length} onShowCard={showCard} others={othersBadge}
          onFind={openFind} dockOpen={dockOpen} dockButton={dockButton} onDock={() => setDockOpen(!dockOpen)} onList={onList} onPick={onPick} onRenamed={() => { reloadChat(); onRooms(); }} />}
        {gone ? <div className="feed"><p className="empty">방을 찾지 못했어요. 지웠거나 주소가 틀렸어요.</p></div> : (
          <>
            {finding > 0 && <Find room={room} focus={finding} onGo={goTo} onClose={closeFind} />}
            <Talk store={store} room={room} chat={chat} cards={cards} trust={trust} reveal={spot.to} feed={feed} onClose={(id) => dispatch({ type: "close", id })} onQuote={(q) => composer.current?.quote(q)} onPick={onPick} onFile={openFile} onRun={openRun}>
              {chat && <Banners room={room} chat={chat} onRestored={() => { reloadChat(); onRooms(); }} />}
              {notice && <div className="banner warn" role="status">{notice}</div>}
              {chat?.lastError && !ran && <div className="banner err">마지막 실행 실패: {chat.lastError}</div>}
            </Talk>
            <WaitBar waiting={waiting} offscreen={offscreen} onShow={showCard} />
            {chatError && !chat && !missing && <div className="banner err info-fail" role="alert">방 정보를 받지 못해 스위치 · 첨부를 쓸 수 없어요: {chatError} <button type="button" className="btn" onClick={reloadInfo}>다시 받기</button></div>}
            {mini && file && <div className="banner mini-file" role="status">파일은 큰 창에서 볼 수 있어요: {file.path} <button type="button" className="link" onClick={() => setFile(null)}>닫기</button></div>}
            <Composer ref={composer} room={room} chat={chat} busy={busy} queue={queue} unsent={unsent} steps={side.steps} peers={peers} refresh={refresh} askRest={askRest} onPatch={patchChat} onSettings={reloadChat} onSwitched={reloadInfo} onPick={onPick}
              onSent={() => { if (feed.current) feed.current.scrollTop = feed.current.scrollHeight; }} onAttached={reloadChat} />
          </>
        )}
      </main>
      {dockOpen && <button type="button" className="shade dock" aria-label="곁칸 닫기" onClick={closeDock} />}
      {!gone && !mini && (
        <InsertContext value={insert}>
          <Dock room={room} open={dockOpen} railHides={railHides} busy={busy} refresh={refresh} live={side} peers={peers} lead={row?.lead ?? ""} subs={subs} onPick={onPick} askRest={askRest} subscribe={subscribe} file={file} onFile={setFile} run={run} onRun={setRun} onGo={goTo} onSaved={reloadChat} onOpen={setDockOpen} onClose={closeDock} />
        </InsertContext>
      )}
    </>
  );
}
