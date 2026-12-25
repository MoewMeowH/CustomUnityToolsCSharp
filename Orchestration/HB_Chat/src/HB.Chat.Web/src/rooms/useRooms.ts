import { createContext, useCallback, useEffect, useRef, useState } from "react";
import type { LimitsJson, RoomRow, SideJson } from "../api-types";
import { errorText, getJson } from "../shared/api";

/** 지금 방 목록 (못 받았으면 null) — 하위 방 고르는 칸이 방이 바뀐 것을 안다. */
export const RoomsContext = createContext<RoomRow[] | null>(null);

/** 방 목록 칸의 것: 방 줄 · 휴지통 수와 CLI 띠 · 구독 한도. 열 때 바로 받고, 신호가 몰려 와도 0.3초에 한 번만 다시 받는다. */
export function useRooms() {
  const [rooms, setRooms] = useState<RoomRow[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [side, setSide] = useState<SideJson | null>(null);
  const { limits, load: loadLimits } = useLimits();
  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const seq = useRef(0);
  const shown = useRef({ rooms: 0, side: 0 }); // 지금 보이는 답이 몇 번째 요청의 것인가
  const fetchAll = useCallback(() => {
    timer.current = null;
    const mine = ++seq.current; // 늦게 온 옛 답이 새 답을 덮지 않게 — 더 새 답이 아직 안 왔으면 쓴다
    getJson<RoomRow[]>("/api/rooms").then(
      (r) => { if (mine > shown.current.rooms) { shown.current.rooms = mine; setRooms(r); setError(null); } },
      (e: unknown) => { if (mine > shown.current.rooms) setError(errorText(e)); });
    getJson<SideJson>("/?handler=SideJson").then((s) => { if (mine > shown.current.side) { shown.current.side = mine; setSide(s); } }, () => { /* 다음 신호 때 다시 */ });
    loadLimits();
  }, [loadLimits]);
  const load = useCallback(() => { timer.current ??= setTimeout(fetchAll, 300); }, [fetchAll]);
  useEffect(() => {
    fetchAll();
    return () => { if (timer.current) clearTimeout(timer.current); timer.current = null; };
  }, [fetchAll]);
  return { rooms, error, side, limits, load };
}

/** 한도 요청은 한 번에 하나 — 서버가 Codex 계정 조회를 3초까지 기다려, 겹치면 브라우저 연결(6개)을 잡는다. 도는 동안 온 신호는 끝난 뒤 한 번만. */
function useLimits() {
  const [limits, setLimits] = useState<LimitsJson | null>(null);
  const state = useRef({ busy: false, again: false });
  const load = useCallback(() => {
    const s = state.current;
    if (s.busy) { s.again = true; return; }
    const run = async () => {
      s.busy = true;
      do {
        s.again = false;
        try { setLimits(await getJson<LimitsJson>("/?handler=LimitsJson")); } catch { /* 다음 신호 때 다시 */ }
      } while (s.again);
      s.busy = false;
    };
    void run();
  }, []);
  return { limits, load };
}
