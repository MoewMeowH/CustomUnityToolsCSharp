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

/** 답을 기다리는 카드가 화면 밖에 있을 때 대화 아래에 붙어 있는 띠. 화면 읽기에는 카드가 올 때마다 알린다. */
export function WaitBar({ waiting, onShow }: { waiting: Card[]; onShow: () => void }) {
  const first = waiting[0];
  const last = waiting.at(-1);
  const [seen, setSeen] = useState(true);
  useEffect(() => {
    const card = first && document.querySelector(`[data-card="${first.id}"]`);
    if (!card) return;
    const watch = new IntersectionObserver((entries) => setSeen(entries.at(-1)!.isIntersecting));
    watch.observe(card);
    return () => watch.disconnect();
  }, [first?.id]);
  return (
    <>
      <div className="sr-only" role="alert">{last && cardTitle(last)}</div>
      {first && !seen && (
        <button type="button" className="wait-bar" onClick={onShow}>
          <span>{cardTitle(first)}</span><b>{waiting.length > 1 ? `${waiting.length}개 보기` : "보기"}</b>
        </button>
      )}
    </>
  );
}
