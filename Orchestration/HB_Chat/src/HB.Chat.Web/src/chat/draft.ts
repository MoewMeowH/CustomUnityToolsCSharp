import { useSyncExternalStore } from "react";
import type { ModeValue } from "../cards/ModeRows";
import { splitAttached } from "./live";

export interface Quote { who: string; when: string; text: string }
export interface Attached { name: string; path: string; url: string; image: boolean }
/** + 요청 창에서 정한 외부 요청. fields는 서버에 보낼 칸. */
export interface ModeRequest { mode: string; value: ModeValue; fields: Record<string, string>; label: string }

/**
 * 입력칸에 쓰던 것. 탭마다 따로 남긴다 (sessionStorage) — 방을 옮기거나 새로고침해도 돌아온다.
 * offered는 앱이 넣은 말이 어느 되돌리기 것인지 — 무엇이든 손대면 사라진다.
 */
export interface Draft { text: string; quote: Quote | null; attached: Attached[]; request: ModeRequest | null; offered?: string }

const none: Draft = { text: "", quote: null, attached: [], request: null };
const key = (room: string) => `hbchat.draft.${room}`;

function readDraft(room: string): Draft {
  try { return { ...none, ...(JSON.parse(sessionStorage.getItem(key(room)) ?? "{}") as Partial<Draft>) }; } catch { return none; }
}

function writeDraft(room: string, d: Draft) {
  try {
    if (d.text || d.quote || d.attached.length || d.request) sessionStorage.setItem(key(room), JSON.stringify(d));
    else sessionStorage.removeItem(key(room));
  } catch { /* 저장 공간이 찼어도 입력은 그대로 */ }
}

/** 방 하나의 입력칸. 화면을 옮겨도 남아 있어, 올리던 첨부가 다른 방을 보는 사이 끝나도 제 방에 붙는다. */
interface Box { draft: Draft; uploading: number; sent: { key: string; draft: Draft }[] }

const MaxSent = 20;
const boxes = new Map<string, Box>();
const watchers = new Set<() => void>();
const subscribe = (f: () => void) => { watchers.add(f); return () => { watchers.delete(f); }; };

export function boxOf(room: string): Box {
  let box = boxes.get(room);
  if (!box) boxes.set(room, box = { draft: readDraft(room), uploading: 0, sent: [] });
  return box;
}
function put(room: string, part: Partial<Box>) {
  boxes.set(room, { ...boxOf(room), ...part });
  watchers.forEach((f) => f());
}
export const useBox = (room: string) => useSyncExternalStore(subscribe, () => boxOf(room));

export function changeDraft(room: string, f: (d: Draft) => Partial<Draft>) {
  const { draft } = boxOf(room);
  const next = { ...draft, offered: undefined, ...f(draft) };
  writeDraft(room, next);
  put(room, { draft: next });
}
export const countUpload = (room: string, by: 1 | -1) => put(room, { uploading: boxOf(room).uploading + by });

const sentKey = (text: string) => { const { body, files } = splitAttached(text); return [body.trim(), ...files].join("\n"); };
export const rememberSent = (room: string, text: string, draft: Draft) => put(room, { sent: [...boxOf(room).sent, { key: sentKey(text), draft }].slice(-MaxSent) });

/** 실행 전에 막혀 돌아온 말을 첨부 · 인용 · 외부 요청까지 되살린다. 이 탭이 보낸 것이고 (다른 탭까지 채우면 두 번 보낼 수 있다) 입력칸이 비었을 때만. 되살렸으면 true. */
export function giveBack(room: string, prompt: string): boolean {
  const { sent, draft } = boxOf(room);
  const key = sentKey(prompt);
  const mine = sent.find((s) => s.key === key || (s.draft.request && key.startsWith("[외부 요청]") && key.endsWith(s.key))); // 서버가 요청 줄을 앞에 붙인다
  if (!mine) return false;
  put(room, { sent: sent.filter((s) => s !== mine) });
  if (filled(draft)) return false;
  changeDraft(room, () => mine.draft);
  return true;
}
const filled = (d: Draft) => !!d.text || !!d.quote || d.attached.length > 0 || !!d.request;

/** 되돌린 내 말을 입력칸에 — 쓰던 것이 있으면 두고 건드리지 않는다. */
export function offerDraft(room: string, text: string, step: string) {
  if (!filled(boxOf(room).draft)) changeDraft(room, () => ({ text, offered: step }));
}

/** 그 되돌리기를 되살렸으면 그때 넣은 말을 비운다 — 손댔거나 다른 되돌리기의 말이면 둔다. */
export function clearOffered(room: string, step: string) {
  if (boxOf(room).draft.offered === step) changeDraft(room, () => none);
}

export const quoteBlock = (q: Quote) => `> ${q.who}${q.when ? ` (${q.when})` : ""}:\n${q.text.split("\n").map((l) => `> ${l}`).join("\n")}`;
