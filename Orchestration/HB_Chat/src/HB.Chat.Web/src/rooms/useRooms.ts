import { useCallback, useEffect, useRef, useState } from "react";
import type { RoomRow } from "../api-types";
import { errorText, getJson } from "../shared/api";

/** 방 목록. 열 때 한 번 받고(없는 방이면 방 SSE가 붙지 않아 신호가 없다), 신호가 몰려 와도 0.3초에 한 번만 다시 받는다. */
export function useRooms() {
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
