import { useEffect, useRef, useState, type CSSProperties } from "react";
import type { FileJson } from "../api-types";
import { Html } from "../chat/Body";
import type { FileAt } from "../chat/fileRefs";
import { errorText, roomJson } from "../shared/api";
import { followDocLink } from "./docLinks";

/** 대화에서 누른 파일을 읽기 전용 글로 보인다. 줄이 없는 .md는 그려서, 나머지는 줄 번호와 함께. */
export function FileBody({ room, at, onOpen }: { room: string; at: FileAt; onOpen: (at: FileAt | null) => void }) {
  const [file, setFile] = useState<FileJson | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [copied, setCopied] = useState(false);
  useEffect(() => {
    const abort = new AbortController();
    roomJson<FileJson>(room, `FileJson&path=${encodeURIComponent(at.path)}`, abort.signal).then((f) => { setFile(f); setError(null); }, (e: unknown) => { if (!abort.signal.aborted) setError(errorText(e)); });
    return () => abort.abort();
  }, [room, at]);
  const copy = () => void navigator.clipboard.writeText(at.path).then(() => setCopied(true), () => { /* 복사 권한이 없으면 표시가 바뀌지 않는다 */ });
  const why = error ?? file?.why;
  return (
    <div className="scroll file">
      <div className="dock-tools">
        <button type="button" className="btn" autoFocus onClick={() => onOpen(null)}>← 목록</button>
        <span className="path mono" title={at.path}><bdi>{at.path}</bdi></span>
        <button type="button" className="btn" onClick={copy}>{copied ? "복사됨" : "경로 복사"}</button>
      </div>
      {why && <p className="error-line" role="alert">{why}</p>}
      {!file && !error && <p className="muted">받는 중…</p>}
      {file?.html != null && at.line === null
        ? <div className="docs-body" onClick={(e) => followDocLink(e, at.path, (path) => onOpen({ path, line: null }))}><Html className="md body" html={file.html} /></div>
        : file?.text != null && <Lines text={file.text} at={at} />}
    </div>
  );
}

/** 줄 번호 칸과 글 칸을 따로 둔다 — 글만 골라 복사되고, 긴 파일도 줄마다 칸을 만들지 않는다. */
function Lines({ text, at }: { text: string; at: FileAt }) {
  const { line } = at;
  const mark = useRef<HTMLDivElement>(null);
  const count = text.split("\n").length - (text.endsWith("\n") ? 1 : 0) || 1;
  const shown = line !== null && line >= 1 && line <= count ? line : null;
  useEffect(() => { mark.current?.scrollIntoView({ block: "center" }); }, [at, shown]); // 같은 줄을 다시 눌러도 그 줄로
  return (
    <>
      {line !== null && shown === null && <p className="muted">{line}줄이 없습니다 — 지금은 {count.toLocaleString()}줄입니다.</p>}
      <div className="file-text">
        <pre className="file-lines" aria-hidden="true">{Array.from({ length: count }, (_, i) => i + 1).join("\n")}</pre>
        <div className="file-code">
          {shown !== null && <div className="file-mark" ref={mark} style={{ "--line": shown - 1 } as CSSProperties} />}
          <pre>{text}</pre>
        </div>
      </div>
    </>
  );
}
