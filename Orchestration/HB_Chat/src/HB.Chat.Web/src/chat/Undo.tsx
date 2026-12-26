import { useEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import type { UndoneJson, UndoOutcome, UndoPreview } from "../api-types";
import { errorText, post } from "../shared/api";
import { Icon } from "../shared/Icons";

const Title = "마지막 답 되돌리기";
const ask = async <T,>(room: string, handler: string, fields: Record<string, string> = {}) => (await (await post(room, handler, fields)).json()) as T;

/** 무엇이 돌아가는지 묻는다. 창이 두 번 그려져도 한 번만 묻게 누른 쪽에서 부른다. */
export const askUndo = (room: string) => ask<UndoPreview>(room, "UndoPreview");

/** 되돌리기 확인 창: 돌아갈 파일 · 건너뛸 파일 · 돌아가지 않는 것을 먼저 보인다. */
export function UndoDialog({ room, plan, onClose, onDone }: { room: string; plan: Promise<UndoPreview>; onClose: () => void; onDone: (done: UndoOutcome) => void }) {
  const box = useRef<HTMLDialogElement>(null);
  const [got, setGot] = useState<UndoPreview | null>(null);
  const [files, setFiles] = useState(true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => { box.current?.showModal(); }, []);
  useEffect(() => {
    let gone = false;
    plan.then((p) => { if (!gone) setGot(p); }, (e: unknown) => { if (!gone) setError(errorText(e)); });
    return () => { gone = true; };
  }, [plan]);
  useEffect(() => {
    if (!busy) return;
    const stay = (e: KeyboardEvent) => { if (e.key === "Escape") e.preventDefault(); }; // 되돌리는 중에는 닫히지 않는다
    document.addEventListener("keydown", stay);
    return () => document.removeEventListener("keydown", stay);
  }, [busy]);

  const some = !!got && got.files.length + got.skipped.length > 0;
  const go = async () => {
    setBusy(true);
    setError(null);
    try {
      onDone(await ask<UndoOutcome>(room, "Undo", { ask: got!.ask, files: String(got!.canFiles && some && files) }));
      onClose();
    } catch (e) {
      setError(errorText(e));
      setBusy(false);
    }
  };
  return createPortal(
    <dialog ref={box} className="picker undo-box" aria-label={Title} onClose={onClose}>
      <div className="picker-top">
        <h2>{Title}</h2>
        <button type="button" className="btn push" title="닫기 (Esc)" aria-label="닫기" disabled={busy} onClick={() => box.current?.close()}><Icon name="x" /></button>
      </div>
      <p>마지막 답과 그 앞의 내 말을 대화에서 걷어내요. 지휘자도 그 말을 모르게 돼요. 새 말을 보내기 전까지는 되살릴 수 있어요.</p>
      {!got && !error && <p className="muted">고친 파일을 확인하는 중…</p>}
      {got && (
        <div className="undo-files">
          {got.canFiles && some && <label className="check"><input type="checkbox" name="files" checked={files} disabled={busy} onChange={(e) => setFiles(e.target.checked)} /> <span>파일도 되돌리기</span></label>}
          {got.canFiles && !some && <p className="muted">이 답이 고친 파일이 없어요.</p>}
          {!got.canFiles && <p className="muted">파일은 되돌릴 수 없어요 — {got.whyNoFiles}</p>}
          {files && <Paths title={`답 전으로 돌아가는 파일 ${got.files.length}개`} list={got.files} />}
          {files && <Paths title={`그대로 두는 파일 ${got.skipped.length}개 — 이 답이 쓴 내용 그대로인지 확인되지 않아요`} list={got.skipped} />}
          <Paths title={got.canFiles ? `서브에이전트가 고쳐 돌아가지 않는 파일 ${got.agentFiles.length}개` : `그대로 남는 파일 ${got.agentFiles.length}개`} list={got.agentFiles} />
          <p className="muted">{got.commands > 0 && `이 답이 돌린 명령 ${got.commands}개가 바꾼 것(파일 · 커밋 · push)은 돌아가지 않아요. `}밖으로 보낸 것과 새로 생긴 빈 폴더도 남아요.</p>
        </div>
      )}
      {error && <p className="error-line" role="alert">{error}</p>}
      <div className="picker-row">
        <button type="button" className="btn" disabled={busy} onClick={() => box.current?.close()}>취소</button>
        <button type="button" className="btn primary" disabled={!got || busy} onClick={() => void go()}>{busy ? "되돌리는 중…" : "되돌리기"}</button>
      </div>
    </dialog>,
    document.body,
  );
}

const Paths = ({ title, list }: { title: string; list: string[] }) => list.length > 0 && <div>{title}<ul className="mono">{list.map((p) => <li key={p}>{p}</li>)}</ul></div>;

/** 되돌린 자리의 줄. 새 말을 보내면 사라진다. */
export function UndoneLine({ room, undone, onDone }: { room: string; undone: UndoneJson; onDone: (done: UndoOutcome) => void }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const redo = async () => {
    setBusy(true);
    setError(null);
    try { onDone(await ask<UndoOutcome>(room, "Redo", { step: undone.id })); } catch (e) { setError(errorText(e)); }
    setBusy(false);
  };
  return (
    <div className="system undone" role="status">
      {undone.text}
      <button type="button" className="link" disabled={busy} title="걷어낸 답과 되돌린 파일을 다시 가져와요 (새 말을 보내기 전까지)" onClick={() => void redo()}>{busy ? "되살리는 중…" : "되살리기"}</button>
      {error && <div className="error-line" role="alert">{error}</div>}
    </div>
  );
}
