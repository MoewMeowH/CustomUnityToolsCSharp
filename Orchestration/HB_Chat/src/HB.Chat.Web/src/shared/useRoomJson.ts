import { useCallback, useEffect, useState } from "react";
import { errorText, getJson, roomUrl } from "./api";

export const useRoomJson = <T>(room: string, handler: string, active: boolean, refresh: number | string) => useJson<T>(roomUrl(room, handler), active, refresh);

/**
 * 서버 JSON 하나. active인 동안만 받는다 — 켜질 때 · refresh가 바뀔 때 · reload 때 새로 받고, 받는 동안과 실패했을 때는 앞 값을 그대로 둔다.
 * 새 요청을 내면 앞 요청은 버린다 (늦게 온 옛 답이 덮지 않게).
 */
export function useJson<T>(url: string, active: boolean, refresh: number | string) {
  const [data, setData] = useState<T | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [again, setAgain] = useState(0);
  useEffect(() => {
    if (!active) return;
    const abort = new AbortController();
    getJson<T>(url, abort.signal).then(
      (d) => { setData(d); setError(null); },
      (e: unknown) => { if (!abort.signal.aborted) setError(errorText(e)); },
    );
    return () => abort.abort();
  }, [url, active, refresh, again]);
  const reload = useCallback(() => setAgain((n) => n + 1), []);
  return { data, error, setData, reload };
}
