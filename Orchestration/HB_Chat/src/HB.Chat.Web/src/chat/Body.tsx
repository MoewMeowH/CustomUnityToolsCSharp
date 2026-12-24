import { memo, useLayoutEffect, useRef } from "react";

declare global { interface Window { HBChat?: { decorate?: (box: HTMLElement) => void } } }

/** 위젯 · 차트 · 슬라이드 · 도표 · 복사 단추를 그리는 스크립트 (지금 화면과 같은 파일). 처음 쓸 때 한 번 받는다. */
let embeds: Promise<void> | null = null;
function loadEmbeds(): Promise<void> {
  const load = (src: string) => new Promise<void>((done, fail) => {
    const s = document.createElement("script");
    s.src = src;
    s.onload = () => done();
    s.onerror = () => fail(new Error(src));
    document.head.append(s);
  });
  embeds ??= load("/chat.util.js").then(() => load("/chat.embeds.js"));
  embeds.catch(() => { embeds = null; }); // 받지 못했으면 다음 말풍선 때 다시 — 그동안은 코드로 보인다
  return embeds;
}

/** 서버가 SafeMarkdown으로 그린 HTML. 넣은 뒤 한 번만 꾸민다 — 글이 같으면 다시 그리지 않아 돌던 위젯이 살아 있다. */
export const Html = memo(function Html({ html, className }: { html: string; className: string }) {
  const box = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    const at = box.current!;
    if (!at.querySelector("pre")) return; // 꾸밀 것은 모두 코드 블록이다
    const scope = at.closest<HTMLElement>(".msg, .docs-body");
    if (scope) delete scope.dataset.sheets; // 바로 그린 개수 — 글이 바뀌면 새로 센다
    if (window.HBChat?.decorate) { window.HBChat.decorate(at); return; }
    let gone = false;
    loadEmbeds().then(() => { if (!gone) window.HBChat?.decorate?.(at); }, () => { /* 코드로 보인다 */ });
    return () => { gone = true; };
  }, [html]);
  return <div ref={box} className={className} dangerouslySetInnerHTML={{ __html: html }} />;
});
