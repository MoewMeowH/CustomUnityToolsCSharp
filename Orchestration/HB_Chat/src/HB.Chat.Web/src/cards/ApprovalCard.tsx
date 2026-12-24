import { useEffect, useRef, useState, type ReactNode } from "react";
import { errorText, HttpError, post } from "../shared/api";
import type { ApprovalView } from "../api-types";
import type { Card } from "./cards";

type Choice = "allow" | "turn" | "folder" | "deny";

export function CardView({ room, card, onClose }: { room: string; card: Card; onClose: (id: string) => void }) {
  if (card.done) return <div className={card.done.ok ? "done-line" : "done-line denied"}>{card.done.text}</div>;
  const a = card.approval;
  if (a?.plan) return <PlanCard room={room} a={a} onClose={onClose} />;
  if (a && !a.mode && !a.roomOpen) return <CommandCard room={room} a={a} onClose={onClose} />;
  const title = card.question ? "지휘자의 질문" : a?.mode ? `외부 에이전트 요청 · ${a.mode.mode}` : "새 방 열기 요청";
  const expires = card.question?.expiresAt ?? a?.expiresAt ?? "";
  return (
    <Frame title={title} expires={expires} id={card.id}>
      {card.question?.questions.map((q) => <div key={q.question} className="desc">{q.question}</div>)}
      <div className="acts">
        <span className="desc">이 카드는 지금 화면에서 답합니다.</span>
        <a className="btn primary" href={`/Room/${room}`}>지금 화면에서 답하기</a>
      </div>
    </Frame>
  );
}

function Frame({ title, expires, id, children }: { title: string; expires: string; id: string; children: ReactNode }) {
  return (
    <section className="approve-card" data-card={id} aria-label={title}>
      <div className="approve-head"><span>{title}</span><Countdown until={expires} /></div>
      {children}
    </section>
  );
}

function Countdown({ until }: { until: string }) {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    const timer = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(timer);
  }, []);
  const s = Math.max(0, Math.round((Date.parse(until) - now) / 1000));
  return <span className="left">남은 시간 {Math.floor(s / 60)}:{String(s % 60).padStart(2, "0")}</span>;
}

/** 카드에 답하기. 보내는 동안과 답이 받아들여진 뒤(끝남 알림을 기다리는 동안)는 잠근다. */
function useDecide(room: string, id: string, onClose: (id: string) => void) {
  const [locked, setLocked] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const sending = useRef(false); // 같은 순간의 두 번 누르기는 다시 그리기 전이라 locked로 못 막는다
  const decide = async (choice: Choice, reason = "") => {
    if (sending.current) return;
    sending.current = true;
    setLocked(true);
    setError(null);
    try {
      await post(room, "Approve", { approval: id, choice, ...(choice === "deny" && reason.trim() ? { reason: reason.trim() } : {}) });
    } catch (e) {
      if (e instanceof HttpError && e.status === 409) {
        // 다른 화면에서 이미 답함 — 실제 결과(끝남 알림)를 잠깐 기다렸다가, 안 오면 닫기만
        setTimeout(() => onClose(id), 3000);
        return;
      }
      sending.current = false;
      setLocked(false);
      setError(errorText(e));
    }
  };
  return { locked, error, decide };
}

function DenyBox({ locked, placeholder, label, onDeny }: { locked: boolean; placeholder: string; label: string; onDeny: (reason: string) => void }) {
  const [reason, setReason] = useState("");
  return (
    <div className="deny-box">
      <input className="reason" type="text" maxLength={500} placeholder={placeholder} aria-label={placeholder} value={reason} disabled={locked}
        onChange={(e) => setReason(e.target.value)}
        onKeyDown={(e) => {
          if (e.key !== "Enter" || e.nativeEvent.isComposing) return;
          e.preventDefault();
          onDeny(reason);
        }} />
      <button type="button" className="btn danger" disabled={locked} onClick={() => onDeny(reason)}>{label}</button>
    </div>
  );
}

interface CardProps { room: string; a: ApprovalView; onClose: (id: string) => void }

function CommandCard({ room, a, onClose }: CardProps) {
  const { locked, error, decide } = useDecide(room, a.id, onClose);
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
      {error && <div className="error-line" role="alert">{error}</div>}
      <div className="acts">
        {!a.risky && !a.truncated && (
          <>
            <button type="button" className="btn primary" disabled={locked} onClick={() => void decide("allow")}>허용</button>
            {a.turnAllow && <button type="button" className="btn" disabled={locked} onClick={() => void decide("turn")}>이 턴 동안 묻지 않기</button>}
            {a.alwaysFolder && <button type="button" className="btn" disabled={locked} onClick={() => void decide("folder")}>이 폴더 늘 허용</button>}
          </>
        )}
        <DenyBox locked={locked} label="거절" placeholder="거절 이유 (선택, 지휘자에게 전해짐)" onDeny={(r) => void decide("deny", r)} />
      </div>
    </Frame>
  );
}

function PlanCard({ room, a, onClose }: CardProps) {
  const { locked, error, decide } = useDecide(room, a.id, onClose);
  return (
    <Frame id={a.id} title="계획 승인" expires={a.expiresAt}>
      <div className="plan-text" tabIndex={0}>{a.summary}</div>
      {a.truncated && <div className="warn-line">계획이 길어 끝부분이 잘려 보입니다 — 지휘자는 전체 계획대로 진행합니다.</div>}
      {a.extra && <div className="warn-line">보이지 않는 추가 입력({a.extra})은 빼고 승인합니다.</div>}
      <div className="desc">승인하면 지휘자가 지금 바로 이 계획대로 진행합니다. 명령은 따로 명령 카드로 묻습니다.</div>
      {error && <div className="error-line" role="alert">{error}</div>}
      <div className="acts">
        <button type="button" className="btn primary" disabled={locked} onClick={() => void decide("allow")}>승인하고 진행</button>
        <DenyBox locked={locked} label="고쳐 달라고 거절" placeholder="고칠 점 (지휘자가 계획을 고쳐 다시 묻습니다)" onDeny={(r) => void decide("deny", r)} />
      </div>
    </Frame>
  );
}
