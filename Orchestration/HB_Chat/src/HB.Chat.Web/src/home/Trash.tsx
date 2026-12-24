import { useState } from "react";
import type { HomeJson, TrashJson } from "../api-types";
import { errorText, postPage, type Fields } from "../shared/api";
import { shortTime } from "../shared/format";
import { inApp, type Go } from "../shared/nav";
import { useJson } from "../shared/useRoomJson";
import { Notices, StoreNotice } from "./NewRoom";

/** 휴지통. count(방 목록 칸의 수)가 바뀌면 다시 받는다. */
export function Trash({ count, onPick, onRooms, go }: { count: number | undefined; onPick: (id: string) => void; onRooms: () => void; go: Go }) {
  const { data, error, setData, reload } = useJson<TrashJson>("/?handler=TrashJson", true, count ?? -1);
  const home = useJson<HomeJson>("/?handler=HomeJson", true, count ?? -1); // 지우다 남긴 워크트리 · 방 색인 알림
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState<string | null>(null);
  const act = async (handler: string, fields: Fields, done: () => void) => {
    setBusy(true);
    setFailed(null);
    try { await postPage("/", handler, fields); done(); } catch (e) { setFailed(errorText(e)); reload(); }
    setBusy(false);
    home.reload();
    onRooms();
  };
  const remove = (ids: string[], ask: string) => {
    if (!confirm(`${ask} 방 목록 · 첨부가 지워지고 되돌릴 수 없습니다 (세션 기록은 남습니다).`)) return;
    void act("DeleteTrash", { ids }, () => setData((d) => d && { rooms: d.rooms.filter((r) => !ids.includes(r.id)) }));
  };
  const rooms = data?.rooms ?? [];
  const restore = (id: string) => {
    const from = location.href;
    void act("Restore", { id }, () => { if (location.href === from) onPick(id); }); // 그동안 다른 화면으로 갔으면 끌고 오지 않는다
  };
  return (
    <>
      {home.data && <StoreNotice data={home.data} />}
      {home.data && <Notices notices={home.data.notices} onChanged={home.reload} />}
      <p className="muted">넣은 지 30일이 지나면 방 목록 · 첨부를 지웁니다. 세션 기록(대시보드에서 보이는 대화)은 남습니다.</p>
      {(error ?? failed) && <p className="error-line" role="alert">{failed ?? `휴지통을 받지 못했습니다 — ${error}`}</p>}
      {!data && !error && <p className="muted">받는 중…</p>}
      {data && rooms.length === 0 && <p className="muted">비어 있습니다.</p>}
      {rooms.length > 0 && <p><button type="button" className="btn danger" disabled={busy} onClick={() => remove(rooms.map((r) => r.id), `휴지통의 방 ${rooms.length}개를 지금 지울까요?`)}>휴지통 비우기 ({rooms.length})</button></p>}
      <ul className="trash-list">
        {rooms.map((r) => (
          <li key={r.id} data-trash={r.id}>
            <a href={`/v2/room/${r.id}`} onClick={inApp(go)}>{r.title}</a>
            <span className="muted note">{shortTime(r.deletedAt)} · {r.daysLeft}일 남음</span>
            <button type="button" className="btn" disabled={busy} onClick={() => restore(r.id)}>되살리기</button>
            <button type="button" className="btn danger" disabled={busy} onClick={() => remove([r.id], "이 방을 지금 지울까요?")}>지금 지우기</button>
          </li>
        ))}
      </ul>
    </>
  );
}
