import type { BgTaskView, BrowserView, LiveEvent, StepItem, TerminalView } from "../api-types";

/** 곁칸이 SSE로 받아 그리는 것. tasks는 답이 끝난 뒤에도 도는 백그라운드 작업. */
export interface SideLive { steps: StepItem[]; terminals: TerminalView[]; browser: BrowserView | null; tasks: BgTaskView[] }

export const noSideLive: SideLive = { steps: [], terminals: [], browser: null, tasks: [] };

export function sideLiveReducer(s: SideLive, ev: LiveEvent): SideLive {
  const tasks = ev.backgroundUntil ? (ev.tasks ?? []) : [];
  switch (ev.kind) {
    case "snapshot": return { steps: ev.steps ?? [], terminals: ev.terminals ?? [], browser: ev.browser ?? null, tasks };
    case "steps": return { ...s, steps: ev.steps ?? [] };
    case "terminals": return { ...s, terminals: ev.terminals ?? [] };
    case "browser": return { ...s, browser: ev.browser ?? null };
    case "background": return { ...s, tasks };
    case "end": return s.tasks.length ? { ...s, tasks: [] } : s;
    default: return s;
  }
}

/** SSE 알림을 직접 듣기 — 터미널 출력 · 브라우저 화면처럼 잦아서 상태로 두지 않는 것. 돌려준 함수로 그만 듣는다. */
export type Subscribe = (listener: (ev: LiveEvent) => void) => () => void;

/**
 * 돌고 있는 실행의 인자가 바뀌는 설정(권한 · 연결 · Unity) 앞의 확인. 취소면 null, 아니면 저장이 성공한 뒤 부를 함수
 * (남은 백그라운드 작업을 끝낸다 — 저장이 실패하면 부르지 않아 작업이 산다).
 */
export type AskRest = () => (() => Promise<unknown>) | null;
