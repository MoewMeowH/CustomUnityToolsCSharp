import { useEffect, useState } from "react";
import type { SearchJson } from "../api-types";
import { errorText, getJson } from "../shared/api";
import { shortTime } from "../shared/format";

/** 검색 결과. 치는 동안은 250ms 쉬었을 때만 찾고, 앞 요청은 버린다. */
export function SearchHits({ query, onPick }: { query: string; onPick: (id: string, line?: number) => void }) {
  const [found, setFound] = useState<SearchJson | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    const abort = new AbortController();
    const timer = setTimeout(() => {
      getJson<SearchJson>(`/?handler=SearchJson&q=${encodeURIComponent(query)}`, abort.signal).then(
        (f) => { setFound(f); setError(null); }, (e: unknown) => { if (!abort.signal.aborted) setError(errorText(e)); });
    }, 250);
    return () => { clearTimeout(timer); abort.abort(); };
  }, [query]);
  return (
    <div className="rooms search-hits" role="region" aria-label="검색 결과">
      {error && <p className="error-line" role="alert">찾지 못했습니다 — {error}</p>}
      {!found && !error && <p className="muted">찾는 중…</p>}
      {found?.hits.map((h) => (
        <button key={`${h.roomId}:${h.line ?? ""}`} type="button" className="hit-row" onClick={() => onPick(h.roomId, h.line ?? undefined)}>
          <span className="r-top"><span className="r-name">{h.title}</span>{h.at && <span className="muted">{shortTime(h.at)}</span>}</span>
          <span className="hit-text">{h.line == null ? <span className="badge">방 이름</span> : <b>{h.who}:</b>} {h.snippet}</span>
        </button>
      ))}
      {found?.hits.length === 0 && <p className="muted">찾은 것이 없습니다.</p>}
      {!!found && found.hits.length >= found.max && <p className="muted">최근 {found.max}개만 보입니다 — 검색어를 더 좁혀 보세요.</p>}
    </div>
  );
}
