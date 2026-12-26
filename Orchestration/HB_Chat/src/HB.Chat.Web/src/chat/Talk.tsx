import { memo, useCallback, useEffect, useEffectEvent, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type KeyboardEvent, type MouseEvent, type ReactNode, type RefObject } from "react";
import type { ChatJson, MessageJson, UndoOutcome, UndoPreview } from "../api-types";
import type { Card } from "../cards/cards";
import { TrustLine } from "../cards/TrustLine";
import { post } from "../shared/api";
import { copyCode } from "../shared/copyCode";
import { Shot } from "../shared/Shot";
import { goHeading } from "../side/docLinks";
import { clearOffered, offerDraft, type Quote } from "./draft";
import { MovedContext } from "./DocCard";
import { fileAt, useFileRefs, type FileAt } from "./fileRefs";
import { paint, unpaint, type Spot } from "./Find";
import { BackgroundLine, Item, LiveItems, type People } from "./LiveItems";
import { Message } from "./Messages";
import { RunContext } from "./RunCmd";
import type { ChatState, ChatStore, Kept } from "./store";
import { askUndo, UndoDialog, UndoneLine } from "./Undo";

const NearBottom = 120, NearTop = 300, HitMs = 2500, QuoteChars = 300;
const NotYet = "아직 진행 중인 답 안에 있어요. 답이 끝난 뒤 다시 누르세요.";

const findSpot = (box: Element, to: Spot) => box.querySelector(to.key ? `[data-key="${to.key}"]` : `[data-line="${to.line}"]`);

/** 대화 상태의 한 칸만 본다 — 글이 흐르는 동안 그 칸이 그대로면 다시 그리지 않는다. */
export function useChat<T>(store: ChatStore, pick: (s: ChatState) => T): T {
  return useSyncExternalStore(store.subscribe, () => pick(store.snapshot()));
}

interface TalkProps {
  store: ChatStore; room: string; chat: ChatJson | null; cards: Card[]; trust: boolean; reveal: Spot | null; feed: RefObject<HTMLDivElement | null>; children: ReactNode;
  onClose: (id: string) => void; onQuote: (q: Quote) => void; onPick: (id: string) => void; onFile: (at: FileAt) => void; onRun: (id: string) => void;
}

/** 대화 칸: 기록 → 진행 중인 턴. 맨 아래를 보고 있으면 따라 내려가고, 위로 올리면 앞 말을 이어 받는다. */
export function Talk({ store, room, chat, cards, trust, reveal, feed, children, onClose, onQuote, onPick, onFile, onRun }: TalkProps) {
  const s = useSyncExternalStore(store.subscribe, store.snapshot);
  const inner = useRef<HTMLDivElement>(null);
  const stick = useRef(true); // 맨 아래를 보고 있다
  const lastTop = useRef(0);
  const hold = useRef<{ el: Element; top: number } | null>(null); // 앞 말을 붙이기 전에 보던 말과 그 자리
  const [target, setTarget] = useState<Spot | null>(null);
  const [missed, setMissed] = useState<string | null>(null); // 검색 결과의 말까지 가지 못한 까닭
  const [shot, setShot] = useState<{ src: string; label: string } | null>(null);
  const [undoing, setUndoing] = useState<Promise<UndoPreview> | null>(null); // 되돌리기 확인 창
  const [undoWarning, setUndoWarning] = useState<string | null>(null);

  const toEnd = useCallback((box: HTMLElement) => {
    box.scrollTop = box.scrollHeight;
    lastTop.current = box.scrollTop;
  }, []);

  useEffect(() => {
    store.onPrepend = () => {
      const box = feed.current!;
      const top = box.getBoundingClientRect().top;
      const el = [...box.querySelectorAll(".history > *")].find((e) => e.getBoundingClientRect().bottom > top);
      if (!el) return;
      box.style.overflowAnchor = "none"; // 브라우저도 자리를 맞추면 두 번 움직인다
      hold.current = { el, top: el.getBoundingClientRect().top };
    };
    return () => { store.onPrepend = () => {}; };
  }, [store, feed]);
  useLayoutEffect(() => {
    const box = feed.current!;
    const held = hold.current;
    if (held) {
      hold.current = null;
      if (held.el.isConnected) box.scrollTop += held.el.getBoundingClientRect().top - held.top;
      requestAnimationFrame(() => { box.style.overflowAnchor = ""; });
    } else if (stick.current) toEnd(box);
  }, [s.items, feed, toEnd]);
  useEffect(() => { // 칸이 다 차지 않으면 스크롤이 없어 위로 올릴 수 없다 — 찰 때까지 이어 받는다
    const box = feed.current!;
    if (s.hasMore && box.clientHeight > 0 && box.scrollHeight <= box.clientHeight + NearTop) void store.loadOlder();
  }, [s.items, s.hasMore, store, feed]);
  useEffect(() => { // 글 · 그림 · 위젯이 늘어나거나 창 크기가 바뀌어도 맨 아래를 지킨다
    const box = feed.current!;
    const watch = new ResizeObserver(() => { if (stick.current) toEnd(box); });
    watch.observe(box);
    watch.observe(inner.current!);
    return () => watch.disconnect();
  }, [feed, toEnd]);

  // ---- 읽음 표시: 맨 아래를 보고 있고 창이 보일 때 마지막 줄을 보낸다 (앞으로만) ----
  const readUpTo = chat?.readUpTo;
  const sent = useRef(-1);
  const readTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  const markRead = useCallback(() => {
    const line = store.snapshot().lastLine;
    if (readUpTo === undefined || document.hidden || !stick.current || line <= Math.max(sent.current, readUpTo)) return;
    const before = sent.current;
    sent.current = line;
    post(room, "MarkRead", { line: String(line) }).catch(() => { if (sent.current === line) sent.current = before; }); // 다음 기회에 다시
  }, [store, room, readUpTo]);
  useEffect(() => {
    document.addEventListener("visibilitychange", markRead);
    return () => { document.removeEventListener("visibilitychange", markRead); clearTimeout(readTimer.current); };
  }, [markRead]);
  useEffect(() => {
    if (s.lastLine < sent.current) sent.current = -1; // 답을 되돌렸다 — 다음 답은 앞서 보낸 줄보다 앞에 온다
    markRead();
  }, [markRead, s.lastLine]);
  const onScroll = () => {
    const box = feed.current!;
    // 스크롤 알림은 한 박자 늦게 온다 — 그 사이 글이 더 늘었을 수 있어, 위로 올렸을 때만 따라가기를 멈춘다
    if (box.scrollTop + box.clientHeight >= box.scrollHeight - NearBottom) stick.current = true;
    else if (box.scrollTop < lastTop.current) stick.current = false;
    lastTop.current = box.scrollTop;
    if (box.scrollTop < NearTop && s.hasMore) void store.loadOlder();
    clearTimeout(readTimer.current);
    readTimer.current = setTimeout(markRead, 300);
  };
  const onMoved = useCallback(() => { // 문서를 펼치면 늘어난 끝이 아니라 보던 자리에 머물고, 접어서 다시 맨 아래면 이어서 따라간다
    const box = feed.current!;
    stick.current = box.scrollTop + box.clientHeight >= box.scrollHeight - NearBottom;
    markRead();
  }, [feed, markRead]);

  // ---- 검색 결과로 가기 ----
  useEffect(() => {
    if (!reveal || !s.loaded) return;
    let gone = false;
    setMissed(null);
    const { line } = reveal;
    // 진행 칸에 이미 보이는 실행의 line은 아직 화면에 없는 다음 말의 줄이다
    const here = line == null || (reveal.key && findSpot(inner.current!, reveal)) ? Promise.resolve(true) : store.reach(line);
    void here.then((ok) => {
      if (gone) return;
      if (ok) setTarget(reveal);
      else setMissed(store.snapshot().busy && line! > store.snapshot().lastLine ? NotYet : "찾은 말까지 가지 못했어요. 검색 결과를 다시 누르세요.");
    });
    return () => { gone = true; unpaint(); };
  }, [reveal, s.loaded, store]);
  const hitTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  const showTarget = useEffectEvent(() => {
    if (!target) return;
    const el = findSpot(inner.current!, target);
    if (!el) {
      if (!target.key || (target.line != null && !s.items.some((m) => m.line === target.line))) return; // 받아 온 앞 쪽이 아직 그려지지 않았다 — 그린 뒤 다시 온다
      setTarget(null); // 방금 고른 답은 턴이 끝나야 말풍선이 된다
      setMissed(NotYet);
      return;
    }
    setTarget(null);
    stick.current = false;
    const word = target.word ? paint(el.querySelector(".body") ?? el, target.word) : null;
    if (word) { // 긴 말이면 가운데가 아니라 그 글이 있는 곳으로
      const box = feed.current!, at = word.getBoundingClientRect(), top = box.getBoundingClientRect().top;
      box.scrollTop += at.top - top - (box.clientHeight - at.height) / 2;
    } else {
      const fold = el.querySelector<HTMLDetailsElement>("details.long");
      if (fold) fold.open = true;
      el.scrollIntoView({ block: el.clientHeight > feed.current!.clientHeight ? "start" : "center" });
    }
    clearTimeout(hitTimer.current);
    inner.current!.querySelectorAll(".hit").forEach((e) => e.classList.remove("hit"));
    el.classList.add("hit");
    hitTimer.current = setTimeout(() => el.classList.remove("hit"), HitMs);
  });
  useEffect(() => showTarget(), [target, s.items]);

  useFileRefs(room, inner, [room, s.items, s.trailing, s.kept, s.live.filter((i) => i.kind === "run").length]);
  const shellBusy = s.live.some((i) => i.kind === "shell" && !i.state);
  const canRun = !!chat && chat.trashDays == null;
  const runs = useMemo(() => (canRun ? { room, busy: shellBusy, onRan: () => { feed.current!.scrollTop = feed.current!.scrollHeight; } } : null), [canRun, room, shellBusy, feed]);

  const onKeyDown = (e: KeyboardEvent) => { // 인라인 코드에 단 파일 표시 — 링크(a)는 브라우저가 누르기로 바꿔 준다
    const file = e.key === "Enter" && !(e.target as Element).matches("a") && fileAt(e.target as Element);
    if (file) { e.preventDefault(); onFile(file); }
  };
  const onClick = (e: MouseEvent) => {
    const at = e.target as Element;
    if (at.closest(".docs-body")) return; // 문서 카드가 스스로 처리한다
    if (copyCode(at)) return;
    const reply = at.closest(".reply")?.closest(".msg, .relay");
    if (reply) { const q = quoteOf(reply); if (q) onQuote(q); return; }
    if (at.closest(".undo")) { setUndoing(askUndo(room)); return; }
    const run = at.closest<HTMLElement>("[data-run]")?.dataset.run;
    if (run) { onRun(run); return; }
    const file = fileAt(at);
    if (file) { e.preventDefault(); if (getSelection()?.isCollapsed !== false) onFile(file); return; } // 글을 끌어 고른 것은 누르기가 아니다
    const link = at.closest("a");
    if (!link || e.ctrlKey || e.metaKey || e.shiftKey) return; // 새 탭으로 열기는 그대로
    const href = link.getAttribute("href") ?? "";
    const image = link.matches(".note-shot, .attach, .shown-pic") ? link.querySelector("img") : null;
    if (link.dataset.open) onPick(link.dataset.open);
    else if (image) setShot({ src: link.href, label: image.alt || "첨부 그림" });
    else if (href.startsWith("#md-")) goHeading(link, href); // 다른 말풍선의 같은 제목으로 가지 않게
    else if (!link.closest(".live-text") || /^[a-z][a-z0-9+.-]*:/i.test(href)) return; // 흐르는 글의 파일 링크는 아직 확인하지 않아 갈 곳이 없다
    e.preventDefault();
  };

  const undone = (done: UndoOutcome) => {
    setUndoWarning(done.warning ?? null);
    if (done.prompt) offerDraft(room, done.prompt);
  };
  const redone = (done: UndoOutcome) => {
    setUndoWarning(done.warning ?? null);
    if (done.prompt) clearOffered(room, done.prompt);
  };

  const people: People = chat;
  const last = s.live.at(-1);
  const typing = s.busy && !cards.some((c) => !c.done) && !(last?.kind === "talk" && last.text);
  const blank = s.loaded && !s.busy && s.items.length + s.trailing.length + s.live.length + s.kept.length === 0;
  return (
    <div className="feed" ref={feed} onScroll={onScroll} onClick={onClick} onKeyDown={onKeyDown}>
      <div className="feed-in" ref={inner}>
        {missed && <div className="banner warn reach-fail" role="alert">{missed} <button type="button" className="btn" onClick={() => setMissed(null)}>닫기</button></div>}
        {children}
        {s.error && <div className="banner err" role="alert">{s.error} <button type="button" className="btn" onClick={store.refresh}>다시 받기</button></div>}
        {s.hasMore && <button type="button" className="older" onClick={() => void store.loadOlder()}>{s.olderFailed ? "앞 말을 받지 못했어요 — 다시 받기" : "앞 말 50개 더 보기 (위로 올려도 돼요)"}</button>}
        {blank && cards.length === 0 && <p className="empty">아직 대화가 없어요. 아래에 첫 말을 쓰세요.</p>}
        <MovedContext value={onMoved}>
          <RunContext value={runs}><History items={s.items} trailing={s.trailing} kept={s.kept} room={room} people={people} undoLine={s.busy ? null : s.undoLine} /></RunContext>
          <LiveItems room={room} items={s.live} cards={cards} people={people} busy={s.busy} typing={typing} onClose={onClose} />
        </MovedContext>
        {s.undone && !s.busy && <UndoneLine room={room} undone={s.undone} onDone={redone} />}
        {undoWarning && <div className="banner warn undo-warning" role="alert">{undoWarning} <button type="button" className="btn" onClick={() => setUndoWarning(null)}>닫기</button></div>}
        {trust && <TrustLine room={room} />}
        {s.background.length > 0 && <BackgroundLine room={room} tasks={s.background} />}
      </div>
      {undoing && <UndoDialog room={room} plan={undoing} onClose={() => setUndoing(null)} onDone={undone} />}
      {shot && <Shot src={shot.src} label={shot.label} onClose={() => setShot(null)} />}
    </div>
  );
}

/** 세션 기록 + 기록에 없는 말(그때 자리에). 글이 흐르는 동안에는 다시 그리지 않는다. */
const History = memo(function History({ items, trailing, kept, room, people, undoLine }: { items: MessageJson[]; trailing: MessageJson[]; kept: Kept[]; room: string; people: People; undoLine: number | null }) {
  const left = [...kept];
  // 되돌리기 단추는 마지막 답에, 답이 없으면(중지 · 실패) 그 내 말에
  const undo = undoLine === null ? undefined : (items.findLast((m) => m.kind === "conductor" && !m.narration && (m.line ?? -1) > undoLine) ?? items.find((m) => m.line === undoLine))?.key;
  const rows: ReactNode[] = [];
  const put = (k: Kept) => rows.push(<Item key={k.item.key} i={k.item} room={room} people={people} />);
  for (const m of items) {
    while (left[0] && (m.line ?? -1) > left[0].after) put(left.shift()!);
    rows.push(<Message key={m.key} m={m} room={room} undo={m.key === undo} />);
  }
  trailing.forEach((m) => rows.push(<Message key={m.key} m={m} room={room} />));
  left.forEach(put);
  return <div className="history">{rows}</div>;
});

/** 답장할 말. 이름은 프로필이 아니라 고정 — 인용은 지휘자에게 가는 글이다. */
function quoteOf(msg: Element): Quote | null {
  const body = msg.querySelector<HTMLElement>(".body");
  if (!body) return null;
  const folded = [...body.querySelectorAll<HTMLDetailsElement>("details.widget-code:not([open])")]; // 접힌 위젯 원문도 읽게 잠깐 편다
  folded.forEach((d) => { d.open = true; });
  const text = body.innerText.trim();
  folded.forEach((d) => { d.open = false; });
  return {
    who: msg.matches(".relay") ? msg.getAttribute("aria-label")! : msg.matches(".user") ? "나" : "지휘자", when: (msg.querySelector(".who .when, :scope > .when")?.textContent ?? "").slice(0, 11),
    text: text.length > QuoteChars ? `${text.slice(0, QuoteChars)}…` : text,
  };
}
