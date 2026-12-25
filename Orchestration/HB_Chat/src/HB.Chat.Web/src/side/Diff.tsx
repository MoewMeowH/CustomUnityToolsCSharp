import { Fragment, memo, useCallback, useContext, useEffect, useMemo, useRef, useState, type MouseEvent } from "react";
import { errorText, post, roomJson } from "../shared/api";
import type { ChangeDiffJson, DiffComment, DiffLine } from "../api-types";
import { InsertContext } from "../chat/insert";
import { CopyButton } from "../shared/CopyButton";

/** 쓰던 코멘트 — 다시 받기 · 목록으로 · 다른 파일에 다녀와도 남는다 (이 탭 메모리에만, 파일마다 하나). */
interface Draft { row: number; line: string; text: string }
const drafts = new Map<string, Draft>();

/** 이만큼씩 묶어 보이지 않는 묶음은 브라우저가 그리지 않게 한다 (side.css .chunk). */
const ChunkLines = 200;

/** 쓰던 코멘트의 줄: 같은 자리 · 같은 원문, 없으면 같은 원문 첫 줄. */
function findRow(draft: Draft, lines: DiffLine[]): number | null {
  const same = (l: DiffLine | undefined) => !!l?.anchored && l.text === draft.line;
  if (same(lines[draft.row])) return draft.row;
  return lines.find(same)?.row ?? null;
}

export function DiffView({ room, path, onBack }: { room: string; path: string; onBack: () => void }) {
  const draftKey = `${room}\n${path}`;
  const [diff, setDiff] = useState<ChangeDiffJson | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [again, setAgain] = useState(0);
  const [formRow, setFormRow] = useState<number | null>(null);
  const [lost, setLost] = useState<Draft | null>(null); // 그 줄이 새 diff에 없는 쓰던 글
  const insert = useContext(InsertContext);
  const dropLost = () => { drafts.delete(draftKey); setLost(null); };
  const lostText = lost && `${path}\n> ${lost.line}\n${lost.text}`;
  useEffect(() => {
    const abort = new AbortController();
    roomJson<ChangeDiffJson>(room, `ChangeDiffJson&path=${encodeURIComponent(path)}`, abort.signal).then(
      (d) => {
        const draft = drafts.get(draftKey);
        const row = draft ? findRow(draft, d.lines) : null;
        setDiff(d);
        setError(null);
        setFormRow(row);
        setLost(draft && row === null ? draft : null);
      },
      (e: unknown) => { if (!abort.signal.aborted) setError(errorText(e)); },
    );
    return () => abort.abort();
  }, [room, path, draftKey, again]);

  const formBox = useRef<HTMLTextAreaElement>(null);
  const openForm = useCallback((line: DiffLine) => {
    if (drafts.has(draftKey) && formBox.current) { // 쓰던 글이 있으면 옮기지 않고 그 칸으로
      formBox.current.scrollIntoView({ block: "nearest" });
      formBox.current.focus();
      return;
    }
    setFormRow(line.row);
    setLost(null); // 줄이 사라진 글은 새 칸이 넘겨받는다
  }, [draftKey]);
  const closeForm = useCallback(() => { drafts.delete(draftKey); setFormRow(null); }, [draftKey]);
  const added = useCallback((c: DiffComment) => {
    setDiff((d) => d && { ...d, comments: [...d.comments, c] });
    closeForm();
  }, [closeForm]);
  const deleted = useCallback((id: string) => setDiff((d) => d && { ...d, comments: d.comments.filter((c) => c.id !== id) }), []);

  const { chunks, stale } = useMemo(() => arrange(diff), [diff]);
  return (
    <div className="diff-view">
      <div className="dock-tools">
        <button type="button" className="btn" onClick={onBack}>← 목록</button>
        <span className="path mono" title={path}><bdi>{path}</bdi></span>
        <button type="button" className="btn push" onClick={() => setAgain((n) => n + 1)}>다시 받기</button>
      </div>
      {error && <p className="error-line" role="alert">diff를 받지 못했어요 — {error}. 그 사이 변경 목록에서 빠졌을 수 있어요.</p>}
      {!diff && !error && <p className="muted">diff를 받는 중…</p>}
      {lost && lostText && (
        <div className="diff-card">
          <div className="diff-cmt-head">
            <span className="muted">쓰던 코멘트 — 그 줄이 새 diff에 없어요</span>
            <CopyButton text={lostText} label="복사" />
            <button type="button" className="btn" onClick={() => { insert(lostText); dropLost(); }}>입력창에 넣기</button>
            <button type="button" className="btn" onClick={dropLost}>버리기</button>
          </div>
          <div className="diff-cmt-text">{lost.text}</div>
        </div>
      )}
      {diff?.note && <p className="muted">{diff.note}</p>}
      {diff?.token && (
        <div className="diff" role="region" aria-label={`${path} diff`} tabIndex={0}>
          <div className="diff-in">
            {chunks.map((c) => (
              <Chunk key={c.start} lines={c.lines} comments={c.comments} room={room} path={path} token={diff.token ?? ""} draftKey={draftKey}
                formRow={formRow !== null && formRow >= c.start && formRow < c.start + ChunkLines ? formRow : null} formBox={formBox}
                onOpen={openForm} onCancel={closeForm} onAdded={added} onDeleted={deleted} />
            ))}
          </div>
        </div>
      )}
      {stale.length > 0 && (
        <div className="diff-stale">
          <p className="muted">이전 변경 내용 — 이 코멘트를 단 뒤 파일이 바뀌었어요.</p>
          {stale.map((c) => <CommentCard key={c.id} room={room} c={c} current={false} onDeleted={deleted} />)}
        </div>
      )}
    </div>
  );
}

interface ChunkData { start: number; lines: DiffLine[]; comments: DiffComment[] }
const none: DiffComment[] = []; // 코멘트 없는 묶음은 늘 같은 배열 — 다시 그리지 않게

function arrange(diff: ChangeDiffJson | null): { chunks: ChunkData[]; stale: DiffComment[] } {
  if (!diff) return { chunks: [], stale: [] };
  const current = diff.comments.filter((c) => c.token === diff.token && diff.lines[c.row]?.anchored);
  const chunks: ChunkData[] = [];
  for (let start = 0; start < diff.lines.length; start += ChunkLines) {
    const mine = current.filter((c) => c.row >= start && c.row < start + ChunkLines);
    chunks.push({ start, lines: diff.lines.slice(start, start + ChunkLines), comments: mine.length ? mine : none });
  }
  return { chunks, stale: diff.comments.filter((c) => !current.includes(c)) };
}

interface ChunkProps {
  lines: DiffLine[]; comments: DiffComment[]; room: string; path: string; token: string; draftKey: string;
  formRow: number | null; formBox: React.RefObject<HTMLTextAreaElement | null>;
  onOpen: (line: DiffLine) => void; onCancel: () => void; onAdded: (c: DiffComment) => void; onDeleted: (id: string) => void;
}

const Chunk = memo(function Chunk({ lines, comments, room, path, token, draftKey, formRow, formBox, onOpen, onCancel, onAdded, onDeleted }: ChunkProps) {
  const click = (e: MouseEvent) => {
    const row = (e.target as Element).closest(".dc, .ln")?.closest<HTMLElement>("[data-row]")?.dataset.row;
    const line = row === undefined ? undefined : lines.find((l) => l.row === Number(row));
    if (line) onOpen(line);
  };
  return (
    <div className="chunk" style={{ containIntrinsicHeight: `auto ${lines.length * 18}px` }} onClick={click}>
      {lines.map((l) => (
        <Fragment key={l.row}>
          {l.anchored ? (
            <div className={`dl ${l.kind.toLowerCase()}`} data-row={l.row}>
              <button type="button" className="dc" aria-label={`${l.new ?? l.old}행에 코멘트`} title="이 줄에 코멘트" />
              <span className="ln">{l.old}</span><span className="ln">{l.new}</span><span className="code">{l.text}</span>
            </div>
          ) : <div className={`dl ${l.kind.toLowerCase()}`}><span className="code">{l.text}</span></div>}
          {comments.length > 0 && comments.filter((c) => c.row === l.row).map((c) => <CommentCard key={c.id} room={room} c={c} current onDeleted={onDeleted} />)}
          {formRow === l.row && <CommentForm key={token} room={room} path={path} token={token} line={l} draftKey={draftKey} box={formBox} onCancel={onCancel} onAdded={onAdded} />}
        </Fragment>
      ))}
    </div>
  );
});

interface FormProps {
  room: string; path: string; token: string; line: DiffLine; draftKey: string; box: React.RefObject<HTMLTextAreaElement | null>;
  onCancel: () => void; onAdded: (c: DiffComment) => void;
}

function CommentForm({ room, path, token, line, draftKey, box, onCancel, onAdded }: FormProps) {
  const [text, setText] = useState(() => drafts.get(draftKey)?.text ?? "");
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => box.current?.focus(), [box]);
  const write = (value: string) => {
    setText(value);
    if (value.trim()) drafts.set(draftKey, { row: line.row, line: line.text, text: value });
    else drafts.delete(draftKey);
  };
  const save = async () => {
    if (!text.trim() || saving) return;
    setSaving(true);
    setError(null);
    try {
      const res = await post(room, "DiffComment", { path, token, row: String(line.row), text });
      onAdded((await res.json()) as DiffComment);
    } catch (e) {
      setSaving(false);
      setError(errorText(e));
    }
  };
  return (
    <div className="diff-card diff-form">
      <textarea ref={box} rows={3} maxLength={2000} placeholder="이 줄에 코멘트" aria-label="이 줄에 코멘트" value={text} disabled={saving} onChange={(e) => write(e.target.value)} />
      {error && <div className="error-line" role="alert">{error}</div>}
      <div className="diff-cmt-head">
        <button type="button" className="btn primary" disabled={saving || !text.trim()} onClick={() => void save()}>저장</button>
        <button type="button" className="btn" disabled={saving} onClick={onCancel}>취소</button>
      </div>
    </div>
  );
}

const commentLabel = (c: DiffComment) => (c.newLine != null ? `${c.path}:${c.newLine}` : `${c.path} (지운 줄, 옛 ${c.oldLine}행)`);

export function CommentCard({ room, c, current, onDeleted }: { room: string; c: DiffComment; current: boolean; onDeleted: (id: string) => void }) {
  const insert = useContext(InsertContext);
  const quoted = `${commentLabel(c)}\n> ${c.line}\n${c.text}`;
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const remove = async () => {
    setBusy(true);
    setError(null);
    try {
      await post(room, "DiffCommentDelete", { commentId: c.id });
      onDeleted(c.id);
    } catch (e) {
      setBusy(false);
      setError(errorText(e));
    }
  };
  return (
    <div className="diff-card" data-comment={c.id}>
      <div className="diff-cmt-head">
        <span className="muted mono">{commentLabel(c)}</span>
        {current ? <><CopyButton text={quoted} label="복사" /><button type="button" className="btn" onClick={() => insert(quoted)}>입력창에 넣기</button></> : <span className="muted mono">&gt; {c.line}</span>}
        <button type="button" className="btn" disabled={busy} onClick={() => void remove()}>지우기</button>
      </div>
      <div className="diff-cmt-text">{c.text}</div>
      {error && <div className="error-line" role="alert">{error}</div>}
    </div>
  );
}
