import { useEffect, useEffectEvent, useRef, useState, type KeyboardEvent } from "react";
import type { FindHitJson, FindJson } from "../api-types";
import { errorText, roomJson } from "../shared/api";
import { shortTime } from "../shared/format";
import { Icon } from "../shared/Icons";

/** 대화에서 갈 자리. key가 있으면 그 말풍선(줄 번호가 없는 질문 답), word는 그 말 안에서 칠할 글. */
export interface Spot { line?: number | null; key?: string | null; word?: string }

/** 방 안 찾기 띠. focus는 Ctrl+F를 누를 때마다 바뀐다. */
export function Find({ room, focus, onGo, onClose }: { room: string; focus: number; onGo: (spot: Spot) => void; onClose: () => void }) {
  const [text, setText] = useState("");
  const word = text.trim();
  const [found, setFound] = useState<{ word: string; json: FindJson } | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [tries, setTries] = useState(0);
  const [at, setAt] = useState(-1);
  const box = useRef<HTMLInputElement>(null);
  const list = useRef<HTMLOListElement>(null);
  const early = useRef(false); // 결과가 오기 전에 Enter를 눌렀다
  useEffect(() => { box.current!.focus(); box.current!.select(); }, [focus]);
  const go = (i: number, hits: FindHitJson[]) => {
    const hit = hits[i];
    if (!hit) return;
    setAt(i);
    onGo({ line: hit.line, key: hit.key, word });
  };
  const arrived = useEffectEvent((json: FindJson) => {
    setFound({ word, json });
    setError(null);
    if (early.current) go(0, json.hits);
    early.current = false;
  });
  useEffect(() => {
    setAt(-1);
    unpaint();
    if (!word) return;
    const abort = new AbortController();
    const timer = setTimeout(() => {
      roomJson<FindJson>(room, `FindJson&q=${encodeURIComponent(word)}`, abort.signal).then(
        (json) => arrived(json), (e: unknown) => { if (!abort.signal.aborted) setError(errorText(e)); });
    }, 250);
    return () => { clearTimeout(timer); abort.abort(); };
  }, [room, word, tries]);
  useEffect(() => { list.current?.querySelector("[aria-current]")?.scrollIntoView({ block: "nearest" }); }, [at]);

  const json = found && found.word === word ? found.json : null;
  const hits = json?.hits ?? [];
  const step = (by: number) => {
    if (!json) {
      early.current = !!word;
      if (error) { setError(null); setTries(tries + 1); } // 다시 찾기
      return;
    }
    if (hits.length) go(at < 0 ? (by > 0 ? 0 : hits.length - 1) : (at + by + hits.length) % hits.length, hits);
  };
  const onKeyDown = (e: KeyboardEvent) => {
    if (e.nativeEvent.isComposing) return;
    if (e.key === "Escape") { e.stopPropagation(); onClose(); }
    else if (e.key === "Enter" && e.target === box.current) { e.preventDefault(); step(e.shiftKey ? -1 : 1); }
  };
  const count = !word ? "" : error ? "" : !json ? "찾는 중…" : hits.length === 0 ? "없어요" : at < 0 ? `${hits.length}개` : `${at + 1} / ${hits.length}`;
  return (
    <div className="find" role="search" aria-label="이 방에서 찾기" onKeyDown={onKeyDown}>
      <div className="find-bar">
        <input ref={box} className="field" type="text" aria-label="찾을 말" placeholder="이 방에서 찾기" maxLength={100} value={text} onChange={(e) => { setText(e.target.value); setError(null); early.current = false; }} />
        <span className="find-count muted" role="status">{count}</span>
        <button type="button" className="btn" title="이전 (Shift+Enter) — 더 최근 말" aria-label="이전" disabled={!hits.length} onClick={() => step(-1)}><Icon name="chevronUp" /></button>
        <button type="button" className="btn" title="다음 (Enter) — 더 앞선 말" aria-label="다음" disabled={!hits.length} onClick={() => step(1)}><Icon name="chevronDown" /></button>
        <button type="button" className="btn" title="닫기 (Esc)" aria-label="찾기 닫기" onClick={onClose}><Icon name="x" /></button>
      </div>
      {error && word && <p className="error-line" role="alert">찾지 못했어요 — {error}</p>}
      {hits.length > 0 && (
        <ol ref={list} className="find-hits">
          {hits.map((h, i) => (
            <li key={h.key ?? `${h.line}:${i}`}>
              <button type="button" className="hit-row" aria-current={i === at || undefined} onClick={() => go(i, hits)}>
                <span className="r-top"><b className="r-name">{h.who}</b>{h.at && <span className="muted">{shortTime(h.at)}</span>}</span>
                <span className="hit-text">{h.snippet}</span>
              </button>
            </li>
          ))}
        </ol>
      )}
      <p className="muted find-note">{json && json.total > json.max ? `모두 ${json.total.toLocaleString()}개 중 최근 ${json.max}개까지만 보여요. ` : ""}내 말 · 지휘자 말 · 서브에이전트 답 · 질문 답에서 찾아요. 외부 에이전트 답과 도구 결과는 찾지 않아요.</p>
    </div>
  );
}

/** 말 안에서 그 글을 칠하고 자리를 돌려준다. 접혀 있으면 펼친다. 꾸밈에 끊겨 못 찾으면 null. */
export function paint(el: Element, word: string): Range | null {
  const want = word.toLowerCase();
  const walk = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
  for (let node = walk.nextNode(); node; node = walk.nextNode()) {
    const at = node.textContent!.toLowerCase().indexOf(want);
    if (at < 0) continue;
    const range = document.createRange();
    range.setStart(node, at);
    range.setEnd(node, Math.min(at + want.length, node.textContent!.length));
    for (let fold = node.parentElement!.closest("details"); fold; fold = fold.parentElement!.closest("details")) fold.open = true;
    if (range.getClientRects().length === 0) continue; // 숨은 원문
    CSS.highlights.set("find", new Highlight(range));
    return range;
  }
  return null;
}
export const unpaint = () => { CSS.highlights.delete("find"); };
