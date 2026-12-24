import type { MouseEvent } from "react";

/** 데스크톱 미니 창 (?view=mini) — 방 하나의 대화와 입력칸만. 주소에서 빠지면 데스크톱이 화면을 다시 연다. */
export const mini = new URLSearchParams(location.search).get("view") === "mini";

export const roomPage = (id: string) => `/v2/room/${encodeURIComponent(id)}${mini ? "?view=mini" : ""}`;

/** /v2 안에서 옮겨 간다 (다시 불러오지 않고). */
export type Go = (url: string) => void;

/** 링크를 그냥 눌렀을 때만 안에서 옮긴다 — 새 탭 · 새 창으로 열기는 브라우저 그대로. */
export const inApp = (go: Go) => (e: MouseEvent<HTMLAnchorElement>) => {
  if (e.button !== 0 || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
  e.preventDefault();
  go(e.currentTarget.getAttribute("href")!);
};
