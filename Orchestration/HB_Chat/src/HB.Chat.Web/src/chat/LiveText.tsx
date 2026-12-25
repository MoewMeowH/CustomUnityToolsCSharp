import { useLayoutEffect, useRef } from "react";
import type { LiveHtmlJson } from "../api-types";
import { postTo, roomUrl } from "../shared/api";
import { hideTags } from "./live";

const MinRest = 80, RestTimes = 3; // 다음 요청까지 쉬는 시간(ms) — 서버가 느리면 걸린 시간의 몇 배를 쉰다
const Timeout = 5000;
const MinSpan = 150, MaxSpan = 500; // 밀린 글자를 다 보이는 데 쓰는 시간(ms)

/**
 * 답하는 중인 지휘자 글. 서버가 끝난 답과 같은 Markdown으로 그려 주고, 받은 글자는 고르게 풀어 보인다.
 * 안쪽은 Flow가 직접 다룬다 — React로 그리면 글자마다 통째로 바뀌어 끌어 고른 글이 풀린다.
 */
export function LiveText({ room, text, open }: { room: string; text: string; open: boolean }) {
  const box = useRef<HTMLDivElement>(null);
  const flow = useRef<Flow>(null);
  useLayoutEffect(() => {
    const made = (flow.current = new Flow(box.current!, room));
    return () => made.stop();
  }, [room]);
  useLayoutEffect(() => flow.current!.show(text, open), [room, text, open]);
  return <div ref={box} className="body live-text" />;
}

/** 풀어 보일 차례의 한 칸: 글자(text)는 하나씩, 요소는 한 번에. size는 글자 수로 친 크기. */
type Step = { node: Text; text: string; size: number } | { node: HTMLElement; text: null; size: number };

/** 표는 한 줄씩 보인다. 글이 든 요소는 첫 글자와 같이 나온다 (크기 0). */
function stepsOf(at: Node): Step[] {
  return [...at.childNodes].flatMap((node): Step[] => {
    if (node instanceof Text) return node.data.trim() || at.nodeName === "CODE" ? [{ node, text: node.data, size: node.length }] : []; // 덩어리 사이 줄바꿈은 세지 않는다
    const el = node as HTMLElement;
    if (el.tagName === "TR" || !el.textContent.trim()) return [{ node: el, text: null, size: el.textContent.length || 1 }];
    return [{ node: el, text: null, size: 0 }, ...stepsOf(el)];
  });
}

const sizeOf = (steps: Step[]) => steps.reduce((sum, s) => sum + s.size, 0);

function parse(html: string): DocumentFragment {
  const box = document.createElement("template");
  box.innerHTML = html;
  return box.content;
}

/** 글 하나를 그리고 풀어 보인다. 끝난 덩어리의 요소는 그대로 두고 마지막 덩어리만 갈아 끼운다. */
class Flow {
  private readonly el: HTMLElement;
  private readonly room: string;
  private text = "";
  private open = true;
  private asking = false;
  private stopped = false;
  private drawn = false; // 서버가 그린 것이 보이는 중 (아니면 비었거나 원문)
  private base = 0; // 끝난 덩어리들의 글자 수 — 여기부터만 그려 달라고 한다
  private keep = 0; // 끝난 덩어리들의 요소 수
  private steps: Step[] = [];
  private tail = 0; // 마지막 덩어리가 시작하는 칸
  private at = 0; // 다음에 풀 칸
  private part = 0; // 그 칸에서 이미 보인 글자 수
  private rate = 0; // 1ms에 풀 글자 수
  private due = 0; // 풀어야 하는데 아직 한 글자가 안 된 나머지. 표 줄처럼 넘치게 보였으면 그만큼 음수
  private frameId = 0;
  private lastFrame = 0;
  private lastDraw = performance.now();
  private gap = MinSpan; // 그린 것이 오는 간격의 평균

  constructor(el: HTMLElement, room: string) {
    this.el = el;
    this.room = room;
    el.replaceChildren();
  }

  stop() {
    this.stopped = true;
    cancelAnimationFrame(this.frameId);
  }

  show(text: string, open: boolean) {
    this.text = text.replace(/\r\n?/g, "\n");
    this.open = open;
    if (!this.drawn && (!open || this.el.classList.contains("stream"))) this.showRaw();
    void this.ask();
  }

  /** 온 그대로의 글 — 서버가 못 그려 줬을 때. 다음 글이 오면 처음부터 다시 그려 달라고 한다. */
  private showRaw() {
    this.drawn = false;
    this.base = this.keep = this.tail = this.at = this.part = 0;
    this.steps = [];
    this.el.classList.add("stream");
    this.el.textContent = hideTags(this.text);
  }

  private async ask() {
    if (this.asking) return;
    this.asking = true;
    let text: string, open: boolean;
    do {
      ({ text, open } = this);
      const began = performance.now();
      try {
        const res = await postTo(roomUrl(this.room, "LiveHtml"), { text: text.slice(this.base), open: String(open) }, AbortSignal.timeout(Timeout));
        const html = (await res.json()) as LiveHtmlJson;
        if (!this.stopped) this.draw(html);
      } catch {
        if (!this.stopped) this.showRaw();
      }
      await new Promise((done) => setTimeout(done, Math.max(MinRest, RestTimes * (performance.now() - began))));
    } while (!this.stopped && (this.text !== text || this.open !== open));
    this.asking = false;
  }

  private draw({ cut, done, tail }: LiveHtmlJson) {
    const waiting = this.steps.slice(this.at, this.tail); // 끝난 덩어리 가운데 아직 덜 보인 것
    let seen = waiting.length ? 0 : sizeOf(this.steps.slice(this.tail, this.at)) + this.part; // 마지막 덩어리에서 이미 보인 글자
    if (!waiting.length) this.part = 0;

    const doneNodes = parse(done), tailNodes = parse(tail);
    const added = stepsOf(doneNodes);
    this.tail = waiting.length + added.length;
    this.steps = [...waiting, ...added, ...stepsOf(tailNodes)];
    this.at = waiting.length ? 0 : this.steps.length;
    for (let i = waiting.length; i < this.steps.length; i++) {
      const s = this.steps[i]!;
      if (seen > 0 && (s.text === null || seen >= s.size)) { seen = Math.max(seen - s.size, 0); continue; } // 보이던 표 줄은 그새 길어졌을 수 있다
      this.at = Math.min(this.at, i);
      if (s.text === null) s.node.hidden = true;
      else {
        s.node.data = s.text.slice(0, seen);
        if (seen > 0) this.part = seen;
        seen = 0;
      }
    }

    if (!this.drawn) this.el.replaceChildren();
    this.el.classList.remove("stream");
    [...this.el.childNodes].slice(this.keep).forEach((n) => n.remove());
    this.keep += doneNodes.childNodes.length;
    this.base += cut;
    this.el.append(doneNodes, tailNodes);

    const now = performance.now();
    this.gap = this.gap * 0.7 + Math.min(now - this.lastDraw, MaxSpan) * 0.3;
    this.lastDraw = now;
    // 다음 것이 올 때까지 끊기지 않게 오는 간격보다 조금 길게 잡는다
    this.rate = (sizeOf(this.steps.slice(this.at)) - this.part - this.due) / Math.min(Math.max(this.gap * 1.5, MinSpan), MaxSpan);
    if (!this.drawn || document.hidden || matchMedia("(prefers-reduced-motion: reduce)").matches) this.reveal(Infinity); // 이미 보던 글 · 볼 사람이 없거나 움직임을 줄인 화면
    this.drawn = true;
    if (!this.frameId && this.at < this.steps.length) {
      this.lastFrame = now;
      this.frameId = requestAnimationFrame(this.frame);
    }
  }

  private readonly frame = (now: number) => {
    this.due += this.rate * Math.max(now - this.lastFrame, 0);
    this.lastFrame = now;
    if (this.due >= 1) this.due -= this.reveal(Math.floor(this.due));
    const more = this.at < this.steps.length;
    if (!more) this.due = 0;
    this.frameId = more ? requestAnimationFrame(this.frame) : 0;
  };

  /** 다음 count글자를 보이고 보인 수를 준다 — 표 한 줄처럼 나눌 수 없는 것은 넘칠 수 있다. */
  private reveal(count: number): number {
    let shown = 0;
    while (shown < count && this.at < this.steps.length) {
      const s = this.steps[this.at]!;
      let n = s.size - this.part;
      if (s.text === null) s.node.hidden = false;
      else {
        n = Math.min(n, count - shown);
        if (/[\uD800-\uDBFF]/.test(s.text[this.part + n - 1]!)) n++; // 이모지는 두 글자다 — 반쪽만 보이지 않게
        s.node.appendData(s.text.slice(this.part, this.part + n)); // 글을 통째로 바꾸면 끌어 고른 것이 풀린다
      }
      shown += n;
      this.part += n;
      if (this.part >= s.size) { this.at++; this.part = 0; }
    }
    return shown;
  }
}
