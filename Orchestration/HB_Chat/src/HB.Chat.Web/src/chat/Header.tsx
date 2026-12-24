import { useEffect, useRef, useState, type RefObject } from "react";
import type { ChatJson, RoomStatus } from "../api-types";
import { errorText, post, roomUrl } from "../shared/api";
import { tokens } from "../shared/format";
import { Icon } from "../shared/Icons";
import { Menu } from "../shared/Menu";
import type { ChatState } from "./store";

interface HeaderProps {
  room: string; title: string; chat: ChatJson | null; gone: boolean; face: ChatState["face"]; status: RoomStatus | null;
  /** 표정보다 먼저 보일 상태 (연결 끊김 · 카드 기다림). */
  alert: { text: string; tone: "err" | "warn" } | null; idle: string;
  waiting: number; onShowCard: () => void; others: { title: string; onOpen: () => void; count: number } | null;
  onFind: () => void; dockOpen: boolean; dockButton: RefObject<HTMLButtonElement | null>; onDock: () => void;
  onList: () => void; onPick: (id: string | null) => void; onRenamed: () => void;
}

/** 미니 창의 한 줄 머리. 방 고르기 · 큰 창 단추는 데스크톱 창 줄에 있다. */
export const MiniHeader = ({ title, alert, idle, others }: Pick<HeaderProps, "title" | "alert" | "idle" | "others">) => (
  <header className="hdr">
    <h1 className="hdr-title" title={title}>{title}</h1>
    <span className={`hdr-sub ${alert?.tone ?? ""}`} role="status">{alert?.text ?? idle}</span>
    {others && <button type="button" className="wait-badge other" title={others.title} onClick={others.onOpen}>다른 방 {others.count}</button>}
  </header>
);

export function Header(p: HeaderProps) {
  const { room, chat, status } = p;
  const [renaming, setRenaming] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const face = useFace(chat, p.face);
  const act = async (work: () => Promise<void>) => {
    setError(null);
    try { await work(); } catch (e) { setError(errorText(e)); }
  };
  const fork = () => {
    if (!confirm("이 대화를 이어받는 갈래 방을 만들까요?\n새 방에 첫 말을 보낼 때 그때까지의 이 방 대화를 복사해요. 그 전에 이 방에서 더 나눈 대화도 들어가요.")) return;
    void act(async () => p.onPick(((await (await post(room, "Fork", {})).json()) as { id: string }).id));
  };
  const trash = () => {
    if (!confirm("이 방을 휴지통에 넣을까요?\n30일 뒤 지워요. 그 전에는 되살릴 수 있고, 세션 기록은 남아요.")) return;
    void act(async () => { await post(room, "Trash", {}); p.onPick(null); });
  };
  const line = status?.needsAction ? `할 일: ${status.needsAction}` : status?.detail;
  const label = p.alert?.text ?? (face.label || p.idle);
  return (
    <>
      <header className="hdr">
        <button type="button" className="btn list-btn" onClick={p.onList}>방 목록</button>
        {chat && <span className="avatar face">{face.url && <img src={face.url} alt="" />}<span className="avatar-letter">{chat.conductor.letter}</span></span>}
        <div className="hdr-text">
          {renaming
            ? <Rename room={room} title={p.title} onDone={(saved) => { setRenaming(false); if (saved) p.onRenamed(); }} onError={setError} />
            : <h1 className="hdr-title" title={p.gone ? p.title : `${p.title}\n두 번 누르면 이름 바꾸기`} onDoubleClick={() => { if (!p.gone) setRenaming(true); }}>{p.title}</h1>}
          <div className="hdr-line">
            <span className={`hdr-sub ${p.alert?.tone ?? ""}`} role="status">{label}</span>
            {line && <span className={status?.needsAction ? "hdr-status warn cut" : "hdr-status cut"} title={line}>{line}</span>}
          </div>
        </div>
        {p.waiting > 0 && <button type="button" className="wait-badge" onClick={p.onShowCard}>기다림 {p.waiting}</button>}
        {p.others && <button type="button" className="wait-badge other" title={p.others.title} onClick={p.others.onOpen}>다른 방 {p.others.count}</button>}
        {chat && (
          <div className="hdr-facts">
            <span className="badge" title={chat.levelText}>{chat.levelName}</span>
            <span className="mono muted cut" title="모델 · 추론 강도 (방 정보 탭에서 바꿔요)">{chat.model}{chat.effort && ` · ${chat.effort}`}</span>
            {chat.contextTokens != null && <Context used={chat.contextTokens} size={chat.contextWindow} />}
            {chat.costUsd != null && <span className="muted note" title="이 방 누적 예상 비용 (claude 추정)">≈${chat.costUsd.toFixed(3)}</span>}
          </div>
        )}
        {!p.gone && <button type="button" ref={p.dockButton} className={p.dockOpen ? "btn on dock-btn" : "btn dock-btn"} title="곁칸 열기 · 닫기" aria-label="곁칸" aria-expanded={p.dockOpen} onClick={p.onDock}><Icon name="panel" /><span className="btn-text">곁칸</span></button>}
        {chat && <button type="button" className="btn" title="캐릭터 놀이방을 새 창으로 열기" aria-label="놀이방" onClick={() => window.open(`/House/${room}`, `hb-house-${room}`, "width=1000,height=720")?.focus()}><Icon name="house" /><span className="btn-text">놀이방</span></button>}
        {chat && (
          <Menu label={<Icon name="more" />} title="방 메뉴">
            <button type="button" onClick={p.onFind}>이 방에서 찾기 (Ctrl+F)</button>
            <button type="button" onClick={() => setRenaming(true)}>이름 바꾸기</button>
            {!chat.codex && <button type="button" title="이 대화를 이어받는 갈래 방 만들기" onClick={fork}>방 복제 (갈래)</button>}
            <a href={roomUrl(room, "Export")} download>Markdown 내보내기</a>
            {chat.dashboard && <a href={chat.dashboard} target="_blank" rel="noopener" title="외부 실행 · 판정을 대시보드에서 보기">대시보드 채팅방</a>}
            {chat.trashDays == null && <button type="button" onClick={trash}>휴지통으로</button>}
            <span className="mono muted menu-note" title="HB Chat 전용 세션 — Claude 앱 · CLI에서 이어 쓰지 마세요">세션 {chat.session}</span>
          </Menu>
        )}
      </header>
      {error && <div className="hdr-error error-line" role="alert">{error} <button type="button" className="link" onClick={() => setError(null)}>닫기</button></div>}
    </>
  );
}

function Context({ used, size }: { used: number; size?: number | null }) {
  const share = size ? Math.min(100, (used * 100) / size) : 0;
  return (
    <span className="ctx muted note" title="마지막 턴까지 쓴 컨텍스트 / 모델 최대 (토큰)">
      <span className="ctx-bar"><span style={{ width: `${share}%` }} /></span>컨텍스트 {tokens(used)}{size ? ` / ${tokens(size)}` : ""}
    </span>
  );
}

/** Enter · 칸을 떠나면 저장, Esc면 그만. 비우면 첫 말이 제목이 된다. */
function Rename({ room, title, onDone, onError }: { room: string; title: string; onDone: (saved: boolean) => void; onError: (text: string) => void }) {
  const [text, setText] = useState(title);
  const done = useRef(false);
  const box = useRef<HTMLInputElement>(null);
  useEffect(() => { box.current?.focus(); box.current?.select(); }, []);
  const finish = async (save: boolean) => {
    if (done.current) return;
    done.current = true;
    if (!save || text.trim() === title) { onDone(false); return; }
    try { await post(room, "Rename", { title: text }); onDone(true); } catch (e) { onError(errorText(e)); onDone(false); }
  };
  return (
    <input ref={box} className="field rename" aria-label="방 이름" maxLength={200} placeholder="비우면 첫 말로" value={text} onChange={(e) => setText(e.target.value)} onBlur={() => void finish(true)}
      onKeyDown={(e) => {
        if (e.nativeEvent.isComposing) return;
        if (e.key === "Enter") void finish(true);
        else if (e.key === "Escape") { e.stopPropagation(); void finish(false); }
      }} />
  );
}

/** 지휘자 표정. 끝난 턴의 표정은 잠깐만 보이고 쉬는 표정으로 돌아간다 (실패는 다음 턴까지). */
function useFace(chat: ChatJson | null, face: ChatState["face"]): { url?: string | null; label: string } {
  const [over, setOver] = useState<ChatState["face"]>(null); // 시간이 다 된 표정
  const brief = !!face && (face.name === "Done" || face.name === "Stopped");
  const left = chat && face ? (face.first ? chat.faceLeftMs : chat.endFaceMs) : null;
  useEffect(() => {
    if (!brief || left === null) return;
    const timer = setTimeout(() => setOver(face), left);
    return () => clearTimeout(timer);
  }, [face, brief, left]);
  // 그림이 커서(장당 약 1.4MB) 처음 바뀔 때 늦게 보이지 않게 한가할 때 받아 둔다
  const urls = chat ? [...new Set(Object.values(chat.faces).flatMap((f) => (f.url ? [f.url] : [])))].join("\n") : "";
  useEffect(() => {
    if (!urls || !("requestIdleCallback" in window)) return;
    const id = requestIdleCallback(() => urls.split("\n").forEach((u) => { new Image().src = u; }), { timeout: 5000 });
    return () => cancelIdleCallback(id);
  }, [urls]);
  const name = !face || (brief && over === face) ? "Idle" : face.name;
  const shown = chat?.faces[name];
  return { url: shown?.url, label: name === "Idle" ? "" : `${shown?.label ?? ""}${face?.tool ? ` · ${face.tool}` : ""}` };
}
