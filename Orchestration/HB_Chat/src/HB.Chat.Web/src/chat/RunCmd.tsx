import { createContext, use, useLayoutEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { errorText, post } from "../shared/api";
import { Html } from "./Body";

const RelockMs = 1000; // 보낸 뒤 '도는 중' 알림이 올 때까지 — 두 번 눌러 두 번 돌지 않게

/** 실행 단추의 상태. null이면 단추가 없다 (휴지통 방 · 방 정보를 받기 전). */
export const RunContext = createContext<{ room: string; busy: boolean; onRan: () => void } | null>(null);

/** 지휘자 말풍선 본문. 한 줄짜리 cmd 코드 블록에 ▶ 단추를 단다 — 누르면 입력칸의 '!'처럼 바로 돈다. */
export function ConductorBody({ html }: { html: string }) {
  const ctx = use(RunContext);
  const box = useRef<HTMLDivElement>(null);
  const [blocks, setBlocks] = useState<{ pre: Element; command: string }[]>([]);
  const [error, setError] = useState<string | null>(null);
  const has = !!ctx && html.includes("language-cmd");
  useLayoutEffect(() => {
    if (!has) { setBlocks([]); return; }
    const found = [...box.current!.querySelectorAll("pre > code.language-cmd")]
      .filter((c) => !c.closest("blockquote")) // 남의 글을 인용한 것
      .map((c) => ({ pre: c.parentElement!, command: (c.textContent ?? "").trim() }))
      .filter((b) => b.command && !/[\r\n]/.test(b.command));
    found.forEach((b) => b.pre.classList.add("cmd"));
    setBlocks(found);
  }, [html, has]);
  return (
    <>
      <div ref={box}><Html className="body" html={html} /></div>
      {has && blocks.map((b, n) => createPortal(<RunButton command={b.command} onError={setError} />, b.pre, n))}
      {error && <p className="error-line" role="alert">명령을 돌리지 못했습니다 — {error}</p>}
    </>
  );
}

function RunButton({ command, onError }: { command: string; onError: (text: string | null) => void }) {
  const ctx = use(RunContext);
  const [sending, setSending] = useState(false);
  const sent = useRef(false); // 다시 그리기 전에 한 번 더 눌러도
  if (!ctx) return null;
  const run = async () => {
    if (sent.current) return;
    sent.current = true;
    setSending(true);
    onError(null);
    try {
      await post(ctx.room, "Shell", { command });
      ctx.onRan();
      await new Promise((done) => setTimeout(done, RelockMs));
    } catch (e) { onError(errorText(e)); }
    sent.current = false;
    setSending(false);
  };
  // 글자는 CSS로 넣는다 — 답장 인용이 본문 글을 읽을 때 섞이지 않게
  return <button type="button" className="run-cmd" aria-label="이 명령 실행" disabled={sending || ctx.busy} onClick={() => void run()}
    title={ctx.busy ? "앞 '!' 명령이 아직 돕니다" : "작업 폴더에서 바로 실행하고 결과를 지휘자에게 보냅니다 (승인 없음)"} />;
}
