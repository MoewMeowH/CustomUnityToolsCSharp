import { useEffect, useImperativeHandle, useRef, useState, type ClipboardEvent, type KeyboardEvent, type ReactNode, type Ref } from "react";
import type { ChatJson, QueuedMessage, StepItem } from "../api-types";
import { errorText, post } from "../shared/api";
import { Menu } from "../shared/Menu";
import { useAction } from "../shared/useAction";
import { useRoomJson } from "../shared/useRoomJson";
import type { AskRest } from "../side/live";
import { quoteBlock, readDraft, writeDraft, type Attached, type Draft, type Quote } from "./draft";
import { displayText, splitAttached } from "./live";
import { ModePick } from "./ModePick";

export interface ComposerHandle {
  quote: (q: Quote) => void;
  /** 글을 입력칸 끝에 넣는다 (보내지 않는다). */
  insert: (text: string) => void;
  /** 실행 전에 막혀 돌아온 말 — 이 탭이 보낸 것이고 입력칸이 비었을 때만 돌려준다. */
  giveBack: (prompt: string) => void;
  upload: (files: File[]) => void;
}

interface Props {
  ref: Ref<ComposerHandle>; room: string; chat: ChatJson | null; busy: boolean; queue: QueuedMessage[]; steps: StepItem[]; peers: string[]; refresh: number;
  askRest: AskRest; onPatch: (saved: Partial<ChatJson>) => void; onSettings: () => void; onPick: (id: string) => void; onSent: () => void;
}

const MaxSent = 20;

export function Composer({ ref, room, chat, busy, queue, steps, peers, refresh, askRest, onPatch, onSettings, onPick, onSent }: Props) {
  const [draft, setDraft] = useState(() => readDraft(room));
  const [uploading, setUploading] = useState(0);
  const [error, setError] = useState<string | null>(null);
  const [picking, setPicking] = useState(false);
  const latest = useRef(draft);
  const uploads = useRef(0);
  const sent = useRef<string[]>([]);
  const alive = useRef(true);
  const box = useRef<HTMLTextAreaElement>(null);
  const fileInput = useRef<HTMLInputElement>(null);
  useEffect(() => { alive.current = true; return () => { alive.current = false; }; }, []);

  /** 초안을 바꾼다. 요청을 기다리는 사이 방을 옮겼으면 남겨 둔 초안에 바로 쓴다. */
  const change = (f: (d: Draft) => Partial<Draft>) => {
    const now = alive.current ? latest.current : readDraft(room);
    const next = { ...now, ...f(now) };
    latest.current = next;
    writeDraft(room, next);
    setDraft(next);
  };
  const focusEnd = () => requestAnimationFrame(() => { // 글이 그려진 뒤
    const at = box.current;
    at?.focus();
    at?.setSelectionRange(at.value.length, at.value.length);
  });

  const canAttach = !!chat && chat.trashDays == null;
  const upload = async (files: File[]) => {
    setError(null);
    if (!chat) return;
    if (!canAttach) { if (files.length) setError("휴지통에 있는 방입니다 — 되살린 뒤 첨부하세요."); return; }
    for (const f of files) {
      if (latest.current.attached.length + uploads.current >= chat.maxAttachments) { setError(`첨부는 한 말에 ${chat.maxAttachments}개까지입니다.`); return; }
      if (f.size > chat.maxAttachmentBytes) { setError(`${f.name}: 파일 하나는 ${Math.round(chat.maxAttachmentBytes / 1048576)}MB까지입니다.`); continue; }
      setUploading(++uploads.current);
      try {
        const res = await post(room, "Attach", { file: f.name ? f : new File([f], "capture.png", { type: f.type }) });
        const { name, path, url, image } = (await res.json()) as Attached;
        change((d) => ({ attached: [...d.attached, { name, path, url, image }] }));
      } catch (e) {
        setError(`${f.name}: ${errorText(e)}`);
      } finally {
        setUploading(--uploads.current);
      }
    }
  };

  useImperativeHandle(ref, () => ({
    quote: (q) => { change(() => ({ quote: q })); box.current?.focus(); },
    insert: (text) => { change((d) => ({ text: [d.text.trimEnd(), text].filter(Boolean).join("\n\n") })); focusEnd(); },
    giveBack: (prompt) => {
      const body = splitAttached(prompt).body;
      const mine = sent.current.indexOf(body);
      if (mine < 0) return; // 같은 방을 연 다른 탭까지 채우면 두 번 보낼 수 있다
      sent.current.splice(mine, 1);
      change((d) => (d.text ? {} : { text: body }));
    },
    upload: (files) => void upload(files),
  }));

  const send = async (interrupt: boolean) => {
    const d = latest.current;
    const text = d.text.trim();
    if (!text && d.attached.length === 0) { box.current?.focus(); return; }
    if (uploads.current > 0) { setError("첨부를 올리는 중입니다 — 다 올라간 뒤 보내세요."); return; } // 지금 보내면 그 파일이 다음 말로 넘어간다
    setError(null);
    const bare = !d.quote && d.attached.length === 0;
    const bang = bare && !d.request ? /^!\s*(\S[\s\S]*)$/.exec(text)?.[1] : undefined;
    if (bang && /[\r\n]/.test(bang)) { setError("'!' 명령은 한 줄만 됩니다."); return; }
    // 앱이 처리하는 기본 명령 — CLI는 새 세션으로 넘어가거나 이 세션에서만 바꾼다
    const slash = d.request || bang ? null : /^\/(clear|reset|new|model|effort)(?=\s|$)([\s\S]*)$/.exec(text);
    if (slash && !bare) { setError(`/${slash[1]}에는 인용 · 첨부를 붙일 수 없습니다 — 빼고 다시 보내세요.`); return; }

    // 응답을 기다리는 사이 이어 쓴 글이 앞 글에 붙거나 같은 말이 두 번 가지 않게 먼저 비우고, 실패하면 되돌린다
    change(() => ({ text: "", quote: null, attached: [], request: null }));
    try {
      if (bang) await post(room, "Shell", { command: bang.trim() });
      else if (slash && /^(clear|reset|new)$/.test(slash[1]!)) {
        const { id } = (await (await post(room, "NewSession", {})).json()) as { id: string };
        if (alive.current) onPick(id); // 그 사이 다른 방으로 옮겼으면 그 이동을 덮지 않는다
        return;
      } else if (slash) {
        await post(room, "SlashSetting", { name: slash[1]!, value: slash[2]!.trim() });
        onSettings();
        return;
      } else {
        const said = d.quote ? `${quoteBlock(d.quote)}\n\n${d.text}` : d.text;
        const files = d.attached.map((a) => `[첨부] ${a.path}`).join("\n");
        const full = files ? (said.trim() ? `${said.trimEnd()}\n\n${files}` : files) : said;
        sent.current = [...sent.current, splitAttached(full).body].slice(-MaxSent);
        if (d.request) await post(room, "ModeRequest", { text: full, ...d.request.fields, ...(interrupt ? { interrupt: "true" } : {}) });
        else await post(room, interrupt ? "Interrupt" : "Send", { text: full });
      }
      onSent();
    } catch (e) {
      setError(errorText(e));
      change((now) => ({ text: now.text || d.text, quote: now.quote ?? d.quote, attached: [...d.attached, ...now.attached], request: now.request ?? d.request }));
    }
  };

  const list = useCommandList(room, refresh, draft.text, (text) => { change(() => ({ text })); focusEnd(); });
  const onKeyDown = (e: KeyboardEvent) => {
    if (e.nativeEvent.isComposing) return; // 한글 조합 중 Enter는 글자 확정이다
    if (list.onKey(e)) return;
    if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); void send(false); }
  };
  const onPaste = (e: ClipboardEvent) => {
    const { files, types } = e.clipboardData;
    // 글자가 같이 있으면(Excel · Word 복사 등) 보통 붙여 넣기
    if (files.length === 0 || types.includes("text/plain") || types.includes("text/html")) return;
    e.preventDefault();
    void upload([...files]);
  };
  const stop = useAction(room);
  const { quote, attached, request } = draft;
  return (
    <div className="composer">
      {peers.length > 0 && <div className="warn-line" role="status">⚠ 같은 저장소에서 {peers.map((n) => `'${n}'`).join(", ")} 작업 중 — 커밋 전에 곁칸 '변경' 탭에서 인덱스를 보세요.</div>}
      {queue.length > 0 && <Queue room={room} items={queue} />}
      {picking && <ModePick room={room} current={request} onClose={() => { setPicking(false); box.current?.focus(); }} onPick={(r) => { change(() => ({ request: r })); setPicking(false); box.current?.focus(); }} />}
      {list.view}
      <form className="island" autoComplete="off" onSubmit={(e) => { e.preventDefault(); void send(false); }}>
        <StepsTray steps={steps} />
        {quote && <Tag onRemove={() => change(() => ({ quote: null }))} label="인용 빼기">{quote.who}{quote.when && ` ${quote.when}`}: {quote.text.replace(/\s+/g, " ").slice(0, 120)}</Tag>}
        {request && <Tag onRemove={() => change(() => ({ request: null }))} label="외부 요청 빼기">외부 요청: {request.label} — 이 말과 함께 보냅니다</Tag>}
        {(attached.length > 0 || uploading > 0) && (
          <div className="attach-chips">
            {attached.map((a) => (
              <span key={a.path} className="chip attach-chip">
                {a.image && <img src={a.url} alt="" />}<span className="cut">{a.name}</span>
                <button type="button" className="chip-x" title="첨부 빼기 (올린 파일은 방 첨부 폴더에 남음)" aria-label={`${a.name} 첨부 빼기`} onClick={() => change((d) => ({ attached: d.attached.filter((b) => b.path !== a.path) }))}>✕</button>
              </span>
            ))}
            {uploading > 0 && <span className="muted">올리는 중 {uploading}개…</span>}
          </div>
        )}
        <textarea id="text" ref={box} rows={1} aria-label="지휘자에게 말하기" placeholder="지휘자에게 말하기 (Enter 보내기 · Shift+Enter 줄바꿈)" maxLength={chat?.maxPromptChars}
          value={draft.text} onChange={(e) => { list.reopen(); change(() => ({ text: e.target.value })); }} onKeyDown={onKeyDown} onPaste={onPaste} onBlur={list.close} {...list.aria} />
        {(error ?? stop.error) && <div className="error-line" role="alert">{error ?? stop.error}</div>}
        <div className="island-bar">
          {(canAttach || chat?.canModeRequest) && (
            <Menu label="+" title="첨부 · 외부 에이전트 요청" up>
              {canAttach && <button type="button" title={`끌어 놓기 · 캡처 붙여 넣기도 됨, 하나 ${Math.round(chat.maxAttachmentBytes / 1048576)}MB · 한 말에 ${chat.maxAttachments}개까지`} onClick={() => fileInput.current?.click()}>파일 첨부</button>}
              {chat?.canModeRequest && <button type="button" title="모드 · 에이전트 · 추론 강도를 골라 지휘자에게 외부 에이전트 요청을 보냅니다" onClick={() => setPicking(true)}>외부 에이전트 요청</button>}
            </Menu>
          )}
          <input ref={fileInput} type="file" multiple hidden onChange={(e) => { void upload([...(e.target.files ?? [])]); e.target.value = ""; }} />
          {chat && <Switches room={room} chat={chat} askRest={askRest} onPatch={onPatch} onError={setError} />}
          <span className="push island-acts">
            {busy && <button type="button" className="btn danger" disabled={stop.busy} onClick={() => void stop.run("Stop")}>중지</button>}
            {busy && <button type="button" className="btn" title="지금 턴을 멈추고 이 말을 바로 보냅니다 (기다리는 말은 남음)" onClick={() => void send(true)}>끼어들기</button>}
            <button type="submit" className="btn primary">보내기</button>
          </span>
        </div>
      </form>
      {chat && <details className="hint"><summary>권한: {chat.levelName}</summary>{chat.levelText}</details>}
    </div>
  );
}

const Tag = ({ label, onRemove, children }: { label: string; onRemove: () => void; children: ReactNode }) => (
  <div className="tag"><span className="cut">{children}</span><button type="button" className="chip-x" title={label} aria-label={label} onClick={onRemove}>✕</button></div>
);

/** 진행 단계 요약. 펴면 목록 — 곁칸 단계 탭과 같은 것. */
function StepsTray({ steps }: { steps: StepItem[] }) {
  if (steps.length === 0) return null;
  const done = steps.filter((s) => s.status === "completed").length;
  const now = steps.find((s) => s.status === "in_progress");
  return (
    <details className="tray">
      <summary>단계 {done}/{steps.length}{now ? ` · 지금: ${now.subject}` : done === steps.length ? " · 모두 끝남" : ""}</summary>
      <ol>{steps.map((s) => <li key={s.id} className={s.status}>{s.subject}</li>)}</ol>
    </details>
  );
}

/** 턴이 끝나기를 기다리는 말: 하나씩 지금 보내기 · 취소. */
function Queue({ room, items }: { room: string; items: QueuedMessage[] }) {
  const { busy, error, run } = useAction(room);
  return (
    <div className="queue">
      <span className="muted">기다리는 말 {items.length}</span>
      {items.map((q) => {
        const text = displayText(q.text);
        const line = text.replace(/\s+/g, " ").trim();
        return (
          <span key={q.id} className="chip queued" title={text.slice(0, 500)}>
            <span className="cut">{line.length > 40 ? `${line.slice(0, 40)}…` : line}</span>
            <button type="button" className="link" disabled={busy} title="지금 턴을 멈추고 이 말을 바로 보냅니다" onClick={() => void run("SendNow", { queued: q.id })}>지금</button>
            <button type="button" className="chip-x" disabled={busy} title="이 말 취소" aria-label="이 말 취소" onClick={() => void run("CancelQueued", { queued: q.id })}>✕</button>
          </span>
        );
      })}
      {error && <span className="error-line" role="alert">{error}</span>}
    </div>
  );
}

const switches = [
  { key: "planNext", handler: "PlanNext", name: "계획 먼저", title: "켜면 다음 말은 지휘자가 먼저 계획을 세워 계획 카드로 묻습니다. 승인하면 바로 진행하고 이 스위치는 꺼집니다." },
  { key: "askRunMode", handler: "AskRunMode", name: "외부 요청 전에 묻기", title: "켜면 지휘자가 외부 에이전트(run_mode)를 부를 때마다 카드로 묻습니다 — 에이전트 · 추론 강도를 바꿔 허가하거나 거절합니다. 다음 실행부터 적용됩니다." },
  { key: "chrome", handler: "Chrome", name: "Chrome 쓰기", title: "켜면 지휘자가 사용자의 실제 Chrome(Claude in Chrome 확장, 로그인된 상태)을 씁니다 — 탭을 열고 읽고 누를 수 있습니다(이 앱 · 대시보드 주소는 열지 않음). 켜기는 다음 실행부터, 끄면 지금 턴도 멈춥니다." },
  { key: "peers", handler: "Peers", name: "다른 세션과 대화", title: "켜면 지휘자가 이 PC의 다른 Claude 세션(터미널 CLI · 데스크톱 앱 Code 세션)을 보고 말을 보낼 수 있습니다 — 보낼 때마다 카드로 묻습니다. 켠 방만 다른 세션의 말을 받고(도는 동안), 끈 방은 받지 않습니다. 다음 실행부터 적용됩니다." },
] as const;

function Switches({ room, chat, askRest, onPatch, onError }: { room: string; chat: ChatJson; askRest: AskRest; onPatch: (saved: Partial<ChatJson>) => void; onError: (text: string | null) => void }) {
  const [saving, setSaving] = useState<string | null>(null);
  const toggle = async (s: (typeof switches)[number], on: boolean) => {
    const endRest = s.key === "planNext" && !on ? async () => {} : askRest(); // 계획 먼저를 끄는 것은 돌던 실행을 이어 쓴다
    if (!endRest) return;
    setSaving(s.key);
    onError(null);
    onPatch({ [s.key]: { on } });
    try {
      await post(room, s.handler, { on: String(on) });
      await endRest();
    } catch (e) {
      onPatch({ [s.key]: { on: !on } });
      onError(errorText(e));
    } finally {
      setSaving(null);
    }
  };
  return switches.map((s) => {
    const value = chat[s.key];
    return value && (
      <button key={s.key} type="button" role="switch" aria-checked={value.on} className="switch-chip" title={s.title} disabled={saving === s.key} onClick={() => void toggle(s, !value.on)}>{s.name}</button>
    );
  });
}

interface Command { name: string; hint: string | null; kind: string; description: string | null }
interface Snippet { name: string; text: string }
interface Choice { key: string; label: string; kind: string; desc: string; text: string; exact: string }

const kindNames: Record<string, string> = { command: "명령", skill: "스킬", builtin: "기본", terminal: "터미널" };

/** 이름 앞이 맞는 것 먼저, 그다음 가운데가 맞는 것. */
function ranked<T extends { name: string }>(list: T[], q: string): T[] {
  const at = (c: T) => c.name.toLowerCase().indexOf(q);
  return [...list.filter((c) => at(c) === 0), ...list.filter((c) => at(c) > 0)].slice(0, 8);
}

function choicesFor(text: string, commands: Command[], snippets: Snippet[]): Choice[] {
  // '/' 뒤가 이름에 쓰는 글자뿐일 때만 — 경로("/c/Users…")를 쓸 때는 열지 않는다
  if (/^\/[A-Za-z0-9:._-]*$/.test(text)) {
    return ranked(commands, text.slice(1).toLowerCase()).map((c) => ({ key: `/${c.name}`, label: `/${c.name}${c.hint ? ` ${c.hint}` : ""}`, kind: kindNames[c.kind] ?? c.kind, desc: c.description ?? "", text: `/${c.name} `, exact: `/${c.name}` }));
  }
  if (/^;[^\n]*$/.test(text)) {
    return ranked(snippets, text.slice(1).trim().toLowerCase()).map((s) => ({ key: `;${s.name}`, label: `;${s.name}`, kind: "상용구", desc: s.text, text: s.text, exact: "" }));
  }
  return [];
}

/** 입력칸 위 '/' 명령 · ';' 상용구 목록. 고르면 글만 넣는다 (보내지 않는다). */
function useCommandList(room: string, refresh: number, text: string, onInsert: (text: string) => void) {
  const { data } = useRoomJson<{ commands: Command[]; snippets: Snippet[] }>(room, "Commands", true, refresh);
  const [index, setIndex] = useState(0);
  const [closed, setClosed] = useState(false); // 고른 뒤 · Esc · 입력칸을 떠난 뒤 — 다시 고칠 때까지
  const shown = closed || !data ? [] : choicesFor(text, data.commands, data.snippets);
  const at = Math.min(index, shown.length - 1);
  const pick = (c: Choice) => { setClosed(true); onInsert(c.text); };
  const onKey = (e: KeyboardEvent): boolean => {
    const c = shown[at];
    if (!c) return false;
    if (e.key === "ArrowDown" || e.key === "ArrowUp") setIndex((at + (e.key === "ArrowDown" ? 1 : shown.length - 1)) % shown.length);
    else if (e.key === "Escape") { e.stopPropagation(); setClosed(true); }
    else if (e.key === "Tab" || (e.key === "Enter" && !e.shiftKey && text !== c.exact)) pick(c); // 이름을 다 쳤으면 Enter는 보내기
    else return false;
    e.preventDefault();
    return true;
  };
  const view = shown.length > 0 && (
    <div className="cmd-list" role="listbox" id="cmd-list" aria-label="명령 · 상용구">
      {shown.map((c, i) => (
        <div key={c.key} id={`cmd-${i}`} role="option" aria-selected={i === at} className="cmd-item" onMouseDown={(e) => { e.preventDefault(); pick(c); }}>
          <span className="mono">{c.label}</span><span className="badge">{c.kind}</span><span className="muted cut">{c.desc}</span>
        </div>
      ))}
    </div>
  );
  const aria = shown.length > 0 ? { "aria-controls": "cmd-list", "aria-activedescendant": `cmd-${at}` } : {};
  return { view, aria, onKey, close: () => setClosed(true), reopen: () => { setClosed(false); setIndex(0); } };
}
