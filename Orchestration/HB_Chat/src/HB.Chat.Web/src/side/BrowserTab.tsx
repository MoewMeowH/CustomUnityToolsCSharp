import { useEffect, useState } from "react";
import type { BrowserView } from "../api-types";
import { roomUrl } from "../shared/api";
import type { Subscribe } from "./live";
import type { TabProps } from "./Runs";

/** 지휘자 브라우저 — 보기만 (누르기 · 입력은 받지 않는다). 화면은 바뀔 때만 알림으로 오므로 탭이 보일 때 마지막 화면을 한 번 받는다. */
export function BrowserTab({ room, shown, refresh, view, subscribe }: TabProps & { view: BrowserView | null; subscribe: Subscribe }) {
  const [src, setSrc] = useState<string | null>(null);
  const open = !!view?.open;
  if (!open && src !== null) setSrc(null); // 열려 있는 동안은 새 화면이 올 때까지 앞 화면을 둔다
  useEffect(() => {
    if (!shown || !open) return;
    const abort = new AbortController();
    let live = false;
    const stop = subscribe((ev) => {
      if (ev.kind !== "browser-frame" || !ev.data) return;
      live = true; // 아직 오는 마지막 화면은 이보다 옛것이다
      setSrc(`data:image/jpeg;base64,${ev.data}`);
    });
    fetch(roomUrl(room, "BrowserFrame"), { cache: "no-store", signal: abort.signal })
      .then(async (res) => (res.status === 200 ? res.blob() : null))
      .then((blob) => {
        if (!blob || live || abort.signal.aborted) return;
        setSrc(URL.createObjectURL(blob));
      }, () => { /* 다음 실시간 화면이 온다 */ });
    return () => {
      stop();
      abort.abort();
    };
  }, [room, shown, open, refresh, subscribe]);
  return (
    <div className="scroll">
      <p className={open ? "browser-state" : "browser-state muted"} title={view?.url ?? undefined}>
        {open ? `${view.url || "빈 화면"}${view.title ? ` — ${view.title}` : ""}` : "지휘자 브라우저가 닫혀 있습니다 — 지휘자가 웹 페이지를 열면 여기에 실시간으로 보입니다 (보기만)."}
      </p>
      {open && view.blocked && <p className="warn-line">막은 이동: {view.blocked} (허용되지 않은 사이트)</p>}
      {open && src && <img className="browser-frame" src={src} alt="지휘자 브라우저 화면" onLoad={() => { if (src.startsWith("blob:")) URL.revokeObjectURL(src); }} />}
    </div>
  );
}
