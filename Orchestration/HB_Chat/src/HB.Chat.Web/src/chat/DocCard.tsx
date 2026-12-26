import { createContext, use, useEffect, useLayoutEffect, useRef, useState, type FocusEvent, type MouseEvent } from "react";
import { flushSync } from "react-dom";
import type { ShownDocJson, ShownFileView } from "../api-types";
import { errorText, getJson } from "../shared/api";
import { fileSize } from "../shared/format";
import { followDocLink } from "../side/docLinks";
import { Html } from "./Body";

const Peek = 220; // 접힌 높이 — 글을 받기 전부터 이만큼 잡아 두어 대화가 밀리지 않는다
const Keep = 50;

/** 카드를 펴거나 접거나 그 안에서 자리를 옮긴 뒤 부른다 — 대화 칸이 맨 아래를 보고 있는지 다시 본다. */
export const MovedContext = createContext(() => {});

// 턴이 끝나면 진행 칸의 카드가 기록으로 옮겨져 새로 붙는다 — 그때 다시 받거나 접히지 않게 카드 밖에 둔다
const docs = new Map<string, ShownDocJson>();
const opened = new Set<string>();

function keep(url: string, doc: ShownDocJson) {
  docs.set(url, doc);
  if (docs.size > Keep) docs.delete(docs.keys().next().value!);
}

/** 긴 이름은 앞쪽만 줄인다 — 확장자는 늘 보이게 (받기 전에 무슨 파일인지 알게). */
function FileName({ name }: { name: string }) {
  const [, stem, ext] = /^(.+)(\.[^.\s]{1,16})$/.exec(name) ?? [];
  return stem ? <span className="shown-name"><span className="cut">{stem}</span>{ext}</span> : <span className="cut">{name}</span>;
}

export const Download = ({ file: f }: { file: ShownFileView }) => (
  <a className="btn" href={f.url!} download={f.name} title={`${f.name} 내려받기`}><FileName name={f.name} /> <span className="muted">{fileSize(f.bytes)}</span></a>
);

/** 지휘자가 보여 준 문서: 앞부분만 보이고 펼친다. 글은 화면에 가까워지면 받는다. */
export function DocCard({ file }: { file: ShownFileView }) {
  const url = file.doc!;
  const box = useRef<HTMLDivElement>(null), inner = useRef<HTMLDivElement>(null);
  const [doc, setDoc] = useState(() => docs.get(url));
  const [error, setError] = useState<string | null>(null);
  const [open, setOpen] = useState(() => opened.has(url));
  const [long, setLong] = useState(false);
  const moved = use(MovedContext);

  useEffect(() => {
    if (doc || error) return;
    const abort = new AbortController();
    const near = new IntersectionObserver((seen) => {
      if (!seen.some((s) => s.isIntersecting)) return;
      near.disconnect();
      getJson<ShownDocJson>(url, abort.signal).then((d) => { keep(url, d); setDoc(d); }, (e: unknown) => { if (!abort.signal.aborted) setError(errorText(e)); });
    }, { root: box.current!.closest(".feed"), rootMargin: "600px 0px" });
    near.observe(box.current!);
    return () => { near.disconnect(); abort.abort(); };
  }, [url, doc, error]);
  useLayoutEffect(() => { // 도표 · 창 폭에 따라 글의 높이가 바뀐다
    const at = inner.current;
    if (!at) return;
    const watch = new ResizeObserver(() => setLong(at.offsetHeight > Peek));
    watch.observe(at);
    return () => watch.disconnect();
  }, [doc]);

  const show = (on: boolean) => {
    if (on) opened.add(url); else opened.delete(url);
    flushSync(() => setOpen(on));
  };
  const toggle = () => {
    show(!open);
    if (open) box.current!.scrollIntoView({ block: "nearest" }); // 긴 글의 끝에서 접으면 카드가 화면 위로 사라진다
    moved();
  };
  const onBody = (e: MouseEvent) => {
    const jump = (e.target as Element).closest('a[href^="#"]:not([href="#"])');
    if (jump && !open) show(true); // 접힌 채로는 그 제목까지 갈 수 없다
    followDocLink(e, "", () => { /* 상대 링크는 갈 곳이 없다 — 사본에는 원래 폴더가 없다 */ });
    if (jump) moved();
  };
  const onFocus = (e: FocusEvent) => { // 접혀서 안 보이는 링크 · 단추로 키보드 초점이 들어갔다
    if (open || !long || !e.target.matches(":focus-visible")) return;
    show(true);
    e.target.scrollIntoView({ block: "nearest" });
    moved();
  };

  if (doc?.why) return <div className="shown-files"><Download file={file} /><span className="muted">{doc.why}</span></div>;
  return (
    <div className={open ? "doc-card open" : "doc-card"} ref={box} role="group" aria-label={file.name}>
      <div className="doc-head">
        <FileName name={file.name} /><span className="muted">{fileSize(file.bytes)}</span>
        <a className="link" href={file.url!} download={file.name}>내려받기</a>
      </div>
      <div className="docs-body doc-peek" style={open ? { minHeight: Peek } : { height: Peek }} onClick={onBody} onFocus={onFocus}>
        {error ? <p className="error-line" role="alert">{error} <button type="button" className="btn" onClick={() => setError(null)}>다시 받기</button></p>
          : !doc ? <p className="muted">받는 중…</p>
          : (
            <div className="doc-in" ref={inner}>
              {doc.html ? <Html className="md body" html={doc.html} /> : doc.text ? <div className="body doc-text">{doc.text}</div> : <p className="muted">빈 파일이에요.</p>}
              {doc.cut && <p className="muted">길어서 앞부분만 보여요 — 전부 보려면 내려받으세요.</p>}
            </div>
          )}
      </div>
      {(long || open) && <button type="button" className="doc-more" aria-expanded={open} onClick={toggle}>{open ? "접기" : "펼치기"}</button>}
    </div>
  );
}
