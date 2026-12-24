import { useEffect } from "react";
import type { ApprovalView } from "../api-types";
import type { Card } from "./cards";
import { forgetDraft } from "./drafts";
import { DenyBox, ErrorLine, Frame, useAnswer } from "./Frame";
import { ModeCardView } from "./ModeCard";
import { QuestionCard } from "./QuestionCard";
import { RoomOpenCardView } from "./RoomOpenCard";

export function CardView({ room, card, onClose }: { room: string; card: Card; onClose: (id: string) => void }) {
  if (card.done) return <DoneCard card={card} />;
  if (card.question) return <QuestionCard room={room} q={card.question} onClose={onClose} />;
  const a = card.approval;
  if (!a) return null;
  if (a.plan) return <PlanCard room={room} a={a} onClose={onClose} />;
  if (a.mode) return <ModeCardView room={room} id={a.id} expires={a.expiresAt} m={a.mode} onClose={onClose} />;
  if (a.roomOpen) return <RoomOpenCardView room={room} id={a.id} expires={a.expiresAt} r={a.roomOpen} onClose={onClose} />;
  return <CommandCard room={room} a={a} onClose={onClose} />;
}

function DoneCard({ card }: { card: Card }) {
  const { ok, text, answers } = card.done!;
  useEffect(() => forgetDraft(card.id), [card.id]);
  return (
    <div className={ok ? "done-line" : "done-line denied"}>
      {text}
      {answers && card.question?.questions.map((q) => (
        <div key={q.question} className="answer"><span className="muted">{q.question}</span> <b>{answers[q.question]}</b></div>
      ))}
    </div>
  );
}

interface CardProps { room: string; a: ApprovalView; onClose: (id: string) => void }

function CommandCard({ room, a, onClose }: CardProps) {
  const { locked, error, allow, deny } = useAnswer(room, a.id, onClose);
  // 터미널 · 브라우저 카드의 설명은 앱이 쓴 안내다 — 지휘자 설명으로 보이지 않게
  const fromApp = a.tool === "터미널" || a.tool === "브라우저";
  return (
    <Frame id={a.id} title={`승인 요청 · ${a.tool}${a.fromAgent ? " · 서브에이전트" : ""}`} expires={a.expiresAt}>
      <div className="approve-cmd" tabIndex={0}>{a.summary}</div>
      {a.description && <div className="desc">{fromApp ? "" : "Claude 설명: "}{a.description}</div>}
      {a.outsideWrite && <div className="warn-line">작업 폴더 밖 파일 쓰기입니다 — 허용하면 위 경로의 파일이 만들어지거나 바뀝니다.</div>}
      {a.alwaysFolder && <div className="desc">'이 폴더 늘 허용' 대상: {a.alwaysFolder} (하위 폴더 포함 · 모든 앱 단계 방 · 설정 화면에서 뺌)</div>}
      {a.extra && <div className="approve-cmd" tabIndex={0}>{a.outsideWrite ? "쓸 내용: " : "추가 입력: "}{a.extra}</div>}
      {!!a.backgroundMinutes && (
        <div className="warn-line">백그라운드: 답이 끝난 뒤에도 최대 {a.backgroundMinutes}분 계속 돕니다 — 지금 화면의 대화 아래 '지금 끝내기'로 먼저 정리할 수 있습니다.</div>
      )}
      {a.risky ? <div className="warn-line">위험한 입력(dangerously · bypass)이 있어 거절만 할 수 있습니다.</div>
        : a.truncated && <div className="warn-line">명령이나 입력이 너무 길어 끝까지 보이지 않습니다 — 거절만 할 수 있습니다.</div>}
      <ErrorLine text={error} />
      <div className="acts">
        {!a.risky && !a.truncated && (
          <>
            <button type="button" className="btn primary" disabled={locked} onClick={() => allow()}>허용</button>
            {a.turnAllow && <button type="button" className="btn" disabled={locked} onClick={() => allow("turn")}>이 턴 동안 묻지 않기</button>}
            {a.alwaysFolder && <button type="button" className="btn" disabled={locked} onClick={() => allow("folder")}>이 폴더 늘 허용</button>}
          </>
        )}
        <DenyBox id={a.id} locked={locked} onDeny={deny} />
      </div>
    </Frame>
  );
}

function PlanCard({ room, a, onClose }: CardProps) {
  const { locked, error, allow, deny } = useAnswer(room, a.id, onClose);
  return (
    <Frame id={a.id} title="계획 승인" expires={a.expiresAt}>
      <div className="plan-text" tabIndex={0}>{a.summary}</div>
      {a.truncated && <div className="warn-line">계획이 길어 끝부분이 잘려 보입니다 — 지휘자는 전체 계획대로 진행합니다.</div>}
      {a.extra && <div className="warn-line">보이지 않는 추가 입력({a.extra})은 빼고 승인합니다.</div>}
      <div className="desc">승인하면 지휘자가 지금 바로 이 계획대로 진행합니다. 명령은 따로 명령 카드로 묻습니다.</div>
      <ErrorLine text={error} />
      <div className="acts">
        <button type="button" className="btn primary" disabled={locked} onClick={() => allow()}>승인하고 진행</button>
        <DenyBox id={a.id} locked={locked} label="고쳐 달라고 거절" placeholder="고칠 점 (지휘자가 계획을 고쳐 다시 묻습니다)" onDeny={deny} />
      </div>
    </Frame>
  );
}
