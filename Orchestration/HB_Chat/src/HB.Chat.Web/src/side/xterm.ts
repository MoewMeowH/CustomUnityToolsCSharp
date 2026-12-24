import { errorText, post, roomJson } from "../shared/api";

// 터미널 화면 하나와 서버 버퍼 맞추기. xterm.js · addon-fit은 지금 화면과 같은 파일(/lib, 고정 판)을 처음 쓸 때 불러온다.

interface XTerm {
  cols: number; rows: number;
  options: { disableStdin?: boolean; cursorBlink?: boolean };
  loadAddon(addon: object): void;
  open(box: HTMLElement): void;
  write(data: string | Uint8Array, done?: () => void): void;
  focus(): void;
  dispose(): void;
  onData(listener: (data: string) => void): void;
  hasSelection(): boolean; getSelection(): string; clearSelection(): void;
  attachCustomKeyEventHandler(handler: (e: KeyboardEvent) => boolean): void;
}
declare global {
  interface Window { Terminal?: new (options: object) => XTerm; FitAddon?: { FitAddon: new () => { fit(): void } } }
}

let loading: Promise<void> | null = null;
export function loadXterm(): Promise<void> {
  if (window.Terminal && window.FitAddon) return Promise.resolve();
  const script = (src: string) => new Promise<void>((ok, fail) => {
    const s = document.createElement("script");
    s.src = src;
    s.onload = () => ok();
    s.onerror = () => { s.remove(); fail(new Error(src)); };
    document.head.append(s);
  });
  if (!document.querySelector('link[href="/lib/xterm.css"]')) {
    const css = document.createElement("link");
    css.rel = "stylesheet";
    css.href = "/lib/xterm.css";
    document.head.append(css);
  }
  loading ??= script("/lib/xterm.js").then(() => script("/lib/addon-fit.js"));
  loading.catch(() => { loading = null; });
  return loading;
}

const fromBase64 = (s: string) => Uint8Array.from(atob(s), (c) => c.charCodeAt(0));

/** 한 번에 보내는 글자 수 — 서버 상한은 UTF-8 4,096바이트. */
const MaxInput = 1000;

export class TermScreen {
  private readonly term: XTerm;
  private readonly fitter = new window.FitAddon!.FitAddon();
  private readonly sizes: ResizeObserver;
  private readonly room: string;
  private readonly id: string;
  private readonly onError: (text: string | null) => void;
  private end: number | null = null; // 그린 곳까지의 서버 오프셋 — 버퍼를 아직 못 받았으면 null
  private pending: { offset: number; bytes: Uint8Array }[] = []; // 버퍼를 받는 동안 온 조각
  private busy = false;
  private again = false;
  private replaying = 0; // 아직 다 그리지 않은 지난 버퍼 수
  private accepts = false;
  private lost = false; // 입력을 보내지 못했다고 알려 둔 상태
  private typed = "";
  private sending = false;
  private size = "";
  private sizeTimer: ReturnType<typeof setTimeout> | undefined;
  private gone = false;

  /** 처음에는 읽기 전용 — accept(true)로 입력을 켠다. 만든 뒤 load()를 부른다. onError(null)은 앞 오류가 풀렸다는 뜻. */
  constructor(box: HTMLElement, room: string, id: string, shell: boolean, onError: (text: string | null) => void) {
    this.room = room;
    this.id = id;
    this.onError = onError;
    this.term = new window.Terminal!({
      fontSize: 13, fontFamily: "Consolas, 'Cascadia Mono', monospace", scrollback: 5000, disableStdin: true,
      theme: { background: "#1e1e1e", foreground: "#e6e6e6", cursor: "#e6e6e6" },
    });
    this.term.loadAddon(this.fitter);
    this.term.open(box);
    // Windows 터미널처럼: Ctrl+C는 고른 글이 있으면 복사(없으면 ^C), Ctrl+V는 브라우저 붙여넣기. 한글 입력 상태에서도 되게 키 자리로 본다
    this.term.attachCustomKeyEventHandler((e) => {
      if (!e.ctrlKey || e.shiftKey || e.altKey || e.metaKey) return true;
      if (e.code === "KeyC" && this.term.hasSelection()) {
        if (e.type === "keydown") {
          navigator.clipboard.writeText(this.term.getSelection()).catch(() => this.onError("복사하지 못했습니다."));
          this.term.clearSelection();
        }
        return false;
      }
      return !(e.code === "KeyV" && shell);
    });
    // 지난 출력 속 물음(ESC[c · ESC[6n · 초점 알림)에 xterm.js가 하는 대답은 이미 끝난 일이라 보내지 않는다
    this.term.onData((d) => { if (this.replaying > 0 || !this.accepts) return; this.typed += d; void this.send(); });
    this.sizes = new ResizeObserver(() => this.fit());
    this.sizes.observe(box); // 숨었다 보일 때도 온다
  }

  /** 입력을 받을지. 끝난 셸 · 지휘자가 띄운 것은 받지 않는다. */
  accept(on: boolean) {
    this.accepts = on;
    this.term.options.disableStdin = !on;
    this.term.options.cursorBlink = on;
    if (!on) this.typed = "";
  }

  focus() { this.term.focus(); }

  dispose() {
    this.gone = true;
    clearTimeout(this.sizeTimer);
    this.sizes.disconnect();
    this.term.dispose();
  }

  /** 서버 버퍼를 통째로 받아 다시 그린다. 실패하면 알리고 멈춘다 — 다시 시도는 사용자(단추)나 다시 붙음이 부른다. */
  async load(): Promise<void> {
    if (this.busy) { this.again = true; return; }
    this.busy = true;
    this.pending = [];
    try {
      const r = await roomJson<{ data: string; end: number }>(this.room, `Terminal&term=${encodeURIComponent(this.id)}`);
      if (this.gone) return;
      this.term.write("\x1bc"); // 지우기도 앞서 쓴 조각과 같은 줄에 세운다 (reset()은 바로 지워 뒤에 옛 조각이 붙는다)
      this.replaying++;
      this.term.write(fromBase64(r.data), () => { this.replaying--; });
      this.end = r.end;
      this.lost = false;
      this.onError(null);
    } catch (e) {
      if (this.gone) return;
      this.end = null;
      this.onError(`터미널 출력을 받지 못했습니다 — ${errorText(e)}`);
    } finally {
      this.busy = false;
    }
    const waiting = this.pending;
    this.pending = [];
    if (this.again) { this.again = false; void this.load(); return; }
    for (const p of waiting) this.output(p.offset, p.bytes);
  }

  /** term-out 알림 하나. */
  receive(offset: number, data: string) { this.output(offset, fromBase64(data)); }

  private output(offset: number, bytes: Uint8Array) {
    if (this.busy) { this.pending.push({ offset, bytes }); return; }
    if (this.end === null) return; // 받지 못한 상태 — 조각마다 다시 요청하지 않는다
    if (offset + bytes.length <= this.end) return; // 이미 그렸다
    if (offset > this.end) { void this.load(); return; } // 사이가 빠졌다
    this.term.write(bytes.subarray(this.end - offset));
    this.end = offset + bytes.length;
  }

  /** 친 글을 차례대로 보낸다 (앞 요청이 끝난 뒤 — 순서가 바뀌면 명령이 섞인다). */
  private async send() {
    if (this.sending) return;
    this.sending = true;
    try {
      while (this.typed && !this.gone) {
        let n = Math.min(MaxInput, this.typed.length);
        if (n > 1 && n < this.typed.length && /[\uD800-\uDBFF]/.test(this.typed[n - 1]!)) n--; // 두 자리 글자(이모지)를 가르지 않게
        const part = this.typed.slice(0, n);
        this.typed = this.typed.slice(n);
        // base64로 — 폼 글로 보내면 서버가 공백만 있는 글(Enter · 스페이스)을 버린다
        await post(this.room, "TerminalInput", { term: this.id, b64: btoa(String.fromCharCode(...new TextEncoder().encode(part))) });
        if (this.lost) { this.lost = false; this.onError(null); }
      }
    } catch (e) {
      this.typed = ""; // 가운데가 빠진 채 뒤만 들어가지 않게
      if (this.gone || !this.accepts) return; // 그사이 끝난 셸
      this.lost = true;
      this.onError(`입력을 보내지 못했습니다 — ${errorText(e)}`);
    } finally {
      this.sending = false;
    }
  }

  private fit() {
    this.fitter.fit(); // 숨어 있으면 스스로 아무것도 하지 않는다
    const size = `${this.term.cols}x${this.term.rows}`;
    if (size === this.size) return;
    this.size = size;
    clearTimeout(this.sizeTimer);
    this.sizeTimer = setTimeout(() => {
      post(this.room, "TerminalResize", { term: this.id, cols: String(this.term.cols), rows: String(this.term.rows) }).catch(() => { this.size = ""; /* 다음에 다시 보낸다 */ });
    }, 150);
  }
}
