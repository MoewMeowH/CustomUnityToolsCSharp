import { useEffect, useState } from "react";
import type { Card } from "./cards";

export function cardTitle(c: Card): string {
  const a = c.approval;
  if (!a) return `질문: ${c.question?.questions[0]?.question ?? ""}`;
  if (a.plan) return "계획 승인";
  if (a.mode) return `외부 에이전트 요청 · ${a.mode.mode}`;
  if (a.roomOpen) return "새 방 열기 요청";
  return `승인 요청 · ${a.tool}: ${a.summary.slice(0, 80)}`;
}

/** 답을 기다리는 카드 중 지금 화면 밖에 있는 것. */
export function useOffscreen(waiting: Card[]): Card[] {
  const [hidden, setHidden] = useState<ReadonlySet<string>>(new Set());
  const ids = waiting.map((c) => c.id).join();
  useEffect(() => {
    const watch = new IntersectionObserver((entries) => setHidden((old) => {
      const next = new Set(old);
      for (const e of entries) {
        const id = (e.target as HTMLElement).dataset.card!;
        if (e.isIntersecting) next.delete(id); else next.add(id);
      }
      return next;
    }));
    for (const id of ids ? ids.split(",") : []) {
      const card = document.querySelector(`[data-card="${id}"]`);
      if (card) watch.observe(card);
    }
    return () => watch.disconnect();
  }, [ids]);
  return waiting.filter((c) => hidden.has(c.id));
}

/** 답을 기다리는 카드가 화면 밖에 있을 때 대화 아래에 붙어 있는 띠. 화면 읽기에는 카드가 새로 올 때만 알린다. */
export function WaitBar({ waiting, offscreen, onShow }: { waiting: Card[]; offscreen: Card[]; onShow: () => void }) {
  const [told, setTold] = useState<{ ids: string[]; text: string }>({ ids: [], text: "" });
  const fresh = waiting.filter((c) => !told.ids.includes(c.id));
  if (fresh.length > 0) setTold({ ids: [...told.ids, ...fresh.map((c) => c.id)], text: fresh.map(cardTitle).join(", ") });
  const first = offscreen[0];
  return (
    <>
      {/* key: 제목이 같은 카드가 또 와도 새 알림이 되게 */}
      <div className="sr-only" role="alert">{waiting.length > 0 && <span key={told.ids.length}>{told.text}</span>}</div>
      {first && (
        <button type="button" className="wait-bar" onClick={onShow}>
          <span>{cardTitle(first)}</span><b>{offscreen.length > 1 ? `${offscreen.length}개 보기` : "보기"}</b>
        </button>
      )}
    </>
  );
}
