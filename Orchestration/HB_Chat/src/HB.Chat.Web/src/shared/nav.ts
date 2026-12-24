import type { MouseEvent } from "react";

/** /v2 안에서 옮겨 간다 (다시 불러오지 않고). */
export type Go = (url: string) => void;

/** 링크를 그냥 눌렀을 때만 안에서 옮긴다 — 새 탭 · 새 창으로 열기는 브라우저 그대로. */
export const inApp = (go: Go) => (e: MouseEvent<HTMLAnchorElement>) => {
  if (e.button !== 0 || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return;
  e.preventDefault();
  go(e.currentTarget.getAttribute("href")!);
};
