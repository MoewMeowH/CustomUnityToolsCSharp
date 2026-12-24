import { useEffect, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import type { RoomInfoJson } from "../api-types";
import { getJson, post, roomUrl } from "../shared/api";
import { useRoomJson } from "../shared/useRoomJson";
import { Attachments } from "./Attachments";
import { BrowserTab } from "./BrowserTab";
import { Changes } from "./Changes";
import { Connections } from "./Connections";
import { Docs } from "./Docs";
import { Info } from "./Info";
import type { AskRest, SideLive, Subscribe } from "./live";
import { Runs } from "./Runs";
import { Terminals } from "./Terminals";

const tabNames = { steps: "단계", info: "방 정보", runs: "외부 실행", files: "첨부", docs: "문서", changes: "변경", mcp: "연결", term: "터미널", browser: "브라우저" };
type Tab = keyof typeof tabNames;
const allTabs = Object.keys(tabNames) as Tab[];
const tabKey = "hbchat.sideTab";
const savedTab = (): Tab => allTabs.find((t) => t === localStorage.getItem(tabKey)) ?? "steps";

interface DockProps { room: string; open: boolean; refresh: number; live: SideLive; subscribe: Subscribe; onClose: () => void }

/** 곁칸. 닫거나 다른 탭으로 가도 숨기기만 한다 — 쓰던 글 · 읽던 자리 · 터미널 화면이 남게. 보이는 탭의 것만 서버에서 받는다. */
export function Dock({ room, open, refresh, live, subscribe, onClose }: DockProps) {
  const info = useRoomJson<RoomInfoJson>(room, "InfoJson", open, refresh);
  const [picked, setPicked] = useState(savedTab);
  const tabs = allTabs.filter((t) => t !== "browser" || info.data?.runsCommands);
  const tab = tabs.includes(picked) ? picked : "steps";
  const [visited, setVisited] = useState<ReadonlySet<Tab>>(new Set());
  if (open && !visited.has(tab)) setVisited(new Set(visited).add(tab));
  const [diff, setDiff] = useState<string | null>(null);
  const [doc, setDoc] = useState<string | null>(null);
  const peers = useRepoPeers(room, subscribe);

  const pick = (t: Tab) => { setPicked(t); localStorage.setItem(tabKey, t); };
  const list = useRef<HTMLDivElement>(null);
  const onKeys = (e: KeyboardEvent) => {
    const step = e.key === "ArrowRight" ? 1 : e.key === "ArrowLeft" ? -1 : 0;
    if (!step) return;
    e.preventDefault();
    const next = tabs[(tabs.indexOf(tab) + step + tabs.length) % tabs.length]!;
    pick(next);
    list.current?.querySelector<HTMLElement>(`[data-tab="${next}"]`)?.focus();
  };
  const askRest: AskRest = () => {
    const n = live.tasks.length;
    if (n === 0) return async () => {};
    if (!confirm(`백그라운드 작업 ${n}개가 돌고 있습니다. 이 설정을 바꾸면 그 작업을 끝내고(지금 답하는 중이면 그 답이 끝난 뒤) 다음 말부터 새로 시작합니다. 바꿀까요?`)) return null;
    return () => post(room, "EndRest", {});
  };

  const running = live.terminals.filter((t) => t.running).length;
  const label = (t: Tab) => t === "term" && running ? `터미널 ${running}` : t === "browser" && live.browser?.open ? "브라우저 ●" : tabNames[t];
  const panel = (t: Tab): ReactNode => {
    const shown = open && t === tab;
    const props = { room, shown, refresh };
    switch (t) {
      case "steps": return <Steps live={live} />;
      case "info": return <Info room={room} info={info} askRest={askRest} />;
      case "runs": return <Runs {...props} />;
      case "files": return <Attachments {...props} />;
      case "docs": return <Docs {...props} open={doc} onOpen={setDoc} />;
      case "changes": return <Changes {...props} open={diff} onOpen={setDiff} />;
      case "mcp": return <Connections {...props} askRest={askRest} />;
      case "term": return <Terminals room={room} list={live.terminals} shown={shown} shells={info.data?.shells ?? []} agents={!!info.data?.runsCommands} infoError={info.data ? null : info.error} onRetry={info.reload} subscribe={subscribe} />;
      case "browser": return <BrowserTab {...props} view={live.browser} subscribe={subscribe} />;
    }
  };
  const wide = (tab === "changes" && diff !== null) || (tab === "docs" && doc !== null);
  return (
    <aside className={wide ? "dock-host wide" : "dock-host"} aria-label="곁칸" hidden={!open}>
      <div className="dock-head">
        <div className="dock-tabs" role="tablist" aria-label="곁칸 탭" ref={list} onKeyDown={onKeys}>
          {tabs.map((t) => (
            <button key={t} type="button" role="tab" id={`tab-${t}`} data-tab={t} aria-controls={`panel-${t}`} aria-selected={t === tab} tabIndex={t === tab ? 0 : -1} onClick={() => pick(t)}>
              {label(t)}
              {t === "changes" && peers.length > 0 && <span className="tab-dot" role="img" title={`같은 저장소에서 작업 중: ${peers.join(", ")}`} aria-label="같은 저장소에서 다른 방이 작업 중" />}
            </button>
          ))}
        </div>
        <button type="button" className="btn push" aria-label="곁칸 닫기" title="곁칸 닫기 (Esc)" onClick={onClose}>✕</button>
      </div>
      {tabs.map((t) => visited.has(t) && <section key={t} className="dock-panel" role="tabpanel" id={`panel-${t}`} aria-labelledby={`tab-${t}`} hidden={t !== tab}>{panel(t)}</section>)}
    </aside>
  );
}

const stepMarks: Record<string, [string, string]> = { completed: ["✓", "끝남"], in_progress: ["▸", "하는 중"] };

function Steps({ live }: { live: SideLive }) {
  if (live.steps.length === 0) return <div className="scroll"><p className="muted">지휘자가 할 일 도구로 단계를 만들면 여기에 보입니다.</p></div>;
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

/** 같은 저장소에서 작업 중인 다른 방 이름. 방 목록 신호는 잦아서 1초로 모은다. */
function useRepoPeers(room: string, subscribe: Subscribe): string[] {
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
