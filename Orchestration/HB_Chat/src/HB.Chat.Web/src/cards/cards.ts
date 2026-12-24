import type { ApprovalView, LiveEvent, QuestionView } from "../api-types";

/** 서버가 보내는 허용 결과 글 (RoomCards.cs Decide). */
const allowed = ["허용", "항상 허용", "이 턴 허용", "허용 + 폴더 늘 허용"];

/** 화면의 카드 하나. done이 있으면 끝난 한 줄, stale이면 다시 붙은 뒤 서버가 아직 다시 보내지 않은 것. */
export interface Card {
  id: string;
  approval?: ApprovalView;
  question?: QuestionView;
  stale?: boolean;
  done?: Done;
}

/** 끝난 한 줄. answers는 답한 질문의 답 (질문 글 → 답). */
interface Done { text: string; ok: boolean; answers?: Record<string, string> }

export type CardAction = { type: "event"; ev: LiveEvent } | { type: "close"; id: string } | { type: "drop-stale" };

export function cardReducer(cards: Card[], action: CardAction): Card[] {
  switch (action.type) {
    case "close": // 이미 끝난 카드에 답했고 끝남 알림도 오지 않았다
      return finish(cards, action.id, null);
    case "drop-stale":
      return cards.some((c) => c.stale) ? cards.filter((c) => !c.stale) : cards;
    case "event":
      return onEvent(cards, action.ev);
  }
}

function onEvent(cards: Card[], ev: LiveEvent): Card[] {
  switch (ev.kind) {
    case "snapshot": // 붙을 때마다 온다. 기다리는 카드는 바로 뒤에 다시 오므로, 쓰던 거절 이유가 날아가지 않게 지우지 않고 표시만
      return cards.filter((c) => !c.done).map((c) => ({ ...c, stale: true }));
    case "start": // 끝난 줄은 다음 턴에 치운다 — 이 화면에는 대화 기록이 없어 턴 끝에 바로 지우면 결과를 볼 틈이 없다
      return cards.some((c) => c.done) ? cards.filter((c) => !c.done) : cards;
    case "approval":
      return ev.approval ? upsert(cards, { id: ev.approval.id, approval: ev.approval }) : cards;
    case "question":
      return ev.question ? upsert(cards, { id: ev.question.id, question: ev.question }) : cards;
    case "approval-done":
      return ev.approval ? finish(cards, ev.approval.id, ev.text ?? null) : cards;
    case "question-done":
      return ev.question ? finish(cards, ev.question.id, ev.ok ? "답함" : (ev.text ?? null), ev.answers) : cards;
    default:
      return cards;
  }
}

const upsert = (cards: Card[], card: Card) =>
  cards.some((c) => c.id === card.id) ? cards.map((c) => (c.id === card.id ? card : c)) : [...cards, card];

function finish(cards: Card[], id: string, label: string | null, answers?: Record<string, string> | null): Card[] {
  return cards.map((c) => (c.id === id && !c.done ? { ...c, stale: false, done: { ...doneLine(c, label), ...(answers && { answers }) } } : c));
}

function doneLine(card: Card, label: string | null): Done {
  const a = card.approval;
  if (!a) return { text: `질문 ${label ?? "끝남"}`, ok: label === "답함" };
  if (a.plan) return label === "허용" ? { text: "계획 승인 — 진행합니다", ok: true } : { text: `계획 ${label ?? "끝남"}`, ok: false };
  const ok = allowed.includes(label ?? "") || (!!(a.mode || a.roomOpen) && !!label?.startsWith("허용"));
  const what = a.mode ? `외부 에이전트 ${a.mode.mode}` : a.roomOpen ? "새 방 열기" : `${a.tool}: ${a.summary.slice(0, 120)}`;
  return { text: `승인 ${label ?? "끝남"} — ${what}`, ok };
}
