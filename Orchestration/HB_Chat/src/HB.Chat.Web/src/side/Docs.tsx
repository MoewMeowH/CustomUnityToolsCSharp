import { useEffect, useState } from "react";
import type { DocGroupJson, DocLinkJson, DocRowJson, DocsJson } from "../api-types";
import { Html } from "../chat/Body";
import type { FileAt } from "../chat/fileRefs";
import { errorText, getText, roomUrl } from "../shared/api";
import { useRoomJson } from "../shared/useRoomJson";
import { followDocLink } from "./docLinks";
import { FileBody } from "./FileBody";
import type { TabProps } from "./Runs";

type Open = (path: string) => void;

/** 문서 탭: 대화에서 누른 파일(file)이 있으면 그것을, 아니면 이 방에서 다룬 계획서 · 로그와 작업 폴더 최근 것 → 누르면 본문 (읽기 전용). 본문을 읽는 동안 목록은 다시 받지 않는다. */
export function Docs({ room, shown, refresh, open, onOpen, file, onFile }: TabProps & { open: string | null; onOpen: (path: string | null) => void; file: FileAt | null; onFile: (file: FileAt | null) => void }) {
  const { data, error } = useRoomJson<DocsJson>(room, "DocsJson", shown && open === null && file === null, refresh);
  const [folder, setFolder] = useState<boolean | null>(null); // 사용자가 펴거나 접은 값 — 없으면 방 목록이 비었을 때만 편다
  const handled = data?.room;
  const folderOpen = folder ?? !handled?.length;
  return (
    <>
      <div className="scroll" hidden={open !== null || file !== null}>
        {error && <p className="error-line" role="alert">문서 목록을 받지 못했어요 — {error}</p>}
        {!data && !error && <p className="muted">받는 중…</p>}
        {data && !data.hasWorkspace && <p className="muted">이 방에는 작업 폴더가 없어요.</p>}
        {data?.hasWorkspace && data.recent.length === 0 && <p className="muted">이 방 작업 폴더에 계획서(docs/plans) · 작업 로그(docs/worklog)가 없어요.</p>}
        {data && data.recent.length > 0 && (
          <>
            {(handled || data.roomFailed) && <h3 className="side-h">이 방에서 다룬 문서</h3>}
            {data.roomFailed && <p className="muted">세션 기록을 읽지 못했어요.</p>}
            {handled?.length === 0 && <p className="muted">이 방에서 다룬 계획서 · 로그가 없어요.</p>}
            {handled?.map((g) => <Group key={g.folder} g={g} named={handled.length > 1} onOpen={onOpen} />)}
            <details className="docs-folder" open={folderOpen}>
              <summary className="side-h" onClick={(e) => { e.preventDefault(); setFolder(!folderOpen); }}>작업 폴더 최근</summary>
              {data.recent.map((g) => <Group key={g.folder} g={g} named onOpen={onOpen} />)}
            </details>
          </>
        )}
      </div>
      {file && <FileBody key={file.path} room={room} at={file} onOpen={onFile} />}
      {open !== null && !file && <DocBody key={open} room={room} path={open} onOpen={onOpen} />}
    </>
  );
}

function Group({ g, named, onOpen }: { g: DocGroupJson; named: boolean; onOpen: Open }) {
  return (
    <div className="docs-group">
      {named && <p><b>{g.name}</b> <span className="muted mono">{g.folder}</span></p>}
      {g.index && <p><DocLink doc={{ ...g.index, title: "작업 로그 색인" }} onOpen={onOpen} /> <span className="muted">{g.indexAt}</span></p>}
      <DocRows rows={g.rows} onOpen={onOpen} />
      {g.looseLogs.length > 0 && <p className="muted">짝 계획서가 없는 로그</p>}
      <DocRows rows={g.looseLogs} onOpen={onOpen} />
    </div>
  );
}

function DocRows({ rows, onOpen }: { rows: DocRowJson[]; onOpen: Open }) {
  return (
    <ul className="rows">
      {rows.map((r) => (
        <li key={r.doc.path}>
          <DocLink doc={r.doc} onOpen={onOpen} />
          {r.log && <DocLink doc={{ ...r.log, title: "로그" }} onOpen={onOpen} />}
          <span className="muted">{r.isLog && "로그 · "}{r.note}</span>
          {r.status && <div className="muted doc-status" title={r.status}>{r.status}</div>}
        </li>
      ))}
    </ul>
  );
}

const DocLink = ({ doc, onOpen }: { doc: DocLinkJson; onOpen: Open }) => (
  <button type="button" className="link" data-doc={doc.path} onClick={() => onOpen(doc.path)}>{doc.title}</button>
);

function DocBody({ room, path, onOpen }: { room: string; path: string; onOpen: (path: string | null) => void }) {
  const [html, setHtml] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    const abort = new AbortController();
    getText(roomUrl(room, `Doc&path=${encodeURIComponent(path)}`), abort.signal).then(setHtml, (e: unknown) => { if (!abort.signal.aborted) setError(errorText(e)); });
    return () => abort.abort();
  }, [room, path]);

  return (
    <div className="scroll">
      <div className="dock-tools">
        <button type="button" className="btn" autoFocus onClick={() => onOpen(null)}>← 목록</button>
        <span className="path mono" title={path}><bdi>{path}</bdi></span>
      </div>
      {error && <p className="error-line" role="alert">문서를 열지 못했어요 — {error}. 작업 폴더 docs의 계획서 · 작업 로그만 열려요.</p>}
      {html === null && !error && <p className="muted">받는 중…</p>}
      {/* 서버가 SafeMarkdown으로 그린 HTML */}
      {html !== null && <div className="docs-body" onClick={(e) => followDocLink(e, path, onOpen)}><Html className="md body" html={html} /></div>}
    </div>
  );
}
