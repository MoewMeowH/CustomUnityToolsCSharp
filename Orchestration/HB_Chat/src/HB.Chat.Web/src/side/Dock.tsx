import { useEffect, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import type { RoomInfoJson, RoomRow } from "../api-types";
import type { FileAt } from "../chat/fileRefs";
import type { Spot } from "../chat/Find";
import { Icon } from "../shared/Icons";
import { useRoomJson } from "../shared/useRoomJson";
import { Attachments } from "./Attachments";
import { BrowserTab } from "./BrowserTab";
import { Changes } from "./Changes";
import { Connections } from "./Connections";
import { Docs } from "./Docs";
import { Info } from "./Info";
import type { AskRest, SideLive, Subscribe } from "./live";
import { Runs } from "./Runs";
import { SubRooms } from "./SubRooms";
import { Terminals } from "./Terminals";

const tabNames = {
  subs: "하위 방", steps: "진행 단계", changes: "변경 내용", docs: "문서 (계획서 · 로그)", runs: "외부 실행 기록", files: "첨부 파일",
  term: "터미널", browser: "지휘자 브라우저", mcp: "연결 (MCP · Unity)", info: "방 정보",
};
type Tab = keyof typeof tabNames; // 아이콘 이름이기도 하다
const allTabs = Object.keys(tabNames) as Tab[];
const tabKey = "hbchat.sideTab";
const savedTab = (): Tab => allTabs.find((t) => t === localStorage.getItem(tabKey)) ?? "steps";

interface DockProps { room: string; open: boolean; railHides: boolean; busy: boolean; refresh: number; live: SideLive; peers: string[]; lead: string; subs: RoomRow[]; onPick: (id: string) => void; askRest: AskRest; subscribe: Subscribe; file: FileAt | null; onFile: (file: FileAt | null) => void; run: { id: string } | null; onRun: (run: { id: string } | null) => void; onGo: (spot: Spot) => void; onSaved: () => void; onOpen: (open: boolean) => void; onClose: () => void }

/** 곁칸: 본문과 오른쪽 아이콘 줄. 760px보다 넓으면 닫아도 아이콘 줄이 남는다. 닫거나 다른 탭으로 가도 숨기기만 한다 — 쓰던 글 · 읽던 자리 · 터미널 화면이 남게. 보이는 탭의 것만 서버에서 받는다. */
export function Dock({ room, open, railHides, busy, refresh, live, peers, lead, subs, onPick, askRest, subscribe, file, onFile, run, onRun, onGo, onSaved, onOpen, onClose }: DockProps) {
  const info = useRoomJson<RoomInfoJson>(room, "InfoJson", open || !railHides, `${refresh} ${lead}`); // 브라우저 · 하위 방 아이콘을 보일지도 여기서 온다 — 아이콘 줄이 보이면 받고, 딸린 총괄 방이 바뀌면 다시 받는다
  const [picked, setPicked] = useState(savedTab);
  const tabs = allTabs.filter((t) => (t === "browser" ? info.data?.runsCommands : t !== "subs" || info.data?.canLead !== false || subs.length > 0)); // 하위 방 아이콘은 맨 위라, 둘 수 없는 방인 것을 안 뒤에 뺀다 (보통 방에서 아래 아이콘이 밀리지 않게)
  const [subsHere, setSubsHere] = useState(false); // 기억한 탭이 "하위 방"이어도, 하위 방이 없는 방에서는 여기서 고른 때만 연다
  if (!subsHere && subs.length > 0) setSubsHere(true);
  const tab = tabs.includes(picked) && (picked !== "subs" || subsHere) ? picked : "steps";
  const [visited, setVisited] = useState<ReadonlySet<Tab>>(new Set());
  if (open && !visited.has(tab)) setVisited(new Set(visited).add(tab));
  const [diff, setDiff] = useState<string | null>(null);
  const [doc, setDoc] = useState<string | null>(null);
  const [shownFile, setShownFile] = useState(file); // 대화에서 파일을 누르면 문서 탭으로
  if (file !== shownFile) { setShownFile(file); if (file) setPicked("docs"); }
  const [shownRun, setShownRun] = useState(run); // 실행 줄을 누르면 외부 실행 탭으로
  if (run !== shownRun) { setShownRun(run); if (run) setPicked("runs"); }

  const pick = (t: Tab) => { setPicked(t); if (t === "subs") setSubsHere(true); localStorage.setItem(tabKey, t); };
  // 닫혀 있으면 그 탭으로 열고, 열린 탭을 다시 누르면 접는다 (아이콘 줄까지 사라지는 좁은 창은 빼고)
  const press = (t: Tab) => {
    const same = open && t === tab;
    pick(t);
    if (!open) onOpen(true);
    else if (same && !railHides) onOpen(false);
  };
  const rail = useRef<HTMLDivElement>(null);
  const onKeys = (e: KeyboardEvent) => {
    const at = tabs.indexOf(tab);
    const to = { ArrowDown: at + 1, ArrowUp: at - 1, Home: 0, End: -1 }[e.key];
    if (to === undefined) return;
    e.preventDefault();
    const next = tabs.at(to % tabs.length)!;
    pick(next);
    rail.current?.querySelector<HTMLElement>(`[data-tab="${next}"]`)?.focus();
  };
  // 창이 낮으면 아이콘 줄이 구른다 — 고른 탭은 늘 보이게
  useEffect(() => { if (open) rail.current?.querySelector(`[data-tab="${tab}"]`)?.scrollIntoView({ block: "nearest" }); }, [open, tab]);
  const running = live.terminals.filter((t) => t.running).length;
  const waiting = subs.filter((r) => r.activity === "Approval").length;
  /** 아이콘 위의 수 · 점과 그 뜻. 멈춘 턴의 단계는 "하는 중"으로 남아 있어 답하는 동안에만 점을 켠다. */
  const mark = (t: Tab): { text: string; count?: number; dot?: string } | null =>
    t === "subs" && waiting ? { text: `답 기다림 ${waiting}`, count: waiting }
    : t === "term" && running ? { text: `실행 중 ${running}`, count: running }
    : t === "steps" && busy && live.steps.some((s) => s.status === "in_progress") ? { text: "하는 중", dot: "now" }
    : t === "changes" && peers.length ? { text: `같은 저장소에서 작업 중: ${peers.join(", ")}`, dot: "warn" }
    : t === "browser" && live.browser?.open ? { text: "열림", dot: "on" } : null;
  const panel = (t: Tab): ReactNode => {
    const shown = open && t === tab;
    const props = { room, shown, refresh };
    switch (t) {
      case "steps": return <Steps live={live} />;
      case "subs": return <SubRooms {...props} rows={subs} inWorktree={!!info.data?.branch} subscribe={subscribe} onPick={onPick} />;
      case "info": return <Info room={room} info={{ ...info, reload: onSaved }} askRest={askRest} />;
      case "runs": return <Runs {...props} open={run} onOpen={onRun} onGo={onGo} />;
      case "files": return <Attachments {...props} />;
      case "docs": return <Docs {...props} open={doc} onOpen={setDoc} file={file} onFile={onFile} />;
      case "changes": return <Changes {...props} open={diff} onOpen={setDiff} />;
      case "mcp": return <Connections {...props} askRest={askRest} />;
      case "term": return <Terminals room={room} list={live.terminals} shown={shown} shells={info.data?.shells ?? []} agents={!!info.data?.runsCommands} infoError={info.data ? null : info.error} onRetry={info.reload} subscribe={subscribe} />;
      case "browser": return <BrowserTab {...props} view={live.browser} subscribe={subscribe} />;
    }
  };
  const wide = (tab === "changes" && diff !== null) || (tab === "docs" && (doc !== null || file !== null)) || (tab === "runs" && run !== null);
  const size = wide ? " wide" : "";
  return (
    <aside className={`dock-wrap${size}`} aria-label="곁칸" hidden={railHides && !open}>
      <div className={`dock-host${size}`} hidden={!open}>
        <div className="dock-head">
          <h2 className="dock-title cut">{tabNames[tab]}</h2>
          <button type="button" className="btn push" aria-label="곁칸 닫기" title="곁칸 닫기 (Esc)" onClick={onClose}><Icon name="x" /></button>
        </div>
        {tabs.map((t) => visited.has(t) && <section key={t} className="dock-panel" role="tabpanel" id={`panel-${t}`} aria-labelledby={`tab-${t}`} hidden={t !== tab}>{panel(t)}</section>)}
      </div>
      <div className="dock-rail" role="tablist" aria-orientation="vertical" aria-label="곁칸 탭" ref={rail} onKeyDown={onKeys}>
        {tabs.map((t) => {
          const m = mark(t);
          const name = m ? `${tabNames[t]} — ${m.text}` : tabNames[t];
          return (
            <button key={t} type="button" role="tab" id={`tab-${t}`} data-tab={t} title={name} aria-label={name} aria-controls={`panel-${t}`} aria-selected={open && t === tab} aria-expanded={t === tab ? open : undefined} tabIndex={t === tab ? 0 : -1} onClick={() => press(t)}>
              <Icon name={t} size={18} />
              {m?.count && <span className="tab-count">{m.count}</span>}
              {m?.dot && <span className={`tab-dot ${m.dot}`} />}
            </button>
          );
        })}
      </div>
    </aside>
  );
}

const stepMarks: Record<string, [ReactNode, string]> = { completed: [<Icon name="check" size={13} />, "끝남"], in_progress: [<Icon name="chevronRight" size={13} />, "하는 중"] };

function Steps({ live }: { live: SideLive }) {
  if (live.steps.length === 0) return <div className="scroll"><p className="muted">지휘자가 작업 단계를 만들면 여기에 보여요.</p></div>;
  return (
    <div className="scroll">
      <p className="muted">{live.steps.filter((s) => s.status === "completed").length} / {live.steps.length} 끝남</p>
      <ol className="steps">
        {live.steps.map((s) => {
          const [mark, name] = stepMarks[s.status] ?? ["○", "남음"];
          return <li key={s.id} className={s.status}><span role="img" aria-label={name}>{mark}</span><span>{s.subject}</span></li>;
        })}
      </ol>
    </div>
  );
}
