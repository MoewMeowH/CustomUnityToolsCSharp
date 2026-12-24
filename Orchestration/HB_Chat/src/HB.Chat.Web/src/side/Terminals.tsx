import { useEffect, useRef, useState } from "react";
import type { OptionJson, TerminalView } from "../api-types";
import { errorText, post } from "../shared/api";
import type { Subscribe } from "./live";
import { loadXterm, TermScreen } from "./xterm";

const stateText = (t: TerminalView) => t.running ? "실행 중" : t.stoppedBy ? `중지됨 (${t.stoppedBy})` : `끝남 (코드 ${t.exitCode})`;

interface TerminalsProps { room: string; list: TerminalView[]; shown: boolean; shells: OptionJson[]; agents: boolean; subscribe: Subscribe }

/** 터미널 탭: 내 셸(입력 받음)과 지휘자가 띄운 프로세스(읽기 전용). 고르지 않은 것도 숨기기만 해서 화면이 남는다. */
export function Terminals({ room, list, shown, shells, agents, subscribe }: TerminalsProps) {
  const [picked, setPicked] = useState<{ id: string } | null>(null); // 사용자가 고를 때마다 새 객체 — 그때만 초점을 옮긴다
  const [error, setError] = useState<string | null>(null);
  const now = list.find((t) => t.id === picked?.id) ?? list.at(-1);
  const act = async (handler: string, fields: Record<string, string>) => {
    setError(null);
    try { return await post(room, handler, fields); } catch (e) { setError(errorText(e)); return null; }
  };
  const openShell = async (shell: string) => {
    const res = await act("TerminalOpen", { shell });
    if (res) setPicked({ id: ((await res.json()) as { id: string }).id });
  };
  return (
    <div className="terms">
      <div className="term-tabs">
        {list.map((t) => (
          <button key={t.id} type="button" className={t.running ? "btn" : "btn ended"} data-term={t.id} aria-pressed={t === now} title={`${t.kind === "Agent" ? `${t.command} (읽기 전용)` : "내 셸"} — ${stateText(t)}`} onClick={() => setPicked({ id: t.id })}>
            {t.kind === "Agent" && <i>지휘자 · </i>}{t.name}
          </button>
        ))}
        {shells.map((s) => <button key={s.value} type="button" className="btn" data-shell={s.value} title={`새 ${s.label} (작업 폴더에서)`} onClick={() => void openShell(s.value)}>+ {s.label}</button>)}
      </div>
      {error && <p className="error-line" role="alert">{error}</p>}
      {now ? (
        <div className="dock-tools">
          <span className="cut" title={now.command}>{now.name} · {stateText(now)}{now.kind === "Agent" && ` · 지휘자 · ${now.command}`}</span>
          {now.running ? <button type="button" className="btn push" onClick={() => void act("TerminalStop", { term: now.id })}>중지</button>
            : <button type="button" className="btn push" onClick={() => void act("TerminalClose", { term: now.id })}>닫기</button>}
        </div>
      ) : <p className="muted">+ 단추로 작업 폴더에서 셸을 엽니다.{agents && " 지휘자가 서버를 띄우면 '지휘자' 탭으로 보입니다 (읽기 전용)."}</p>}
      {list.map((t) => <Screen key={t.id} room={room} id={t.id} shell={t.kind === "Shell"} shown={shown && t === now} focus={t.id === picked?.id ? picked : null} subscribe={subscribe} />)}
    </div>
  );
}

interface ScreenProps { room: string; id: string; shell: boolean; shown: boolean; focus: object | null; subscribe: Subscribe }

function Screen({ room, id, shell, shown, focus, subscribe }: ScreenProps) {
  const box = useRef<HTMLDivElement>(null);
  const [started, setStarted] = useState(shown); // 처음 보일 때 만든다
  if (shown && !started) setStarted(true);
  const [screen, setScreen] = useState<TermScreen | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    if (!started) return;
    let made: TermScreen | null = null;
    let gone = false;
    loadXterm().then(() => {
      if (gone) return;
      made = new TermScreen(box.current!, room, id, shell, setError);
      setScreen(made);
    }, () => { if (!gone) setError("터미널 화면(xterm.js)을 불러오지 못했습니다."); });
    return () => { gone = true; made?.dispose(); setScreen(null); };
  }, [room, id, shell, started, attempt]);
  useEffect(() => {
    if (!screen) return;
    return subscribe((ev) => {
      if (ev.kind === "term-out" && ev.termId === id) screen.receive(ev.offset ?? 0, ev.data ?? "");
      if (ev.kind === "snapshot") void screen.load(); // 끊긴 사이 출력은 알림으로 오지 않았다
    });
  }, [screen, id, subscribe]);
  useEffect(() => {
    // 그사이 다른 곳(입력칸)에서 치고 있으면 초점을 빼앗지 않는다
    const at = document.activeElement;
    if (screen && shell && focus && (at === document.body || at?.closest(".dock-host"))) screen.focus();
  }, [screen, shell, focus]);
  const retry = () => {
    setError(null);
    if (screen) void screen.load(); else setAttempt((n) => n + 1);
  };
  return (
    <div className="term-pane" hidden={!shown}>
      {error && <p className="error-line" role="alert">{error} <button type="button" className="btn" onClick={retry}>다시</button></p>}
      <div className="term-host" ref={box} />
    </div>
  );
}
