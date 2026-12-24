import type { ModeValue } from "../cards/ModeRows";

export interface Quote { who: string; when: string; text: string }
export interface Attached { name: string; path: string; url: string; image: boolean }
/** + 요청 창에서 정한 외부 요청. fields는 서버에 보낼 칸. */
export interface ModeRequest { mode: string; value: ModeValue; fields: Record<string, string>; label: string }

/** 입력칸에 쓰던 것. 탭마다 따로 남긴다 (sessionStorage) — 방을 옮기거나 새로고침해도 돌아온다. */
export interface Draft { text: string; quote: Quote | null; attached: Attached[]; request: ModeRequest | null }

const none: Draft = { text: "", quote: null, attached: [], request: null };
const key = (room: string) => `hbchat.draft.${room}`;

export function readDraft(room: string): Draft {
  try { return { ...none, ...(JSON.parse(sessionStorage.getItem(key(room)) ?? "{}") as Partial<Draft>) }; } catch { return none; }
}

export function writeDraft(room: string, d: Draft) {
  try {
    if (d.text || d.quote || d.attached.length || d.request) sessionStorage.setItem(key(room), JSON.stringify(d));
    else sessionStorage.removeItem(key(room));
  } catch { /* 저장 공간이 찼어도 입력은 그대로 */ }
}

export const quoteBlock = (q: Quote) => `> ${q.who}${q.when ? ` (${q.when})` : ""}:\n${q.text.split("\n").map((l) => `> ${l}`).join("\n")}`;
