import { useEffect, useRef, type RefObject } from "react";
import type { FileRefJson, FileRefsJson } from "../api-types";
import { post } from "../shared/api";

export interface FileAt { path: string; line: number | null }

const Batch = 300; // 서버가 한 번에 받는 수 (WorkspaceFiles.MaxRefs)
const Looks = /^[^\r\n<>"|*?]{0,380}\.[A-Za-z0-9_]{1,12}(?:(?::|#L)\d[\d:\-–L]*)?$/; // 확장자가 있는 이름, 뒤에 :줄

/** 글 속 링크가 가리키는 경로. "F:\…"나 "a.cs:12"처럼 서버가 막은 주소(#)는 링크 글자로 본다. 웹 주소 · 제목 링크면 null. */
function linkPath(a: Element): string | null {
  const href = a.getAttribute("href") ?? "";
  if (href === "#") return a.textContent;
  if (/^([a-z][a-z0-9+.-]*:|#|\/)/i.test(href)) return null;
  try { return decodeURIComponent(href); } catch { return href; }
}

/** 저장된 말풍선 본문의 인라인 코드 · 링크 가운데 작업 폴더에 있는 파일에 표시를 단다 (data-file · data-file-line). when이 바뀌면 새 말풍선만 본다. */
export function useFileRefs(room: string, box: RefObject<HTMLElement | null>, when: readonly unknown[]) {
  const seen = useRef(new WeakSet<Element>());
  const known = useRef(new Map<string, FileRefJson>()); // 있는 것만 — 없던 파일은 나중에 생길 수 있다
  useEffect(() => {
    const wait = new Map<string, Element[]>();
    for (const el of box.current!.querySelectorAll(".msg .body:not(.stream, .live-text, .docs-body *) :not(pre, a) > code, .msg .body:not(.stream, .live-text, .docs-body *) a[href]:not([data-open], .attach)")) {
      if (seen.current.has(el)) continue;
      seen.current.add(el);
      const ref = (el.matches("a") ? linkPath(el) : el.textContent)?.trim();
      if (!ref || !Looks.test(ref)) continue;
      const hit = known.current.get(ref);
      if (hit) mark(el, hit);
      else wait.set(ref, [...(wait.get(ref) ?? []), el]);
    }
    const refs = [...wait.keys()];
    for (let i = 0; i < refs.length; i += Batch) {
      const part = refs.slice(i, i + Batch);
      post(room, "FileRefs", { refs: part }).then((r) => r.json() as Promise<FileRefsJson>).then(({ files }) => {
        for (const f of files) {
          known.current.set(f.ref, f);
          wait.get(f.ref)?.forEach((el) => mark(el, f));
        }
      }, () => part.forEach((ref) => wait.get(ref)!.forEach((el) => seen.current.delete(el)))); // 못 물었으면 다음 말 때 다시
    }
  }, when); // eslint-disable-line react-hooks/exhaustive-deps
}

function mark(el: Element, f: FileRefJson) {
  if (!(el instanceof HTMLElement)) return;
  el.classList.add("file-ref");
  el.dataset.file = f.path;
  if (f.line != null) el.dataset.fileLine = String(f.line);
  el.title = `${f.path}${f.line != null ? ` · ${f.line}줄` : ""} — 곁칸에서 보기`;
  el.tabIndex = 0;
  el.setAttribute("role", "link");
}

/** 누른 자리가 파일 표시면 그 파일. */
export function fileAt(at: Element): FileAt | null {
  const el = at.closest<HTMLElement>(".file-ref");
  return el ? { path: el.dataset.file!, line: el.dataset.fileLine ? Number(el.dataset.fileLine) : null } : null;
}
