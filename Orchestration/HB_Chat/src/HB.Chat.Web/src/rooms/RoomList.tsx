import { Fragment, useState, type RefObject } from "react";
import type { LimitsJson, RoomRow, SideJson } from "../api-types";
import { errorText, post } from "../shared/api";
import { listTime } from "../shared/format";
import { Icon } from "../shared/Icons";
import { inApp, type Go } from "../shared/nav";
import { useStoredSet } from "../shared/stored";
import { LimitAlerts, Limits } from "./Limits";
import { SearchHits } from "./Search";

export const stateText = (r: RoomRow) =>
  r.activity === "Approval" ? (r.face === "Question" ? "답 기다림" : "승인 기다림")
  : r.activity === "Busy" ? `실행 중${r.steps ? ` ${r.steps}` : ""}`
  : r.background > 0 ? `백그라운드 ${r.background}` // 답은 끝났고 작업이 돈다
  : r.failed ? "실패" : "";

const dotOf = (r: RoomRow) => (r.activity === "Approval" ? "warn" : r.activity === "Busy" ? "ok" : r.background > 0 ? "rest" : "err");
const isWaiting = (r: RoomRow) => r.activity === "Approval";
const isRunning = (r: RoomRow) => r.activity === "Busy";
const count = (n: number) => (n > 99 ? "99+" : String(n));

interface ListProps {
  rooms: RoomRow[] | null; error: string | null; side: SideJson | null; limits: LimitsJson | null; current: string | null; oldUrl: string;
  company: boolean; onCompany: (on: boolean) => void; search: RefObject<HTMLInputElement | null>;
  onPick: (id: string, line?: number) => void; onHide: () => void; onReload: () => void; go: Go;
}

export function RoomList(p: ListProps) {
  const { rooms, side, current, go } = p;
  const [query, setQuery] = useState("");
  const [picking, setPicking] = useState<ReadonlySet<string> | null>(null); // "고르기" 중이면 고른 방들
  const [moving, setMoving] = useState(false); // 고른 방을 휴지통에 넣는 중
  const searching = query.trim() !== "";
  const waiting = rooms?.filter(isWaiting).length ?? 0;
  const link = inApp(go);
  const toggle = (id: string) => setPicking((now) => {
    const next = new Set(now);
    if (!next.delete(id)) next.add(id);
    return next;
  });
  return (
    <nav className="sidebar" aria-label="방 목록">
      <div className="side-head">
        <a className="brand" href="/v2" onClick={link}>HB Chat</a>{waiting > 0 && <span className="r-badge">기다림 {waiting}</span>}
        <a className="btn push new-room" href="/v2" onClick={link}><Icon name="plus" size={14} />새 방</a>
        <button type="button" className="btn hide-btn" title="방 목록 접기 (Ctrl+B)" aria-label="방 목록 접기" onClick={p.onHide}><Icon name="sidebar" /></button>
      </div>
      {side?.cliBanner && <a className="side-banner warn" href="/v2/settings#cli" onClick={link}>{side.cliBanner}</a>}
      {p.limits && <LimitAlerts alerts={p.limits.alerts} />}
      {p.error && <p className="error-line side-error" role="alert">방 목록을 받지 못했습니다 — {p.error}</p>}
      <input ref={p.search} type="search" className="field search" aria-label="검색" placeholder="방 · 대화 검색" maxLength={100} value={query} onChange={(e) => setQuery(e.target.value)}
        onKeyDown={(e) => { if (e.key === "Escape" && !e.nativeEvent.isComposing) { e.stopPropagation(); setQuery(""); } }} />
      {!!rooms?.length && (picking
        ? <TrashPicked hidden={searching} busy={moving} onBusy={setMoving} rooms={rooms.filter((r) => picking.has(r.id))} onDone={(left) => { setPicking(left.size ? left : null); p.onReload(); }} onCancel={() => setPicking(null)} go={go} />
        : !searching && <div className="list-tools"><span className="muted">방 {rooms.length}개</span><button type="button" className="link push" title="여러 방을 골라 한 번에 휴지통으로" onClick={() => setPicking(new Set())}>고르기</button></div>)}
      {searching ? <SearchHits query={query.trim()} onPick={p.onPick} /> : (
        <div className="rooms">
          {!rooms && !p.error && <p className="muted" role="status">방 목록을 받는 중…</p>}
          {rooms?.length === 0 && <p className="muted">방이 없습니다.</p>}
          {rooms && <Groups rooms={rooms} current={current} picked={picking} locked={moving} onPick={(id) => (picking ? toggle(id) : p.onPick(id))} />}
        </div>
      )}
      <Limits limits={p.limits} />
      <div className="side-foot">
        <a href="/v2/trash" title="휴지통 (30일 뒤 지움)" onClick={link}><Icon name="trash" size={14} />휴지통{side ? ` ${side.trash}` : ""}</a>
        <a href="/v2/settings" onClick={link}><Icon name="settings" size={14} />설정</a>
        <a href={p.oldUrl} title="같은 것을 옛 화면에서"><Icon name="external" size={14} />옛 화면</a>
        <label className="push" title="지휘자 표정 · 스티커를 숨깁니다 (이 브라우저에만 저장)">회사 <input type="checkbox" role="switch" className="switch" aria-label="회사 모드" checked={p.company} onChange={(e) => p.onCompany(e.target.checked)} /></label>
      </div>
    </nav>
  );
}

interface ItemProps { current: string | null; picked: ReadonlySet<string> | null; locked: boolean; onPick: (id: string) => void }

/** 총괄 방과 그 아래 하위 방들. 총괄 방이 목록에 없으면(휴지통) 하위 방은 제자리에. 차례는 가족 중 가장 최근 것 (받은 목록이 최근 순). */
function families(rooms: RoomRow[]) {
  const byId = new Map(rooms.map((r) => [r.id, r]));
  const tops = new Map<string, { top: RoomRow; subs: RoomRow[] }>();
  for (const r of rooms) {
    const lead = r.lead ? byId.get(r.lead) : undefined;
    const top = lead && !lead.lead ? lead : r;
    if (!tops.has(top.id)) tops.set(top.id, { top, subs: [] });
    if (top !== r) tops.get(top.id)!.subs.push(r);
  }
  return [...tops.values()];
}

const flip = (id: string) => (now: ReadonlySet<string>) => { const next = new Set(now); if (!next.delete(id)) next.add(id); return next; };

/** 작업 폴더가 둘 이상이면 폴더별 묶음 (하위 방은 총괄 방의 폴더에). 접어도 기다리는 방과 지금 방은 남긴다. */
function Groups({ rooms, ...item }: { rooms: RoomRow[] } & ItemProps) {
  const [closed, setClosed] = useStoredSet("hbchat.wsClosed");
  const [folded, setFolded] = useStoredSet("hbchat.subsClosed"); // 하위 방을 접은 총괄 방
  const groups = new Map<string, ReturnType<typeof families>>(); // 받은 목록이 최근 순이라 묶음도 최근 순
  for (const f of families(rooms)) groups.set(f.top.workspace.toLowerCase(), [...(groups.get(f.top.workspace.toLowerCase()) ?? []), f]);
  const draw = (list: ReturnType<typeof families>, shut: boolean) => list.map(({ top, subs }) => {
    const closed = folded.has(top.id);
    const waiting = subs.filter(isWaiting).length;
    const running = subs.filter(isRunning).length;
    const stays = (r: RoomRow) => isWaiting(r) || r.id === item.current;
    return (
      <Fragment key={top.id}>
        {(!shut || stays(top)) && <Room r={top} {...item} />}
        {!shut && subs.length > 0 && (
          <button type="button" className="sub-head" data-subs={top.id} aria-expanded={!closed} onClick={() => setFolded(flip(top.id))}>
            <Icon name={closed ? "chevronRight" : "chevronDown"} size={13} />하위 방 {subs.length}{waiting > 0 && <span className="warn-text">답 기다림 {waiting}</span>}{running > 0 && <span className="run-text">실행 중 {running}</span>}
          </button>
        )}
        {subs.filter((r) => !(shut || closed) || stays(r)).map((r) => <Room key={r.id} r={r} sub {...item} />)}
      </Fragment>
    );
  });
  if (groups.size <= 1) return [...groups.values()].flatMap((list) => draw(list, false));
  return [...groups].map(([key, fams]) => {
    const list = fams.flatMap((f) => [f.top, ...f.subs]);
    const shut = closed.has(key);
    const waiting = list.filter(isWaiting).length;
    const running = list.filter(isRunning).length;
    const unread = list.reduce((n, r) => n + r.unread, 0);
    return (
      <section key={key} className="ws" data-ws={key}>
        <button type="button" className="ws-head" aria-expanded={!shut} onClick={() => setClosed(flip(key))}>
          <Icon name={shut ? "chevronRight" : "chevronDown"} size={13} /><span className="cut">{fams[0]!.top.workspace}</span><span className="muted">({list.length})</span>
          {waiting > 0 && <span className="warn-text">답 기다림 {waiting}</span>}
          {running > 0 && <span className="run-text">실행 중 {running}</span>}
          {unread > 0 && <span className="r-badge push" title="안 읽은 지휘자 말">{count(unread)}</span>}
        </button>
        {draw(fams, shut)}
      </section>
    );
  });
}

function Room({ r, sub, current, picked, locked, onPick }: { r: RoomRow; sub?: boolean } & ItemProps) {
  const state = stateText(r);
  const inner = (
    <>
      <span className="av">
        {r.faceUrl ? <img src={r.faceUrl} alt="" /> : [...r.title][0]}
        {state && <i className={`dot ${dotOf(r)}`} />}
      </span>
      <span className="r-meta">
        <span className="r-top"><span className="r-name">{r.title}</span>{r.unread > 0 && <span className="r-badge" title="안 읽은 지휘자 말">{count(r.unread)}</span>}<time className="r-time" dateTime={r.lastAt}>{listTime(r.lastAt)}</time></span>
        <span className="r-sub">{state && <><span className={isWaiting(r) ? "r-state warn" : isRunning(r) ? "r-state run" : "r-state"}>{state}</span> </>}{r.preview || (!state && "아직 대화 없음")}</span>
        {r.statusLine && <span className={r.needsYou ? "r-line warn-text" : "r-line"} title={r.statusLine}>{r.needsYou && "할 일: "}{r.statusLine}</span>}
      </span>
    </>
  );
  const on = r.id === current;
  const cls = `room${sub ? " sub" : ""}${on ? " on" : ""}${isWaiting(r) ? " waits" : isRunning(r) ? " runs" : ""}`;
  if (picked) return <label className={cls} data-room={r.id}><input type="checkbox" aria-label={`${r.title} 고르기`} checked={picked.has(r.id)} disabled={locked} onChange={() => onPick(r.id)} />{inner}</label>;
  return <a href={`/v2/room/${r.id}`} className={cls} aria-current={on ? "page" : undefined} data-room={r.id} onClick={inApp(() => onPick(r.id))}>{inner}</a>;
}

/** 고른 방들을 휴지통으로. 못 넣은 방(실행 중 등)은 까닭과 함께 고른 채로 남긴다. */
function TrashPicked({ rooms, hidden, busy, onBusy, onDone, onCancel, go }: { rooms: RoomRow[]; hidden: boolean; busy: boolean; onBusy: (on: boolean) => void; onDone: (left: ReadonlySet<string>) => void; onCancel: () => void; go: Go }) {
  const [failed, setFailed] = useState<string[]>([]);
  const trash = async () => {
    if (!confirm(`고른 방 ${rooms.length}개를 휴지통에 넣을까요?\n30일 뒤 방 목록에서 지웁니다 (세션 기록은 남음). 그 전에는 휴지통에서 되살릴 수 있습니다.`)) return;
    onBusy(true);
    const left = new Set<string>();
    const why: string[] = [];
    for (const r of rooms) {
      try { await post(r.id, "Trash", {}); } catch (e) { left.add(r.id); why.push(`${r.title}: ${errorText(e)}`); }
    }
    onBusy(false);
    setFailed(why);
    if (rooms.some((r) => !left.has(r.id) && location.pathname === `/v2/room/${r.id}`)) go("/v2"); // 넣는 동안 다른 방으로 갔으면 그대로
    onDone(left);
  };
  return (
    <div className="list-tools picking" hidden={hidden}>
      <button type="button" className="btn danger" disabled={busy || rooms.length === 0} onClick={() => void trash()}>{busy ? "넣는 중…" : `휴지통으로 (${rooms.length})`}</button>
      <button type="button" className="btn" disabled={busy} onClick={onCancel}>그만</button>
      {failed.map((f) => <p key={f} className="error-line" role="alert">{f}</p>)}
    </div>
  );
}
