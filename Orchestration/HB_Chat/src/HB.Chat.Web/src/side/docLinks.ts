import type { MouseEvent } from "react";
import { copyCode } from "../shared/copyCode";

/** 앱 화면이 다른 곳으로 넘어가지 않게 문서 본문의 링크는 모두 여기서 처리한다: 바깥 주소는 새 창, #은 본문 안, 상대 .md는 같은 칸, 그 밖은 막음. */
export function followDocLink(e: MouseEvent, path: string, onOpen: (path: string) => void) {
  if (copyCode(e.target as Element)) return;
  const link = (e.target as Element).closest("a");
  const href = link?.getAttribute("href");
  if (href == null) return;
  e.preventDefault();
  if (/^(https?|mailto):/i.test(href)) window.open(href, "_blank", "noopener");
  else if (href.startsWith("#")) goHeading(link!, href);
  else {
    const target = docTarget(path, href);
    if (target) onOpen(target);
  }
}

/** 같은 본문 안의 제목으로 (#제목). 한글 제목은 href에 퍼센트 글자로 온다. */
export function goHeading(link: Element, href: string) {
  const id = decode(href.slice(1));
  if (id) link.closest(".body")?.querySelector(`#${CSS.escape(id)}`)?.scrollIntoView({ block: "start" }); // #만 있는 것은 서버가 막은 링크다
}

function decode(text: string): string {
  try { return decodeURIComponent(text); } catch { return text; }
}

/** 본문 속 상대 .md 링크가 가리키는 문서 (작업 폴더 기준 경로). 다른 링크면 null. */
function docTarget(base: string, href: string): string | null {
  const path = href.split(/[?#]/)[0]!;
  if (/^[a-z][a-z0-9+.-]*:/i.test(href) || !/\.md$/i.test(path)) return null;
  try {
    // 폴더 이름의 # · ? · %가 주소 기호로 읽히지 않게
    return decode(new URL(path, `http://docs/${base.split("/").map(encodeURIComponent).join("/")}`).pathname.slice(1));
  } catch { return null; }
}
