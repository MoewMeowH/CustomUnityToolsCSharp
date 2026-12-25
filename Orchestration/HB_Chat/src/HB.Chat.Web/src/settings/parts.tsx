import { createContext, useContext, useEffect, useRef, useState, type FormEvent, type ReactNode } from "react";
import { errorText, postPage, type Fields } from "../shared/api";

export interface TabProps {
  /** 보이는 탭인가 — 다시 보일 때마다 새로 받는다. */
  active: boolean;
}

export interface Save {
  busy: boolean;
  /** 마지막 저장이 남긴 글. */
  note: { ok: boolean; text: string } | null;
  /** 준비가 걸리는 칸(그림 줄이기)은 Promise로 — 그동안도 busy. */
  run: (handler: string, fields?: Fields | Promise<Fields>) => Promise<boolean>;
}

/** 탭 JSON 고치기 — 늘 지금 값에서 고친다 (저장하는 동안 새로 받은 값을 덮지 않게). */
export type SetData<T> = (change: (now: T | null) => T | null) => void;

/** 섹션 하나의 저장: 보내는 동안 busy, 끝나면 한 일이나 실패한 까닭. 성공이든 실패든 끝나면 done(다시 받기). 한 번에 하나 — 도는 중에 또 부르면 듣지 않는다. */
export function useSave(done: () => void): Save {
  const [busy, setBusy] = useState(false);
  const [note, setNote] = useState<Save["note"]>(null);
  const running = useRef(false);
  const run: Save["run"] = async (handler, fields) => {
    if (running.current) return false;
    running.current = true;
    setBusy(true);
    setNote(null);
    try {
      const { text, failed } = await postPage("/Settings", handler, await fields);
      setNote({ ok: !failed, text: text ?? "저장했어요." });
      return !failed;
    } catch (e) {
      setNote({ ok: false, text: errorText(e) });
      return false;
    } finally {
      running.current = false;
      setBusy(false);
      done();
    }
  };
  return { busy, note, run };
}

/**
 * 고른 값을 먼저 보이고 저장한다. 실패하면 바꾸기 전 값으로 — 서버에 닿지 못하면 다시 받기로도 돌아오지 않는다.
 * 저장하는 동안 또 고르면 듣지 않는다 (칸을 disabled로 잠그면 키보드 초점을 잃는다).
 */
export async function saveShown<T extends object>(save: Save, setData: SetData<T>, before: Partial<T>, after: Partial<T>, handler: string, fields: Fields): Promise<boolean> {
  if (save.busy) return false;
  setData((d) => d && { ...d, ...after });
  const ok = await save.run(handler, fields);
  if (!ok) setData((d) => d && { ...d, ...before });
  return ok;
}

/** 그 폴더 .mcp.json의 서버 항목(state는 서버의 McpState): 실행할 명령, 없거나 못 쓰면 새 방이 어떻게 되는지. */
export const mcpText = (state: string, command: string | null | undefined) =>
  state === "unreadable" ? ".mcp.json을 읽지 못함 (고치기 전에는 새 방의 첫 말이 막힘)"
    : state === "placeholder" ? "견본 그대로 (<publish 폴더>를 고치기 전에는 연결 안 됨)"
      : command ?? "없음 (새 방은 연결을 끈 채 시작)";

/** 주소의 #으로 가리킨 섹션 (/Settings#cli). 옮겨 올 때마다 새 객체. */
export const SectionTarget = createContext<{ hash: string }>({ hash: "" });

export function Section({ id, title, warn, save, children }: { id?: string; title: string; warn?: boolean; save?: Save; children: ReactNode }) {
  const box = useRef<HTMLElement>(null);
  const target = useContext(SectionTarget);
  useEffect(() => { if (id && target.hash === `#${id}`) box.current?.scrollIntoView(); }, [target, id]);
  return (
    <section ref={box} id={id} className={warn ? "set-box warn" : "set-box"}>
      <h2>{title}</h2>
      {children}
      {save?.busy ? <p className="muted note" role="status">처리하는 중…</p> : save?.note && <p className={save.note.ok ? "ok note" : "error-line"} role={save.note.ok ? "status" : "alert"}>{save.note.text}</p>}
    </section>
  );
}

/** 탭 하나의 받기 상태. 받은 값이 있을 때는 오류만 — 옛 값을 보고 있다는 뜻이다. */
export const Loading = ({ error, onRetry, has = false }: { error: string | null; onRetry: () => void; has?: boolean }) =>
  error ? <p className="error-line" role="alert">설정을 {has && "새로 "}받지 못했어요 — {error} <button type="button" className="link" onClick={onRetry}>다시</button></p> : has ? null : <p className="muted">받는 중…</p>;

export const Warn = ({ children }: { children: ReactNode }) => <p className="warn-text note">{children}</p>;

/** 위험을 안다는 확인 칸이 있는 더하기 양식. 성공하면 비운다. */
export function AddForm({ save, handler, confirmText, submit = "더하기", onAdded, children }: { save: Save; handler: string; confirmText?: string; submit?: string; onAdded?: () => void; children: ReactNode }) {
  const send = async (e: FormEvent<HTMLFormElement>) => {
    e.preventDefault();
    const form = e.currentTarget;
    const read = () => Object.fromEntries(new FormData(form));
    const fields = read();
    if (!await save.run(handler, fields)) return;
    const now = read();
    if (Object.keys({ ...fields, ...now }).some((k) => fields[k] !== now[k])) return; // 그동안 다음 것을 쓰기 시작했으면 남긴다
    form.reset();
    onAdded?.();
  };
  return (
    <form className="add-form" onSubmit={(e) => void send(e)}>
      {children}
      {confirmText && <label className="check muted"><input type="checkbox" name="confirm" value="true" required /> {confirmText}</label>}
      <button type="submit" className="btn primary" disabled={save.busy}>{submit}</button>
    </form>
  );
}
