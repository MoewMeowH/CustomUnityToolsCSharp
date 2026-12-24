import { useId } from "react";
import type { QuestionItem, QuestionView } from "../api-types";
import { useDraft } from "./drafts";
import { ErrorLine, Frame, useAnswer } from "./Frame";

/** 질문 하나의 답: 고른 선택지 + 직접 쓴 글. 하나 고르기에서는 둘 중 하나만 남는다 — 보이는 선택과 다른 답이 가지 않게. */
interface Pick { labels: string[]; other: string }

function answerOf(q: QuestionItem, p: Pick): string {
  const labels = q.options.map((o) => o.label).filter((l) => p.labels.includes(l));
  const typed = p.other.trim();
  return q.multiSelect ? [...labels, ...(typed ? [typed] : [])].join(", ") : typed || labels[0] || "";
}

export function QuestionCard({ room, q, onClose }: { room: string; q: QuestionView; onClose: (id: string) => void }) {
  const { locked, error, setError, send } = useAnswer(room, q.id, onClose);
  const [picks, setPicks] = useDraft<Pick[]>(q.id, "picks", () => q.questions.map(() => ({ labels: [], other: "" })));
  const change = (i: number, pick: Pick) => { setError(null); setPicks(picks.map((p, n) => (n === i ? pick : p))); };
  const answer = () => {
    const answers = q.questions.map((item, i) => [item.question, answerOf(item, picks[i]!)] as const);
    if (answers.some(([, a]) => !a)) { setError("모든 질문에 답을 고르거나 써 주세요."); return; }
    void send("Answer", { question: q.id, answers: JSON.stringify(Object.fromEntries(answers)) });
  };
  return (
    <Frame id={q.id} title="지휘자의 질문" expires={q.expiresAt}>
      {q.questions.map((item, i) => <Question key={item.question} q={item} pick={picks[i]!} locked={locked} onChange={(p) => change(i, p)} />)}
      <ErrorLine text={error} />
      <div className="acts">
        <button type="button" className="btn primary" disabled={locked} onClick={answer}>답하기</button>
        <button type="button" className="btn" disabled={locked} onClick={() => void send("Answer", { question: q.id, skip: "true" })}>답하지 않기</button>
      </div>
    </Frame>
  );
}

function Question({ q, pick, locked, onChange }: { q: QuestionItem; pick: Pick; locked: boolean; onChange: (p: Pick) => void }) {
  const name = useId();
  const toggle = (label: string, on: boolean) =>
    onChange(q.multiSelect ? { ...pick, labels: on ? [...pick.labels, label] : pick.labels.filter((l) => l !== label) } : { labels: [label], other: "" });
  const type = (other: string) => onChange({ labels: !q.multiSelect && other.trim() ? [] : pick.labels, other });
  const hint = q.options.length ? "기타 (직접 쓰기)" : "답 쓰기";
  return (
    <fieldset className="question" disabled={locked}>
      <legend>{q.header && <span className="badge">{q.header}</span>} {q.question}{q.multiSelect && <span className="muted"> (여러 개)</span>}</legend>
      {q.options.map((o) => (
        <label key={o.label} className="opt">
          <input type={q.multiSelect ? "checkbox" : "radio"} name={name} checked={pick.labels.includes(o.label)} onChange={(e) => toggle(o.label, e.target.checked)} />
          <span><b>{o.label}</b>{o.description && <span className="desc"> {o.description}</span>}</span>
        </label>
      ))}
      <input className="field other" type="text" maxLength={1000} placeholder={hint} aria-label={`${q.question} — ${hint}`} value={pick.other} onChange={(e) => type(e.target.value)} />
    </fieldset>
  );
}
