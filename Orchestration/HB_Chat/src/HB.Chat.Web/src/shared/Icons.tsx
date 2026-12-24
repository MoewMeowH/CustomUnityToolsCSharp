/** 24×24 선 그림. more만 칠한 점이다 — 선 굵기만 한 점은 16px에서 안 보인다. */
const paths = {
  plus: "M12 5v14M5 12h14",
  x: "M6 6l12 12M18 6L6 18",
  check: "M5 12l5 5 9-10",
  alert: "M12 4L3 19h18zM12 10v4M12 17h.01",
  chevronRight: "M9 6l6 6-6 6",
  chevronDown: "M6 9l6 6 6-6",
  more: "M5 10.4a1.6 1.6 0 1 0 0 3.2a1.6 1.6 0 0 0 0-3.2zM12 10.4a1.6 1.6 0 1 0 0 3.2a1.6 1.6 0 0 0 0-3.2zM19 10.4a1.6 1.6 0 1 0 0 3.2a1.6 1.6 0 0 0 0-3.2z",
  trash: "M4 7h16M9 7V4h6v3M6 7l1 13h10l1-13M10 11v6M14 11v6",
  settings: "M4 6h9M17 6h3M15 4v4M4 12h3M11 12h9M9 10v4M4 18h11M19 18h1M17 16v4",
  external: "M14 4h6v6M20 4l-9 9M18 14v5H5V6h5",
  sidebar: "M4 5h16v14H4zM9 5v14",
  panel: "M4 5h16v14H4zM15 5v14",
  house: "M4 11l8-7 8 7M6 9.5V20h12V9.5M10 20v-6h4v6",
  subs: "M4 4h7v7H4zM13 4h7v7h-7zM4 13h7v7H4zM13 13h7v7h-7z",
  steps: "M9 6h11M9 12h11M9 18h11M4 6l1.5 1.5L7 5M4 12l1.5 1.5L7 11M4 18h.01",
  changes: "M12 4v9M7.5 8.5h9M7.5 18.5h9",
  docs: "M6 4h8l4 4v12H6zM14 4v4h4M9 12h6M9 16h4",
  runs: "M5 9h14v10H5zM12 9V5M9.5 4.5h5M2.5 13v3M21.5 13v3M9.5 13v2M14.5 13v2",
  files: "M20 11l-8 8a5 5 0 0 1-7-7l9-9a3 3 0 0 1 4 4l-9 9a1 1 0 0 1-1.5-1.5L15 7",
  term: "M4 5h16v14H4zM8 10l3 2.5L8 15M13 15h4",
  browser: "M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18zM3.6 9h16.8M3.6 15h16.8M12 3a13 13 0 0 0 0 18M12 3a13 13 0 0 1 0 18",
  mcp: "M9 3v5M15 3v5M6 8h12v3a6 6 0 0 1-12 0zM12 17v4",
  send: "M12 19V5M6 11l6-6 6 6",
  stop: "M7 7h10v10H7z",
  bolt: "M13 3L5 14h6l-1 7 8-11h-6z",
  info: "M12 3a9 9 0 1 0 0 18 9 9 0 0 0 0-18zM12 11v5M12 8h.01",
} as const;

/** 꾸밈 그림. 뜻은 옆 글이나 단추의 aria-label이 말한다. */
export const Icon = ({ name, size = 16 }: { name: keyof typeof paths; size?: number }) => (
  <svg className="ico" width={size} height={size} viewBox="0 0 24 24" fill={name === "more" ? "currentColor" : "none"} stroke={name === "more" ? "none" : "currentColor"}
    strokeWidth={1.75} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" focusable="false"><path d={paths[name]} /></svg>
);
