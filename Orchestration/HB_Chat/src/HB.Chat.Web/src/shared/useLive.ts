import { useEffect, useEffectEvent, useState } from "react";
import type { LiveEvent } from "../api-types";

export type Connection = "connecting" | "open" | "lost";

/**
 * SSE 하나에 붙는다 (탭마다 하나만 — 브라우저는 한 서버에 6개까지만 붙는다). 방 SSE는 방 목록 신호(rooms)도 같이 싣는다.
 * 끊기면 브라우저가 스스로 다시 붙고, 브라우저가 포기한 경우(200이 아닌 답)만 여기서 다시 연다.
 */
export function useLive(url: string | null, onEvent: (ev: LiveEvent) => void): Connection {
  const [state, setState] = useState<Connection>("connecting");
  const handle = useEffectEvent(onEvent);
  useEffect(() => {
    if (url === null) return; // 아직 붙을 때가 아니다
    setState("connecting"); // 주소가 바뀌면 앞 연결의 '끊김'을 물려받지 않는다
    let source: EventSource;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const open = () => {
      source = new EventSource(url);
      source.onopen = () => setState("open");
      source.onmessage = (m: MessageEvent<string>) => handle(JSON.parse(m.data) as LiveEvent);
      source.onerror = () => {
        setState("lost");
        if (source.readyState === EventSource.CLOSED) timer = setTimeout(open, 3000);
      };
    };
    open();
    return () => {
      clearTimeout(timer);
      source.close();
    };
  }, [url]);
  return state;
}

/** 창 너비 조건 (예: "(max-width: 760px)"). */
export function useMedia(query: string): boolean {
  const [match, setMatch] = useState(() => matchMedia(query).matches);
  useEffect(() => {
    const media = matchMedia(query);
    const change = () => setMatch(media.matches);
    change();
    media.addEventListener("change", change);
    return () => media.removeEventListener("change", change);
  }, [query]);
  return match;
}
