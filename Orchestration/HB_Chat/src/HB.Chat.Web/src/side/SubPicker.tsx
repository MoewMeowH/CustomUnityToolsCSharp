import { useContext, useState } from "react";
import type { SubPickJson } from "../api-types";
import { RoomsContext } from "../rooms/useRooms";
import { useJson } from "../shared/useRoomJson";

/** 하위 방으로 고른 것 하나 — id가 있으면 있는 방, 없으면 새로 만들 방. */
export interface SubChoice { id?: string; title: string; worktree?: boolean; willAsk?: boolean }

/** 새로 만들 하위 방에 쓰던 값. */
export interface SubDraft { title: string; worktree: boolean }
export const emptyDraft: SubDraft = { title: "", worktree: false };

/** 총괄 방 처리기로 보낼 요청 (이름 · 칸). */
export const subRequest = (c: SubChoice): [string, Record<string, string>] =>
  c.id ? ["SubLink", { room: c.id }] : ["SubNew", { title: c.title, worktree: String(!!c.worktree) }];

/** 고를 방 목록 (of = 어느 총괄 방 기준인지). 방이 늘거나 줄 때 · 이름 · 딸린 곳 · 일하는지가 바뀔 때만 다시 받는다 — 방 신호마다 받으면 앞 요청이 계속 버려진다. */
export function usePicks(of: string, active: boolean) {
  const rooms = useContext(RoomsContext);
  const now = rooms?.map((r) => [r.id, r.title, r.lead, r.activity !== "Idle" || r.background > 0].join()).sort().join("\n");
  return useJson<SubPickJson[]>(`/?handler=SubPickJson&${of}`, active, now ?? "");
}

interface Props {
  list: { data: SubPickJson[] | null; error: string | null; reload: () => void };
  /** 이미 담은 방 — 목록에서 뺀다. */
  taken?: readonly string[];
  draft: SubDraft; setDraft: (d: SubDraft) => void;
  busy: boolean; newLabel: string; roomLabel: string; note?: string; onAdd: (c: SubChoice) => void;
}

/** 하위 방 고르는 칸: 새로 만들기, 또는 있는 방에서. 곁칸 "하위 방"과 새 방 화면이 같이 쓴다 (새 방 화면에서는 양식 안이라 form을 쓰지 않는다). */
export function SubPicker({ list, taken = [], draft, setDraft, busy, newLabel, roomLabel, note, onAdd }: Props) {
  const [find, setFind] = useState("");
  const title = draft.title.trim();
  const addNew = () => { if (title && !busy) onAdd({ title, worktree: draft.worktree }); };
  const all = list.data?.filter((r) => !taken.includes(r.id));
  const shown = all?.filter((r) => `${r.title} ${r.workspace}`.toLowerCase().includes(find.trim().toLowerCase()));
  return (
    <div className="sub-pick">
      <h3 className="side-h">새로 만들기</h3>
      <div className="sub-top">
        <input className="field" name="sub-title" aria-label="새 하위 방 제목" maxLength={200} placeholder="하위 방 제목" value={draft.title} onChange={(e) => setDraft({ ...draft, title: e.target.value })}
          onKeyDown={(e) => { if (e.key === "Enter" && !e.nativeEvent.isComposing) { e.preventDefault(); addNew(); } }} />
        <button type="button" className="btn" disabled={busy || !title} onClick={addNew}>{newLabel}</button>
      </div>
      <label className="check"><input type="checkbox" name="sub-worktree" checked={draft.worktree} onChange={(e) => setDraft({ ...draft, worktree: e.target.checked })} /> 워크트리에서 (새 브랜치) — 여러 방이 코드를 함께 고칠 때 섞이지 않아요</label>
      <p className="muted note">작업 폴더 · 권한 · 모델은 총괄 방과 같고 추론 강도는 medium이에요. {note}</p>
      <h3 className="side-h">있는 방에서 고르기</h3>
      {list.error && <p className="error-line" role="alert">방 목록을 받지 못했어요 — {list.error} <button type="button" className="link" onClick={list.reload}>다시</button></p>}
      {!all && !list.error && <p className="muted">받는 중…</p>}
      {all && all.length > 6 && <input type="search" className="field" name="sub-find" aria-label="방 찾기" placeholder="방 이름 · 작업 폴더로 찾기" value={find} onChange={(e) => setFind(e.target.value)} onKeyDown={(e) => { if (e.key === "Enter") e.preventDefault(); }} />}
      {shown && shown.length === 0 && <p className="muted">{find.trim() ? "맞는 방이 없어요." : "고를 방이 없어요."}</p>}
      {shown && shown.length > 0 && (
        <ul className="pick-list">
          {shown.map((r) => (
            <li key={r.id} data-pick={r.id} className={r.why ? "off" : undefined}>
              <div className="pick-name"><span className="cut" title={r.title}>{r.title}</span><span className="muted">{r.workspace} · {r.levelName}</span>{r.why && <span className="muted">{r.why}</span>}</div>
              {!r.why && <button type="button" className="btn" disabled={busy} aria-label={`${r.title} ${roomLabel}`} onClick={() => onAdd({ id: r.id, title: r.title, willAsk: r.willAsk })}>{roomLabel}</button>}
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}
