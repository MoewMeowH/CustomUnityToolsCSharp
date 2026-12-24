import { useState } from "react";

/** 카드에 쓰던 값. 방을 옮기면 화면이 새로 만들어지므로 화면 밖에 둔다 (카드 id마다). */
const drafts = new Map<string, Map<string, unknown>>();

export function useDraft<T>(card: string, part: string, first: () => T): [T, (value: T) => void] {
  const [value, setValue] = useState<T>(() => {
    const saved = drafts.get(card);
    return saved?.has(part) ? (saved.get(part) as T) : first();
  });
  const set = (next: T) => {
    if (!drafts.has(card)) drafts.set(card, new Map());
    drafts.get(card)!.set(part, next);
    setValue(next);
  };
  return [value, set];
}

export const forgetDraft = (card: string) => { drafts.delete(card); };
