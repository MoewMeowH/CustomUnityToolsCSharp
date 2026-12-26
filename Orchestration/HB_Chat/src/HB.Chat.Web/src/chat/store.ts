import type { BgTaskView, LiveEvent, MessageJson, MessagesJson, QueuedMessage, RoomStatus, RunsJson, UndoneJson } from "../api-types";
import { errorText, roomJson, roomUrl, getJson } from "../shared/api";
import { afterTurn, filesKey, item, reduceLive, shortTool, splitAttached, type Kind, type LiveItem } from "./live";

/** 세션 기록에 없어 화면이 들고 있는 말 (보내지 못한 말 · 중지된 글). after는 그때까지의 기록 줄 — 그 뒤에 끼워 그린다. */
export interface Kept { after: number; item: LiveItem }

export interface ChatState {
  /** 세션 기록. trailing은 마지막 말보다 늦은 것 (기록을 새로 받을 때마다 통째로 바뀐다). */
  items: MessageJson[];
  trailing: MessageJson[];
  lastLine: number;
  hasMore: boolean;
  /** 앞 쪽을 받지 못했다 — 단추가 말한다. */
  olderFailed: boolean;
  loaded: boolean;
  error: string | null;
  kept: Kept[];
  live: LiveItem[];
  busy: boolean;
  /** 이 화면을 연 뒤 턴이 돌았다 — 처음 받은 '마지막 실행 실패'를 더 보이지 않는다. */
  ran: boolean;
  queue: QueuedMessage[];
  /** 보내지 못한 말 — 앱이 꺼졌거나 실행을 시작하지 못한 것. 저절로 가지 않는다. */
  unsent: QueuedMessage[];
  face: { name: string; tool?: string; first: boolean } | null;
  status: RoomStatus | null;
  notice: string | null;
  /** 답이 끝난 뒤에도 도는 백그라운드 작업. */
  background: BgTaskView[];
  /** 되돌리면 이 줄(사용자 말)부터 걷어낸다. 되돌릴 수 없는 방이면 null. */
  undoLine: number | null;
  /** 방금 되돌린 답 — 새 말을 보내기 전까지 되살릴 수 있다. */
  undone: UndoneJson | null;
}

const empty: ChatState = {
  items: [], trailing: [], lastLine: -1, hasMore: false, olderFailed: false, loaded: false, error: null, kept: [], live: [], busy: false, ran: false, queue: [], unsent: [], face: null, status: null, notice: null, background: [], undoLine: null, undone: null,
};

const Timeout = 20000, RunsWait = 1500;
const SyncItems = 20; // 턴 끝에 다시 받는 말 수. 서버 한 쪽(50개)을 넘으면 받아 둔 앞 말까지 버려진다
/** 턴 밖에서 기록을 다시 맞추라는 화면 안쪽 알림 · 쪽 전체를 다시 받으라는 알림. */
const Resync = "resync", Reload = "reload";

const plain = (text: string) => text.replace(/^\s*(?:<system-reminder>[\s\S]*?<\/system-reminder>\s*)+/, "").trim();
/** 내 말을 견줄 글. 기록에는 '/' 명령이 `/이름` 인자, '!' 결과가 `! 명령` + 출력으로 바뀌어 남는다 — 명령까지만 견준다. */
function gist(text: string): string {
  const body = plain(splitAttached(text).body).replace(/^<bash-input>([\s\S]*?)<\/bash-input>[\s\S]*$/, (_, command: string) => `\`! ${command.trim()}\``);
  const mark = /^`([!/][^`]*)`?/.exec(body);
  const said = !mark ? body : mark[1]!.startsWith("!") ? mark[1]! : mark[1]! + body.slice(mark[0].length);
  return said.replace(/\s+/g, " ").trim();
}
/** 기록의 이 말이 prompt인지. head는 앞부분만 온 것일 수 있다. */
function samePrompt(m: MessageJson, prompt: string): boolean {
  if (m.kind !== "user") return false;
  const head = m.head ?? "", said = gist(prompt);
  return m.chars > head.length ? said.startsWith(gist(head)) : said === gist(head);
}
const isSaid = (m: MessageJson) => m.kind === "user" || m.kind === "conductor" || m.kind === "stopped";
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
  private session: string | null = null; // 그 기록의 세션. 바뀌면(답을 되돌림 · 되살림) 줄 번호가 이어지지 않는다
  private turn = 0; // 턴이 시작 · 끝 · 다시 붙을 때마다 오른다
  private ended = false; // 이 턴의 end를 받았다. busy는 뒤따르는 idle에서야 꺼진다
  private turnLine = -1; // 이번 턴의 내 말 바로 앞 줄
  private talkLine = -1; // 진행 칸의 글과 견줄 기록은 이 줄 뒤부터
  private prompt: string | null = null; // 이번 턴의 말 가운데 기록에서 아직 못 본 것
  private lastPrompt: string | null = null; // 이번(끝났으면 마지막) 턴의 말
  private stale = false; // 쪽 전체를 다시 받아야 하는데 턴이 도는 중이다
  private older: Promise<boolean> | null = null;
  private page = 0; // 쪽을 통째로 바꿀 때마다 오른다 — 그 전에 떠난 앞 쪽 요청을 버리게
  private closed = false;
  private readonly room: string;
  /** 앞 쪽을 붙이기 직전 — 화면이 보던 자리를 잰다. */
  onPrepend: () => void = () => {};
  /** 말이 실행 전에 막혔다. id는 보내지 못한 말 목록의 것 — 입력칸에 돌려받으면 목록에서 뺀다. */
  onReturned: (text: string, id?: string) => void = () => {};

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
      case Reload:
        if (s.busy && s.loaded) this.stale = true; // 지금 받으면 진행 칸의 글이 기록으로도 온다 — 턴 끝에
        else await this.reload();
        return;
      case "idle":
        if (this.stale) this.push({ kind: Reload });
        return this.set({ busy: false, queue: [] });
      case "queued": return this.set({ queue: ev.pendingItems ?? [], unsent: ev.unsent ?? [] });
      case "notice": return this.set({ notice: ev.text ?? null });
      case "status": return this.set({ status: ev.status ?? null });
      case "face": return this.set({ face: { name: ev.face ?? "Idle", tool: ev.face === "Tool" && ev.text ? shortTool(ev.text) : undefined, first: false } });
      case "background": return this.set({ background: ev.tasks ?? [] });
      case "runs": void this.loadRuns(4); return;
      case "files": { // 방금 받은 기록에 이미 있거나 턴 밖이면 기록의 말풍선으로 보인다
        const key = filesKey(ev);
        if ([...s.items, ...s.trailing].some((m) => m.key === key)) return;
        if (!s.busy) { await this.sync(); return; }
        return this.set({ live: reduceLive(s.live, ev) });
      }
      case "background-closed": // 답하는 중이 아니면 기록의 줄로 바로 보인다 (답이 끝나고 idle이 오기 전에도)
        if (!s.busy || this.ended) { await this.sync(); return; }
        return this.set({ live: reduceLive(s.live, ev) });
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
    this.ended = false;
    if (prompt !== null) this.hideNextTurn(prompt);
    else this.hideStreaming("");
    this.turn++;
    this.turnLine = this.talkLine = Math.min(lastLine, this.state.lastLine);
    this.prompt = this.lastPrompt = prompt;
    this.set({
      busy: true, ran: true, notice: null, queue: ev.pendingItems ?? [], unsent: ev.unsent ?? [],
      live: [...live.filter((i) => i.kind === "shell"), ...(prompt === null ? [] : [item({ kind: "user", text: prompt })])],
    });
  }

  private async end(ev: LiveEvent) {
    this.turn++;
    this.ended = true;
    const ok = ev.ok === true;
    const synced = await this.sync();
    if (synced && !ok) await this.pullBack(this.turnLine);
    if (this.closed) return;
    const { live, items, trailing } = this.state;
    const kept: Kept[] = [];
    const keep = (i: LiveItem) => kept.push({ after: this.state.lastLine, item: i });
    let rest = live;
    if (synced) {
      if (!ok && !ev.prompt && this.prompt !== null && !after(items, this.turnLine).some((m) => samePrompt(m, this.prompt!))) keep(item({ kind: "user", text: this.prompt }));
      if (!ok) unsavedTalk(live, after(items, this.talkLine)).forEach(keep);
      rest = afterTurn(live, ok, (key) => items.some((m) => m.key === key) || trailing.some((m) => m.key === key));
    } else {
      rest = [item({ kind: "line", text: "말풍선을 다시 받지 못했어요 — 새로고침하면 보여요.", warn: true }), ...live];
    }
    if (!ok && ev.text) rest = [item({ kind: "line", text: ev.text, warn: true }), ...rest];
    if (!ok && ev.prompt) { // claude를 띄우기 전에 막힌 말
      rest = rest.filter((i) => i.kind !== "user");
      keep(item({ kind: "user", text: ev.prompt, failed: true }));
      this.onReturned(ev.prompt, ev.unsent?.at(-1)?.id);
    }
    this.prompt = null;
    this.set({ live: rest, kept: [...this.state.kept, ...kept], unsent: ev.unsent ?? [], background: [], ...(ev.face ? { face: { name: ev.face, first: false } } : {}) });
  }

  /** 처음 붙거나 다시 붙었다. 그 사이 끝난 턴이 있을 수 있어 기록부터 맞추고 진행 칸을 서버 상태로 새로 그린다. */
  private async reattach(ev: LiveEvent) {
    this.turn++;
    this.ended = false;
    const before = this.state.lastLine;
    const started = this.turnLine;
    const lost = this.prompt;
    const busy = ev.busy === true;
    let prompt = ev.prompt ?? null;
    const ended = lost !== null && !(busy && prompt === lost);
    const synced = await this.sync();
    if (synced && ended) await this.pullBack(started);
    if (this.closed) return;
    const { live, kept, items } = this.state;
    let left = kept;
    this.turnLine = this.talkLine = before;
    this.lastPrompt = busy ? prompt : lost;
    if (synced) {
      // 끊긴 사이 끝난 턴의 말이 기록에 없으면 화면에 남긴다
      if (ended && !after(items, started).some((m) => samePrompt(m, lost)))
        left = [...kept, { after: before, item: item({ kind: "user", text: lost }) }];
      if (busy) {
        const own = this.recorded(prompt, before, ev.startedAt);
        if (own) { // 이미 기록에 있는 말은 두 번 보이지 않게
          this.turnLine = own.line! - 1;
          this.lastPrompt ??= own.head ?? null;
          prompt = null;
        }
        this.hideStreaming(ev.text ?? "");
        this.talkLine = Math.min(Math.max(before, this.turnLine), this.state.lastLine);
      }
    }
    const next: LiveItem[] = live.filter((i) => i.kind === "shell" && i.state);
    if (busy && prompt !== null) next.push(item({ kind: "user", text: prompt }));
    if (busy && ev.text) next.push(item({ kind: "talk", text: ev.text, chips: [] }));
    this.prompt = busy ? prompt : null;
    let shown = reduceLive(next, { kind: "subagents", subagents: ev.subagents ?? [] });
    if (ev.shell) shown = reduceLive(shown, { kind: "shell-start", shell: ev.shell });
    this.set({
      live: shown, kept: left, busy, queue: (busy && ev.pendingItems) || [], unsent: ev.unsent ?? [], status: ev.status ?? null, background: ev.tasks ?? [],
      face: ev.face ? { name: ev.face, first: this.state.face === null } : this.state.face,
    });
    if (busy) void this.loadRuns(1);
  }

  /** 다시 붙은 턴의 내 말이 기록 어디에 있나. 서버가 말을 주지 않았으면 이미 기록된 것이다. startedAt은 턴이 시작한 때. */
  private recorded(prompt: string | null, before: number, startedAt?: string | null): MessageJson | undefined {
    const { items } = this.state;
    if (prompt === null) return items.findLast((m) => m.kind === "user");
    const last = items.findLast(isSaid);
    return after(items, before).findLast((m) => samePrompt(m, prompt))
      ?? (last && samePrompt(last, prompt) ? last : undefined) // 아직 답이 없으면 마지막 말이 이 턴의 것
      ?? (startedAt ? items.findLast((m) => samePrompt(m, prompt) && m.at && Date.parse(m.at) >= Date.parse(startedAt)) : undefined); // 답까지 기록됐는데 서버가 아직 못 본 순간
  }

  /** 다음 턴의 말이 이미 기록에 있으면 그 줄부터 가린다 — 진행 칸이 보여 준다. 끝난 턴도 같은 말이었으면 첫째는 그 턴의 것. */
  private hideNextTurn(prompt: string) {
    const own = this.lastPrompt !== null && gist(this.lastPrompt) === gist(prompt) ? 1 : 0;
    const same = after(this.state.items, this.turnLine).filter((m) => samePrompt(m, prompt));
    if (same.length > own) this.cut(same[own]!.line!);
  }

  /** 흐르는 글이 이미 기록에도 있으면 기록 쪽을 가린다. 곧 처리할 알림의 글까지 이어 견준다. */
  private hideStreaming(text: string) {
    let flow = text;
    for (const ev of this.events) {
      if (ev.kind === "delta") flow += ev.text ?? "";
      else if (ev.kind === "start" || ev.kind === "end" || ev.kind === "snapshot") break;
    }
    flow = flow.trim();
    const last = this.state.items.findLast(isSaid);
    if (!flow || last?.kind !== "conductor" || last.narration) return;
    const head = (last.head ?? "").trim();
    if (head && (flow.startsWith(head) || head.startsWith(flow))) this.cut(last.line!);
  }

  private cut(line: number) {
    const items = this.state.items.filter((m) => (m.line ?? -1) < line);
    // 보인 파일은 알림이 다시 오지 않으니 남긴다 — 다음 맞추기가 제자리에 놓는다
    const trailing = [...this.state.items, ...this.state.trailing].filter((m) => m.kind === "files" && (m.line ?? line) >= line);
    // 멈춘 턴의 글이 가린 말(다음 턴) 아래로 가지 않게
    const kept = this.state.kept.map((k) => (k.after < line ? k : { ...k, after: line - 1 }));
    this.set({ items, trailing, lastLine: line - 1, kept });
  }

  // ---- 기록 받기 ----

  private fetch(query: string) { return roomJson<MessagesJson>(this.room, `MessagesJson${query}`, AbortSignal.timeout(Timeout)); }

  /** 화면의 마지막 사용자 말(멀면 마지막 몇 개)부터 다시 받아 통째로 갈아 끼운다 — 늦게 써진 외부 응답 · 기록 줄도 제자리에 온다. */
  private async sync(): Promise<boolean> {
    const { items, lastLine, loaded } = this.state;
    if (!loaded || items.length === 0 || this.stale) return this.reload();
    const base = Math.max(items.findLast((m) => m.kind === "user")?.line ?? lastLine + 1, items.at(-SyncItems)?.line ?? 0) - 1;
    try {
      const page = await this.fetch(`&after=${base}`);
      if (this.closed) return false;
      if (page.reset || this.rewritten(page)) return page.reset ? this.replace(page) : await this.reload();
      this.seenLine = page.lastLine;
      const now = this.state.items; // 받는 동안 앞 쪽이 붙었을 수 있다
      this.set({ items: [...now.filter((m) => (m.line ?? -1) <= base), ...reuse(now, page.items)], trailing: page.trailing, lastLine: page.lastLine, error: null, ...undoOf(page) });
      return true;
    } catch { return false; }
  }

  private rewritten(page: MessagesJson) { return page.lastLine < this.seenLine || (this.session !== null && page.session !== this.session); }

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
    const { kept, live } = this.state;
    const rewritten = this.rewritten(page); // 답을 되돌렸거나 기록이 다시 쓰였다 — 없어진 말에 딸려 있던 것도 뺀다
    this.page++;
    this.stale = false;
    this.seenLine = page.lastLine;
    this.session = page.session;
    this.set({
      items: reuse(this.state.items, page.items), trailing: page.trailing, lastLine: page.lastLine, hasMore: page.hasMore, olderFailed: false, loaded: true, error: null, ...undoOf(page),
      ...(rewritten && !this.state.busy ? { kept: kept.filter((k) => k.after <= page.lastLine), live: live.filter((i) => i.kind === "shell") } : {}),
    });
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
      if (this.rewritten(got)) { // 기록이 다시 쓰였다 — 옛 쪽과 섞지 않는다
        this.push({ kind: Reload });
        return false;
      }
      this.onPrepend();
      this.set({ items: [...got.items, ...this.state.items], hasMore: got.hasMore, olderFailed: false });
      return got.items.length > 0;
    } catch { // 다음 스크롤 · 단추 때 다시
      if (!this.closed && page === this.page) this.set({ olderFailed: true });
      return false;
    }
  }

  /** 그 줄 바로 뒤까지 앞 쪽을 받는다 — 한 쪽보다 긴 턴도 기록과 빠짐없이 견주게. */
  private async pullBack(line: number) {
    while (!this.closed && this.state.hasMore && (this.state.items.find(isRecordLine)?.line ?? 0) > line + 1 && (await this.loadOlder()));
  }

  /** 그 줄이 화면에 올 때까지 앞 쪽을 받는다. */
  async reach(line: number): Promise<boolean> {
    const has = () => this.state.items.some((m) => m.line === line);
    while (!has()) {
      const first = this.state.items.find(isRecordLine)?.line;
      const page = this.page;
      if (first == null || first <= line) return false;
      if (!(await this.loadOlder()) && page === this.page) return false; // 그 사이 쪽이 통째로 바뀌었으면 이어서
    }
    return true;
  }

  /** 기록이 바뀌었을 수 있다 (프로필 바꿈) — 쪽 전체를 다시. 턴이 도는 중이면 그 턴 끝에. */
  refresh = () => this.push({ kind: Reload });

  /**
   * 외부 실행 결과가 왔다. 턴 도중이면 진행 칸에 붙이고, 그 사이 턴이 끝났으면 기록을 다시 맞춘다.
   * 호출 기록이 알림보다 늦게 써질 수 있어 새것이 없으면 조금 뒤 다시 받는다. 알림 차례를 막지 않게 기다리지 않고 부른다.
   */
  private async loadRuns(tries: number) {
    const turn = this.turn;
    const line = this.state.lastLine;
    const known = (m: MessageJson) => this.state.items.some((i) => i.key === m.key) || this.state.trailing.some((i) => i.key === m.key)
      || this.state.live.some((i) => i.kind === "run" && i.run.key === m.key);
    for (let i = 0; i < tries && !this.closed; i++) {
      if (i > 0) await new Promise((r) => setTimeout(r, RunsWait));
      let got: RunsJson;
      try { got = await getJson<RunsJson>(`${roomUrl(this.room, "RunsJson")}&after=${line}`, AbortSignal.timeout(Timeout)); } catch { return; }
      const fresh = got.items.filter((m) => !known(m));
      if (fresh.length === 0) continue;
      if (turn === this.turn && this.state.busy) this.set({ live: [...this.state.live, ...fresh.map((run) => item({ kind: "run", run }, run.key))] });
      else this.push({ kind: Resync }); // 다음 턴이 도는 중이면 그 턴 끝의 맞추기가 가져온다
      return;
    }
  }
}

const undoOf = (page: MessagesJson) => ({ undoLine: page.undoLine ?? null, undone: page.undone ?? null });

const after = (items: MessageJson[], line: number) => items.filter((m) => (m.line ?? -1) > line);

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
  const saved = fresh.filter((m) => m.kind === "conductor"); // Codex는 보통 글로 흘린 것을 narration으로 남기기도 한다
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
