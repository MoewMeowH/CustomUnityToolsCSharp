import type { BgTaskView, LiveEvent, MessageJson, MessagesJson, QueuedMessage, RoomStatus, RunsJson } from "../api-types";
import { errorText, roomJson, roomUrl, getJson } from "../shared/api";
import { afterTurn, item, reduceLive, splitAttached, type Kind, type LiveItem } from "./live";

/** 세션 기록에 없어 화면이 들고 있는 말 (보내지 못한 말 · 중지된 글). after는 그때까지의 기록 줄 — 그 뒤에 끼워 그린다. */
export interface Kept { after: number; item: LiveItem }

export interface ChatState {
  /** 세션 기록. trailing은 마지막 말보다 늦은 것 (기록을 새로 받을 때마다 통째로 바뀐다). */
  items: MessageJson[];
  trailing: MessageJson[];
  lastLine: number;
  hasMore: boolean;
  loaded: boolean;
  error: string | null;
  kept: Kept[];
  live: LiveItem[];
  busy: boolean;
  /** 이 화면을 연 뒤 턴이 돌았다 — 처음 받은 '마지막 실행 실패'를 더 보이지 않는다. */
  ran: boolean;
  queue: QueuedMessage[];
  face: { name: string; tool?: string; first: boolean } | null;
  status: RoomStatus | null;
  notice: string | null;
  /** 답이 끝난 뒤에도 도는 백그라운드 작업. */
  background: { count: number; until: string; tasks: BgTaskView[] } | null;
}

const empty: ChatState = {
  items: [], trailing: [], lastLine: -1, hasMore: false, loaded: false, error: null, kept: [], live: [], busy: false, ran: false, queue: [], face: null, status: null, notice: null, background: null,
};

const Timeout = 20000, RunsWait = 1500;
const HeadChars = 80; // 서버 Head의 길이 (Room.ChatJson.cs)
/** 턴 밖에서 기록을 다시 맞추라는 화면 안쪽 알림 · 쪽 전체를 다시 받으라는 알림. */
const Resync = "resync", Reload = "reload";

const plain = (text: string) => text.replace(/^\s*(?:<system-reminder>[\s\S]*?<\/system-reminder>\s*)+/, "").trim();
const userHead = (text: string) => plain(splitAttached(text).body).slice(0, HeadChars).trim();
const samePrompt = (m: MessageJson, prompt: string) => m.kind === "user" && plain(m.head ?? "").slice(0, HeadChars).trim() === userHead(prompt);
const isRecordLine = (m: MessageJson) => m.line != null;

/**
 * 방 하나의 대화. 말은 두 곳에서 온다 — 세션 기록(HTTP)과 진행 알림(SSE). 알림은 온 차례대로 하나씩 처리한다:
 * 턴이 끝나 기록을 받는 동안 다음 턴이 시작돼도 지우기와 그리기가 엇갈리지 않게.
 */
export class ChatStore {
  private state = empty;
  private shown = empty; // 화면이 마지막으로 그린 것 — 알림이 몰려도 화면 한 번에 한 번만 바꾼다
  private readonly watchers = new Set<() => void>();
  private drawing = false;
  private readonly events: LiveEvent[] = [];
  private pumping = false;
  private seenLine = -1; // 서버가 말한 기록의 마지막 줄. 줄어들면 기록이 다시 쓰인 것
  private turn = 0; // 턴이 시작 · 끝 · 다시 붙을 때마다 오른다
  private turnLine = -1; // 이번 턴이 시작할 때 보이던 마지막 줄
  private prompt: string | null = null; // 이번 턴의 말
  private older: Promise<boolean> | null = null;
  private page = 0; // 쪽을 통째로 바꿀 때마다 오른다 — 그 전에 떠난 앞 쪽 요청을 버리게
  private closed = false;
  private readonly room: string;
  /** 앞 쪽을 붙이기 직전 — 화면이 보던 자리를 잰다. */
  onPrepend: () => void = () => {};
  /** 이 탭이 보낸 말이 실행 전에 막혀 돌아왔다 — 입력칸에 돌려준다. */
  onReturned: (text: string) => void = () => {};

  constructor(room: string) { this.room = room; }

  subscribe = (f: () => void) => { this.watchers.add(f); return () => { this.watchers.delete(f); }; };
  snapshot = () => this.shown;
  close() { this.closed = true; }
  open() { this.closed = false; }

  private set(part: Partial<ChatState>) {
    this.state = { ...this.state, ...part };
    if (this.drawing) return;
    this.drawing = true;
    const draw = () => {
      cancelAnimationFrame(frame);
      clearTimeout(timer);
      this.drawing = false;
      this.shown = this.state;
      this.watchers.forEach((f) => f());
    };
    const frame = requestAnimationFrame(draw);
    const timer = setTimeout(draw, 100); // 가려진 창에서는 rAF가 돌지 않는다
  }

  /** 처음 열 때 — 기록을 받은 뒤에 SSE를 열어야 그 사이의 말이 빠지지 않는다. 실패해도 SSE는 연다. */
  load = () => this.reload();

  push = (ev: LiveEvent) => {
    this.events.push(ev);
    if (!this.pumping) void this.pump();
  };

  private async pump() {
    this.pumping = true;
    while (this.events.length > 0 && !this.closed) {
      const ev = this.events.shift()!;
      try { await this.handle(ev); } catch (e) { console.error(e); } // 알림 하나 때문에 뒤의 알림이 멈추지 않게
    }
    this.pumping = false;
  }

  private async handle(ev: LiveEvent) {
    const s = this.state;
    switch (ev.kind) {
      case "snapshot": return this.reattach(ev);
      case "start": return this.start(ev);
      case "end": return this.end(ev);
      case Resync: if (!s.busy) await this.sync(); return;
      case Reload: await this.reload(); return;
      case "idle": return this.set({ busy: false, queue: [] });
      case "queued": return this.set({ queue: ev.pendingItems ?? [] });
      case "notice": return this.set({ notice: ev.text ?? null });
      case "status": return this.set({ status: ev.status ?? null });
      case "face": return this.set({ face: { name: ev.face ?? "Idle", tool: ev.face === "Tool" ? (ev.text ?? undefined) : undefined, first: false } });
      case "background": return this.set({ background: background(ev) });
      case "runs": void this.loadRuns(4); return;
      default: {
        const live = reduceLive(s.live, ev);
        if (live !== s.live) this.set({ live });
      }
    }
  }

  // ---- 턴 ----

  private start(ev: LiveEvent) {
    const { live, lastLine } = this.state;
    const prompt = ev.prompt ?? null;
    if (prompt !== null) this.hideNextTurn(prompt);
    else this.hideStreaming("");
    this.turn++;
    this.turnLine = Math.min(lastLine, this.state.lastLine);
    this.prompt = prompt;
    this.set({
      busy: true, ran: true, notice: null, queue: ev.pendingItems ?? [],
      live: [...live.filter((i) => i.kind === "shell"), ...(prompt === null ? [] : [item({ kind: "user", text: prompt })])],
    });
  }

  private async end(ev: LiveEvent) {
    this.turn++;
    const ok = ev.ok === true;
    const before = this.turnLine;
    const synced = await this.sync();
    if (this.closed) return;
    const { live, items, trailing } = this.state;
    const kept: Kept[] = [];
    const keep = (i: LiveItem) => kept.push({ after: this.state.lastLine, item: i });
    let rest = live;
    if (synced) {
      const fresh = items.filter((m) => (m.line ?? -1) > before);
      if (!ok && !ev.prompt && this.prompt !== null && !fresh.some((m) => samePrompt(m, this.prompt!))) keep(item({ kind: "user", text: this.prompt }));
      if (!ok) unsavedTalk(live, fresh).forEach(keep);
      rest = afterTurn(live, ok, (key) => items.some((m) => m.key === key) || trailing.some((m) => m.key === key));
    } else {
      rest = [item({ kind: "line", text: "말풍선을 다시 받지 못했습니다 — 새로고침하면 보입니다.", warn: true }), ...live];
    }
    if (!ok && ev.text) rest = [item({ kind: "line", text: ev.text, warn: true }), ...rest];
    if (!ok && ev.prompt) { // claude를 띄우기 전에 막힌 말
      rest = rest.filter((i) => i.kind !== "user");
      keep(item({ kind: "user", text: ev.prompt, failed: true }));
      this.onReturned(ev.prompt);
    }
    this.prompt = null;
    this.set({ live: rest, kept: [...this.state.kept, ...kept], background: null, ...(ev.face ? { face: { name: ev.face, first: false } } : {}) });
  }

  /** 처음 붙거나 다시 붙었다. 그 사이 끝난 턴이 있을 수 있어 기록부터 맞추고 진행 칸을 서버 상태로 새로 그린다. */
  private async reattach(ev: LiveEvent) {
    this.turn++;
    const before = this.state.lastLine;
    const started = this.turnLine;
    const lost = this.prompt;
    const synced = await this.sync();
    if (this.closed) return;
    const { live, kept, items } = this.state;
    const busy = ev.busy === true;
    let prompt = ev.prompt ?? null;
    let left = kept;
    if (synced) {
      // 끊긴 사이 끝난 턴의 말이 기록에 없으면 화면에 남긴다
      if (lost !== null && !(busy && prompt === lost) && !items.some((m) => (m.line ?? -1) > started && samePrompt(m, lost)))
        left = [...kept, { after: before, item: item({ kind: "user", text: lost }) }];
      // 알림을 만든 뒤에 기록된 말은 두 번 보이지 않게
      if (prompt !== null && items.some((m) => (m.line ?? -1) > before && samePrompt(m, prompt!))) prompt = null;
      if (busy) this.hideStreaming(ev.text ?? "");
    }
    const next: LiveItem[] = live.filter((i) => i.kind === "shell" && i.state);
    if (busy && prompt !== null) next.push(item({ kind: "user", text: prompt }));
    if (busy && ev.text) next.push(item({ kind: "talk", text: ev.text, chips: [] }));
    this.prompt = busy ? prompt : null;
    this.turnLine = before;
    let shown = reduceLive(next, { kind: "subagents", subagents: ev.subagents ?? [] });
    if (ev.shell) shown = reduceLive(shown, { kind: "shell-start", shell: ev.shell });
    this.set({
      live: shown, kept: left, busy, queue: (busy && ev.pendingItems) || [], status: ev.status ?? null, background: background(ev),
      face: ev.face ? { name: ev.face, first: this.state.face === null } : this.state.face,
    });
    if (busy) void this.loadRuns(1);
  }

  /** 다음 턴의 말이 이미 기록에 있으면 그 줄부터 가린다 — 진행 칸이 보여 준다. 끝난 턴도 같은 말이었으면 첫째는 그 턴의 것. */
  private hideNextTurn(prompt: string) {
    const own = this.lastPrompt !== null && userHead(this.lastPrompt) === userHead(prompt) ? 1 : 0;
    const same = this.state.items.filter((m) => (m.line ?? -1) > this.turnLine && samePrompt(m, prompt));
    if (same.length > own) this.cut(same[own]!.line!);
    this.lastPrompt = prompt;
  }
  private lastPrompt: string | null = null;

  /** 흐르는 글이 이미 기록에도 있으면 기록 쪽을 가린다. 곧 처리할 알림의 글까지 이어 견준다. */
  private hideStreaming(text: string) {
    let flow = text;
    for (const ev of this.events) {
      if (ev.kind === "delta") flow += ev.text ?? "";
      else if (ev.kind === "start" || ev.kind === "end" || ev.kind === "snapshot") break;
    }
    flow = flow.trim();
    const last = this.state.items.findLast((m) => m.kind === "conductor" || m.kind === "user" || m.kind === "stopped");
    if (!flow || last?.kind !== "conductor" || last.narration) return;
    const head = (last.head ?? "").trim();
    if (flow.startsWith(head) || head.startsWith(flow)) this.cut(last.line!);
  }

  private cut(line: number) {
    const items = this.state.items.filter((m) => (m.line ?? -1) < line);
    this.set({ items, trailing: [], lastLine: line - 1 });
  }

  // ---- 기록 받기 ----

  private fetch(query: string) { return roomJson<MessagesJson>(this.room, `MessagesJson${query}`, AbortSignal.timeout(Timeout)); }

  /** 화면의 마지막 사용자 말부터 다시 받아 통째로 갈아 끼운다 — 늦게 써진 외부 응답 · 기록 줄도 제자리에 온다. */
  private async sync(): Promise<boolean> {
    const { items, lastLine, loaded } = this.state;
    if (!loaded || items.length === 0) return this.reload();
    const base = (items.findLast((m) => m.kind === "user")?.line ?? lastLine + 1) - 1;
    try {
      const page = await this.fetch(`&after=${base}`);
      if (this.closed) return false;
      if (page.reset || page.lastLine < this.seenLine) return page.reset ? this.replace(page) : await this.reload();
      this.seenLine = page.lastLine;
      const now = this.state.items; // 받는 동안 앞 쪽이 붙었을 수 있다
      this.set({ items: [...now.filter((m) => (m.line ?? -1) <= base), ...reuse(now, page.items)], trailing: page.trailing, lastLine: page.lastLine, error: null });
      return true;
    } catch { return false; }
  }

  private async reload(): Promise<boolean> {
    try {
      const page = await this.fetch("");
      return !this.closed && this.replace(page);
    } catch (e) {
      if (!this.closed) this.set({ error: errorText(e), loaded: this.state.items.length > 0 });
      return false;
    }
  }

  private replace(page: MessagesJson): boolean {
    this.page++;
    this.seenLine = page.lastLine;
    this.set({ items: reuse(this.state.items, page.items), trailing: page.trailing, lastLine: page.lastLine, hasMore: page.hasMore, loaded: true, error: null });
    return true;
  }

  /** 앞 쪽 하나. 붙였으면 true. 받는 중이면 그 요청을 같이 기다린다. */
  loadOlder = (): Promise<boolean> => this.older ??= this.fetchOlder().finally(() => { this.older = null; });

  private async fetchOlder(): Promise<boolean> {
    const first = this.state.items.find(isRecordLine)?.line;
    if (!this.state.hasMore || first == null) return false;
    const page = this.page;
    try {
      const got = await this.fetch(`&before=${first}`);
      if (this.closed || page !== this.page) return false;
      this.onPrepend();
      this.set({ items: [...got.items, ...this.state.items], hasMore: got.hasMore });
      return got.items.length > 0;
    } catch { return false; } // 다음 스크롤 · 단추 때 다시
  }

  /** 그 줄이 화면에 올 때까지 앞 쪽을 받는다. */
  async reach(line: number): Promise<boolean> {
    const has = () => this.state.items.some((m) => m.line === line);
    while (!has()) {
      const first = this.state.items.find(isRecordLine)?.line;
      if (first == null || first <= line || !(await this.loadOlder())) return false;
    }
    return true;
  }

  /** 기록이 바뀌었을 수 있다 (프로필 바꿈) — 쪽 전체를 다시. */
  refresh = () => this.push({ kind: Reload });

  /**
   * 외부 실행 결과가 왔다. 턴 도중이면 진행 칸에 붙이고, 그 사이 턴이 끝났으면 기록을 다시 맞춘다.
   * 호출 기록이 알림보다 늦게 써질 수 있어 새것이 없으면 조금 뒤 다시 받는다. 알림 차례를 막지 않게 기다리지 않고 부른다.
   */
  private async loadRuns(tries: number) {
    const turn = this.turn;
    const after = this.state.lastLine;
    const known = (m: MessageJson) => this.state.items.some((i) => i.key === m.key) || this.state.trailing.some((i) => i.key === m.key)
      || this.state.live.some((i) => i.kind === "run" && i.run.key === m.key);
    for (let i = 0; i < tries && !this.closed; i++) {
      if (i > 0) await new Promise((r) => setTimeout(r, RunsWait));
      let got: RunsJson;
      try { got = await getJson<RunsJson>(`${roomUrl(this.room, "RunsJson")}&after=${after}`, AbortSignal.timeout(Timeout)); } catch { return; }
      const fresh = got.items.filter((m) => !known(m));
      if (fresh.length === 0) continue;
      if (turn === this.turn && this.state.busy) this.set({ live: [...this.state.live, ...fresh.map((run) => item({ kind: "run", run }, run.key))] });
      else this.push({ kind: Resync }); // 다음 턴이 도는 중이면 그 턴 끝의 맞추기가 가져온다
      return;
    }
  }
}

const background = (ev: LiveEvent) => (ev.backgroundUntil ? { count: ev.backgroundCount ?? 0, until: ev.backgroundUntil, tasks: ev.tasks ?? [] } : null);

/** 달라지지 않은 말은 앞 객체를 그대로 쓴다 — 말풍선을 다시 그리지 않게. */
function reuse(old: MessageJson[], next: MessageJson[]): MessageJson[] {
  const byKey = new Map(old.map((m) => [m.key, m]));
  return next.map((m) => {
    const o = byKey.get(m.key);
    return o && JSON.stringify(o) === JSON.stringify(m) ? o : m;
  });
}

/** 중지 · 실패한 턴의 흐르던 글 가운데 기록에 들어가지 않은 부분. */
function unsavedTalk(live: LiveItem[], fresh: MessageJson[]): Kind<"talk">[] {
  const saved = fresh.filter((m) => m.kind === "conductor" && !m.narration);
  let at = 0;
  return live.flatMap((i) => {
    if (i.kind !== "talk" || i.narration) return [];
    let rest = i.text.trim();
    for (;;) {
      const n = saved.findIndex((m, k) => k >= at && !!m.head && rest.startsWith(m.head));
      if (n < 0) break;
      rest = rest.slice(saved[n]!.chars).trim();
      at = n + 1;
    }
    return rest ? [{ ...i, text: rest, chips: [], unsaved: true }] : [];
  });
}
