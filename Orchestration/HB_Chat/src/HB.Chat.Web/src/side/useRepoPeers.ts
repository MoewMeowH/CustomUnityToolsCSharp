import { useEffect, useState } from "react";
import { getJson, roomUrl } from "../shared/api";
import type { Subscribe } from "./live";

/** 같은 저장소에서 작업 중인 다른 방 이름. 방 목록 신호는 잦아서 1초로 모은다. */
export function useRepoPeers(room: string, subscribe: Subscribe): string[] {
  const [names, setNames] = useState<string[]>([]);
  useEffect(() => {
    let timer: ReturnType<typeof setTimeout> | undefined;
    let abort: AbortController | undefined;
    const load = () => {
      abort?.abort(); // 늦게 온 앞 답이 덮지 않게
      abort = new AbortController();
      getJson<{ working: string[] }>(roomUrl(room, "RepoPeers"), abort.signal).then((r) => setNames(r.working), () => { /* 다음 신호 때 다시 */ });
    };
    const stop = subscribe((ev) => {
      if (ev.kind !== "rooms" && ev.kind !== "snapshot") return;
      clearTimeout(timer);
      timer = setTimeout(load, 1000);
    });
    return () => { stop(); clearTimeout(timer); abort?.abort(); };
  }, [room, subscribe]);
  return names;
}
