import { useState, type MouseEvent } from "react";
import type { RoomRow } from "../api-types";
import { SearchHits } from "./Search";

export const stateText = (r: RoomRow) =>
  r.activity === "Approval" ? (r.face === "Question" ? "답 기다림" : "승인 기다림") : r.activity === "Busy" ? "실행 중" : r.failed ? "실패" : "";

export function RoomList({ rooms, error, current, onPick }: { rooms: RoomRow[] | null; error: string | null; current: string | null; onPick: (id: string, line?: number) => void }) {
  const [query, setQuery] = useState("");
  const waiting = rooms?.filter((r) => r.activity === "Approval").length ?? 0;
  const pick = (e: MouseEvent, id: string) => {
    if (e.button !== 0 || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return; // 새 탭으로 열기는 그대로
    e.preventDefault();
    onPick(id);
  };
  return (
    <nav className="sidebar" aria-label="방 목록">
      <div className="side-head"><b>HB Chat</b><span className="badge">시험판</span>{waiting > 0 && <span className="r-badge">기다림 {waiting}</span>}</div>
      {error && <p className="error-line" role="alert">방 목록을 받지 못했습니다 — {error}</p>}
      <input type="search" className="field search" aria-label="검색" placeholder="방 · 대화 검색" maxLength={100} value={query} onChange={(e) => setQuery(e.target.value)}
        onKeyDown={(e) => { if (e.key === "Escape" && !e.nativeEvent.isComposing) { e.stopPropagation(); setQuery(""); } }} />
      {query.trim() ? <SearchHits query={query.trim()} onPick={onPick} /> : <div className="rooms">
        {rooms?.length === 0 && <p className="muted">방이 없습니다.</p>}
        {rooms?.map((r) => {
          const state = stateText(r);
          return (
            <a key={r.id} href={`/v2/room/${r.id}`} className={r.id === current ? "room on" : "room"} aria-current={r.id === current ? "page" : undefined} data-room={r.id} onClick={(e) => pick(e, r.id)}>
              <span className="av">
                {r.faceUrl ? <img src={r.faceUrl} alt="" /> : [...r.title][0]}
                {state && <i className={`dot ${r.activity === "Approval" ? "warn" : r.activity === "Busy" ? "ok" : "err"}`} />}
              </span>
              <span className="r-meta">
                <span className="r-top"><span className="r-name">{r.title}</span>{r.unread > 0 && <span className="r-badge">{r.unread}</span>}</span>
                <span className={r.activity === "Approval" ? "r-sub warn" : "r-sub"}>{state || r.preview || "\u00a0"}</span>
              </span>
            </a>
          );
        })}
      </div>}
      <a className="side-foot" href="/">지금 화면으로 · 새 방 · 설정</a>
    </nav>
  );
}
