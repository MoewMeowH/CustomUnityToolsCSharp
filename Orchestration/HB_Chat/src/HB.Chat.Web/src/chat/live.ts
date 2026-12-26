import type { ChipJson, LiveEvent, MessageJson, ShownView, SubagentBubble, TaskEvent } from "../api-types";

/** 진행 중인 턴의 한 칸. 기록(MessageJson)이 오면 그것으로 바뀐다. */
export type LiveItem = { key: string } & (
  | { kind: "user"; text: string; failed?: boolean }
  /** 지휘자 글. unsaved는 중지 · 실패로 세션 기록에 들어가지 않은 글. */
  | { kind: "talk"; text: string; chips: ChipJson[]; narration?: boolean; unsaved?: boolean }
  | { kind: "run"; run: MessageJson }
  /** 지휘자가 보여 준 파일. key는 기록의 말풍선과 같다. */
  | { kind: "files"; shown: ShownView }
  /** recorded면 턴이 끝날 때 기록 속 줄로 바뀐다. */
  | { kind: "line"; text: string; warn?: boolean; recorded?: boolean; room?: string }
  | { kind: "task"; task: TaskEvent }
  | { kind: "sub"; sub: SubagentBubble }
  /** open은 아직 답하지 않은 질문. */
  | { kind: "card"; id: string; open: boolean }
  | { kind: "shell"; command: string; output: string; state?: string; ok?: boolean }
);
type Bare<T> = T extends unknown ? Omit<T, "key"> : never;
export type Kind<K extends LiveItem["kind"]> = Extract<LiveItem, { kind: K }>;

const MaxChips = 20, MaxSaid = 30, MaxShellChars = 30000;

let made = 0;
export const item = (i: Bare<LiveItem>, key = `live:${++made}`): LiveItem => ({ ...i, key }) as LiveItem;

/** MCP 도구 이름은 도구 이름만: mcp__서버__도구 → 도구 (서버 RoomList.ShortTool과 같음). */
export function shortTool(name: string): string {
  const cut = name.startsWith("mcp__") ? name.indexOf("__", 5) : -1;
  return cut > 0 && cut + 2 < name.length ? name.slice(cut + 2) : name;
}

/** 스티커 태그는 기록에서 그림으로 바뀐다 — 흐르는 동안에는 감춘다. */
export const hideTags = (text: string) =>
  text.includes("[[icon:") ? text.replace(/\[\[icon:[^\[\]<>"\s]{1,40}\]\]/g, "").replace(/\n{3,}$/, "\n\n") : text;

export function addChip(chips: ChipJson[], label: string): ChipJson[] {
  const last = chips.at(-1);
  if (last && last.count > 0 && last.label === label) return [...chips.slice(0, -1), { label, count: last.count + 1 }];
  const next = [...chips, { label, count: 1 }];
  const old = next[0]!.count === 0 ? next.shift() : undefined; // 접힌 묶음 "앞 N개"
  if (next.length <= MaxChips) return old ? [old, ...next] : next;
  const folded = next.splice(0, next.length - MaxChips);
  const n = (old ? Number(/\d+/.exec(old.label)?.[0]) : 0) + folded.reduce((sum, c) => sum + c.count, 0);
  return [{ label: `앞 ${n}개`, count: 0 }, ...next];
}

/** 이어 쓸 지휘자 말풍선: 맨 뒤 칸일 때만. 뒤에 다른 것이 붙었으면 새 말풍선으로 — 옛 자리에 이어 쓰면 새 글이 위로 숨는다. */
function openTalk(items: LiveItem[]): Kind<"talk"> | undefined {
  const last = items.at(-1);
  return last?.kind === "talk" && !last.narration ? last : undefined;
}
const swapLast = (items: LiveItem[], next: LiveItem) => [...items.slice(0, -1), next];
const swap = (items: LiveItem[], next: LiveItem) => items.map((i) => (i.key === next.key ? next : i));

/** 알림 하나를 진행 칸에 반영한다. 턴의 시작 · 끝 · 다시 붙기는 store.ts가 한다. */
export function reduceLive(items: LiveItem[], ev: LiveEvent): LiveItem[] {
  switch (ev.kind) {
    case "delta": {
      const talk = openTalk(items);
      if (talk?.text) return swapLast(items, { ...talk, text: talk.text + (ev.text ?? "") });
      const text = (ev.text ?? "").trimStart(); // 글 블록 사이 빈 줄 — 새 말풍선 맨 앞이면 띄울 것이 없다
      if (!text) return items;
      return talk ? swapLast(items, { ...talk, text }) : [...items, item({ kind: "talk", text, chips: [] })];
    }
    case "tool": {
      const label = shortTool(ev.text ?? "") + (ev.detail ? ` ${ev.detail}` : "");
      const talk = openTalk(items);
      return talk && !talk.text ? swapLast(items, { ...talk, chips: addChip(talk.chips, label) })
        : [...items, item({ kind: "talk", text: "", chips: addChip([], label) })];
    }
    case "narration": return [...items, item({ kind: "talk", text: ev.text ?? "", chips: [], narration: true })];
    case "denied": return [...items, item({ kind: "line", text: `거절됨 — ${ev.text ?? ""}`, warn: true, recorded: !!ev.logged })];
    case "background-closed": { // 답과 상관없는 때에 온다 — 쓰던 말풍선을 나누지 않게 그 앞에
      const line = item({ kind: "line", text: ev.text ?? "", warn: true, recorded: !!ev.logged });
      const talk = openTalk(items);
      return talk ? [...items.slice(0, -1), line, talk] : [...items, line];
    }
    case "repeat": return [...items, item({ kind: "line", text: ev.text ?? "", warn: true, recorded: !!ev.logged })];
    case "retry": return [...items, item({ kind: "line", text: ev.text ?? "" })];
    case "room-opened": return [...items, item({ kind: "line", text: ev.text ?? "", recorded: true, room: ev.detail ?? "" })];
    case "files": {
      const key = filesKey(ev);
      return items.some((i) => i.key === key) ? items : [...items, item({ kind: "files", shown: ev.files! }, key)];
    }
    case "approval":
    case "question": {
      const id = ev.approval?.id ?? ev.question?.id;
      return !id || items.some((i) => i.kind === "card" && i.id === id) ? items : [...items, item({ kind: "card", id, open: ev.kind === "question" }, `card:${id}`)];
    }
    case "question-done": return ev.ok ? items.map((i) => (i.kind === "card" && i.id === ev.question?.id ? { ...i, open: false } : i)) : items;
    case "agent": return ev.task ? reduceTask(items, ev.task) : items;
    case "subagent-said": {
      const at = findSub(items, ev.taskId);
      if (!at || at.sub.done || !ev.text) return items;
      return swap(items, { ...at, sub: { ...at.sub, said: [...at.sub.said, { text: ev.text, narration: !!ev.narration }].slice(-MaxSaid) } });
    }
    case "subagents": { // 서버 목록으로 도는 것만 갈아 끼운다. 끝난 것은 기록이 올 때까지 둔다
      const list = ev.subagents ?? [];
      const kept = items.filter((i) => i.kind !== "sub" || (i.sub.done && !list.some((b) => b.taskId === i.sub.taskId)));
      return [...kept, ...list.map(subItem)];
    }
    case "shell-start": return ev.shell ? [...items.filter((i) => i.kind !== "shell" || i.state), item({ kind: "shell", command: ev.shell.command, output: ev.shell.output })] : items;
    case "shell-output":
    case "shell-end": {
      const run = items.find((i): i is Kind<"shell"> => i.kind === "shell" && !i.state);
      if (!run) return items;
      return swap(items, ev.kind === "shell-end" ? { ...run, state: ev.detail || "끝", ok: !!ev.ok } : { ...run, output: (run.output + (ev.text ?? "")).slice(-MaxShellChars) });
    }
    default: return items;
  }
}

export const filesKey = (ev: LiveEvent) => `files:${ev.files!.id}`;

const findSub = (items: LiveItem[], id: string | null | undefined) => items.find((i): i is Kind<"sub"> => i.kind === "sub" && i.sub.taskId === id);
const subItem = (sub: SubagentBubble) => item({ kind: "sub", sub }, `sub:${sub.taskId}`);

function reduceTask(items: LiveItem[], t: TaskEvent): LiveItem[] {
  const ended = t.phase === "done";
  const sub = findSub(items, t.taskId);
  if (sub || t.kind === "local_agent") {
    if (!sub) return t.phase === "started" ? [...items, subItem({ taskId: t.taskId, agent: t.agent, title: t.description, said: [], toolUses: t.toolUses, done: false })] : items;
    if (sub.sub.done && !ended) return items; // 끝난 뒤 늦게 온 진행 알림
    return swap(items, { ...sub, sub: { ...sub.sub, toolUses: t.toolUses ?? sub.sub.toolUses, done: ended, status: t.status, summary: t.summary } });
  }
  const line = items.find((i): i is Kind<"task"> => i.kind === "task" && i.task.taskId === t.taskId);
  if (!line) return ended ? items : [...items, item({ kind: "task", task: t }, `task:${t.taskId}`)]; // 시작을 못 본 작업의 끝은 알리지 않는다
  // 끝 알림에는 종류 · 설명이 없을 수 있다 — 처음 것을 쓴다
  const old = line.task;
  return swap(items, { ...line, task: { ...t, kind: t.kind ?? old.kind, agent: t.agent ?? old.agent, description: t.description ?? old.description } });
}

/** 턴이 끝나 기록을 받은 뒤에도 남길 것: 도는 명령 · 종류를 모르는 작업 줄. 못 끝난 턴이면 답하지 않은 질문 줄도 (기록에 없을 수 있다). */
export function afterTurn(items: LiveItem[], ok: boolean, shown: (key: string) => boolean): LiveItem[] {
  return items.filter((i) => {
    switch (i.kind) {
      case "shell": return !i.state;
      case "task": return i.task.kind !== "local_bash";
      case "run": return !shown(i.run.key);
      case "line": return !i.recorded;
      case "card": return !ok && i.open;
      default: return false;
    }
  });
}

/** 앱이 전한 다른 방의 글 (서버 RoomRelay의 머리글) — 사용자 말풍선으로 그리지 않는다. */
export const relayName = (text: string | null | undefined) =>
  text?.startsWith("[하위 방 보고]") ? "하위 방 보고" : text?.startsWith("[총괄 방 전달]") ? "총괄 방 전달" : null;

/** 보이는 글: 끝의 [첨부] 줄은 파일 이름으로, '!' 명령은 명령과 출력 앞부분으로 (서버 Attachments.Split과 같은 규칙). */
export function displayText(text: string): string {
  const shell = /^\s*(?:<system-reminder>[\s\S]*?<\/system-reminder>\s*)?<bash-input>([\s\S]*?)<\/bash-input>\s*(?:<bash-stdout>([\s\S]*?)<\/bash-stdout>)?/.exec(text);
  if (shell) {
    const out = (shell[2] ?? "").replace(/\r\n/g, "\n").split("\n");
    const head = out.slice(0, 8).join("\n") + (out.length > 8 ? `\n… ${out.length - 8}줄 더` : "");
    return `! ${shell[1]!.trim()}${out.join("").trim() ? `\n${head}` : ""}`;
  }
  const { body, files } = splitAttached(text);
  if (files.length === 0) return body || text;
  return `${body ? `${body}\n` : ""}📎 파일 ${files.length}개: ${files.map((f) => f.split(/[\\/]/).pop()).join(", ")}`;
}

/** 글과 끝에 붙은 [첨부] 경로. 앱이 지휘자에게만 붙인 같은 저장소 알림 줄은 뺀다. */
export function splitAttached(text: string): { body: string; files: string[] } {
  const lines = text.replace(/\r\n/g, "\n").split("\n");
  const files: string[] = [];
  while (lines.length > 0) {
    const last = lines.at(-1)!;
    const path = last.startsWith("[첨부] ") ? last.slice(5).trim() : "";
    if (!path && last.trim() && !last.startsWith("[같은 저장소] ")) break;
    if (path) files.unshift(path);
    lines.pop();
  }
  return { body: lines.join("\n").trimEnd(), files };
}
