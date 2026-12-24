import { useEffect, useState } from "react";
import { errorText, roomJson } from "./api";
import type { ChangeFileJson, ChangesJson, DiffComment } from "./api-types";
import { CommentCard, DiffView } from "./Diff";

/** 변경 탭: 파일 목록 → 누르면 diff. refresh가 바뀌면(턴 끝 · 다시 붙음) 목록을 다시 받는다 — 보고 있는 diff는 그대로 둔다. */
export function Changes({ room, refresh, open, onOpen }: { room: string; refresh: number; open: string | null; onOpen: (path: string | null) => void }) {
  const [data, setData] = useState<ChangesJson | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [again, setAgain] = useState(0);
  useEffect(() => {
    const abort = new AbortController();
    roomJson<ChangesJson>(room, "ChangesJson", abort.signal).then(
      (d) => { setData(d); setError(null); },
      (e: unknown) => { if (!abort.signal.aborted) setError(errorText(e)); },
    );
    return () => abort.abort();
  }, [room, refresh, again]);

  if (open !== null) return <DiffView key={open} room={room} path={open} onBack={() => { onOpen(null); setAgain((n) => n + 1); }} />;
  return (
    <div className="changes-list">
      <div className="dock-tools">
        {data && !data.error && (
          <span className="changes-sum">
            이 방 <b>{data.mine}</b> · 다른 방 <b>{data.other}</b> · 출처 모름 <b>{data.unknown}</b>
            {data.truncated && ` (앞 ${data.files.length}개만)`}{data.hidden > 0 && ` · 숨김 ${data.hidden}개 (.hbchatignore)`}
          </span>
        )}
        <button type="button" className="btn push" onClick={() => setAgain((n) => n + 1)}>다시 받기</button>
      </div>
      {error && <p className="error-line" role="alert">변경 목록을 받지 못했습니다 — {error}</p>}
      {!data && !error && <p className="muted">변경 목록을 받는 중…</p>}
      {data && <List data={data} room={room} onOpen={onOpen} onDeleted={(id) => setData((d) => d && { ...d, orphans: d.orphans.filter((c) => c.id !== id) })} />}
    </div>
  );
}

function List({ data, room, onOpen, onDeleted }: { data: ChangesJson; room: string; onOpen: (path: string) => void; onDeleted: (id: string) => void }) {
  return (
    <>
      {data.working.length > 0 && (
        <p className="warn-line">같은 저장소에서 작업 중: {data.working.join(", ")} — 커밋 전에 아래 인덱스를 보세요.</p>
      )}
      {data.error ? (
        <>
          <p className="muted">{data.error}</p>
          {data.myEdits.length > 0 && <p className="changes-sum">이 방이 쓰기 도구로 부른 파일 (최근 {data.myEdits.length}개)</p>}
          {data.myEdits.map((e) => (
            <div key={e.path + e.at} className="f-row plain"><span className="path">{e.path}</span><span className="muted">{shortTime(e.at)} · {e.tool}</span></div>
          ))}
        </>
      ) : (
        <>
          <p className="muted mono root" title="저장소 루트">{data.root}</p>
          {data.addCommand && <p><CopyButton text={data.addCommand} label="이 방 파일만 add — 명령 복사" title={data.addCommand} /></p>}
          {data.stagedNotMineCount > 0 && (
            <div className="warn-line">
              인덱스(staged)에 이 방이 고치지 않은 파일 {data.stagedNotMineCount}개 — 커밋에 섞일 수 있습니다.
              <ul>{data.stagedNotMine.map((f) => <li key={f.path} className="mono">{f.path}{f.origin === "Other" && ` (${f.otherName})`}</li>)}</ul>
            </div>
          )}
          {data.files.length === 0 && <p className="muted">바뀐 파일이 없습니다.</p>}
          {data.files.map((f) => <FileRow key={f.path} f={f} onOpen={onOpen} />)}
          {data.orphans.length > 0 && <Orphans room={room} list={data.orphans} onDeleted={onDeleted} />}
        </>
      )}
    </>
  );
}

const statusNames: Record<string, string> = { A: "추가", M: "수정", D: "삭제", R: "이름", C: "복사", U: "충돌", "?": "새 파일" };

function FileRow({ f, onOpen }: { f: ChangeFileJson; onOpen: (path: string) => void }) {
  return (
    <button type="button" className="f-row" data-change={f.path} title={f.oldPath ? `${f.oldPath} → ${f.path}` : f.path} onClick={() => onOpen(f.path)}>
      <span className={`st ${f.status === "?" || f.status === "A" ? "add" : f.status === "D" || f.status === "U" ? "del" : "mod"}`}>{statusNames[f.status] ?? f.status}</span>
      <span className="path"><bdi>{f.path}</bdi></span>
      {f.staged && <span className="badge">staged</span>}
      {f.origin === "Mine" ? <span className="origin mine">이 방</span>
        : f.origin === "Other" ? <span className="origin other">{f.otherName}{f.otherCount > 1 && ` 외 ${f.otherCount - 1}`}</span>
        : <span className="origin" title="쓰기 도구 기록에 없음 — Bash · 다른 프로그램 · 이 앱 밖 세션">출처 모름</span>}
    </button>
  );
}

function Orphans({ room, list, onDeleted }: { room: string; list: DiffComment[]; onDeleted: (id: string) => void }) {
  return (
    <div className="diff-stale">
      <p className="muted">변경 목록에 없는 파일의 줄 코멘트 {list.length}개 (커밋 · 되돌림 · 숨김)</p>
      {list.map((c) => <CommentCard key={c.id} room={room} c={c} current={false} onDeleted={onDeleted} />)}
    </div>
  );
}

function shortTime(at: string): string {
  const d = new Date(at);
  const two = (n: number) => String(n).padStart(2, "0");
  return `${two(d.getMonth() + 1)}-${two(d.getDate())} ${two(d.getHours())}:${two(d.getMinutes())}`;
}

export function CopyButton({ text, label, title }: { text: string; label: string; title?: string }) {
  const [last, setLast] = useState({ text: "", label: "" }); // 복사할 글이 바뀌면 "복사함"을 물려받지 않는다
  return (
    <button type="button" className="btn" title={title} onClick={() => navigator.clipboard.writeText(text).then(() => setLast({ text, label: "복사함" }), () => setLast({ text, label: "복사 실패" }))}>
      {last.text === text && last.label ? last.label : label}
    </button>
  );
}
