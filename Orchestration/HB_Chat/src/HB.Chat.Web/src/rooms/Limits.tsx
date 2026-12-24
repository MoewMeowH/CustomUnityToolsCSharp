import type { LimitsJson, LimitWindowJson } from "../api-types";
import { shortTime } from "../shared/format";
import { Icon } from "../shared/Icons";
import { useStoredSet } from "../shared/stored";

const tone = (level?: string | null) => (level === "err" ? "err" : level === "warn" ? "warn-text" : undefined);

/** 한도 문턱 알림 띠. 닫은 알림은 이 브라우저가 기억한다. */
export function LimitAlerts({ alerts }: { alerts: LimitsJson["alerts"] }) {
  const [closed, setClosed] = useStoredSet("hbchat.limitAlertsClosed");
  // 서버 목록에 없는 옛 ID는 이때 버린다
  const close = (id: string) => setClosed((now) => new Set([...now, id].filter((c) => alerts.some((a) => a.id === c))));
  return alerts.filter((a) => !closed.has(a.id)).map((a) => (
    <div key={a.id} className={`side-banner ${a.level === "err" ? "err" : "warn"}`} role="status" data-alert={a.id}>
      <span><b>{a.title}</b> — {a.text}</span>
      <button type="button" className="link" title="닫기 (이 브라우저에 기억)" aria-label={`${a.title} 알림 닫기`} onClick={() => close(a.id)}><Icon name="x" size={12} /></button>
    </div>
  ));
}

/** 구독 한도: 접힌 줄에는 요약, 펴면 창마다 막대 · 초기화 시각. */
export function Limits({ limits }: { limits: LimitsJson | null }) {
  if (!limits) return null;
  return (
    <details className="limits">
      <summary title="구독 사용량 한도 — 누르면 자세히">
        {limits.sources.map((s) => (
          <span key={s.name} className={s.stale ? "limit-sum stale" : "limit-sum"}>
            <b>{s.name}</b> {s.missing ? <span className="muted">—</span> : s.summary.length === 0 ? "0%" : s.summary.map((w) => <span key={w.label} className={tone(w.level)}>{w.label} {w.text} </span>)}
          </span>
        ))}
      </summary>
      <div className="limit-body">
        {limits.sources.map((s) => (
          <section key={s.name}>
            <p><b>{s.name}</b>{s.plan && <span className="muted"> · {s.plan}</span>}{s.usingOverage && <span className="warn-text"> · 초과 사용 중</span>}</p>
            {s.missing ? <p className="muted">{s.missing}</p> : s.windows.map((w) => <Window key={w.label} w={w} />)}
            {s.resetCredits != null && <p className="muted">한도 초기화 크레딧 {s.resetCredits}개</p>}
            {s.at && <p className="muted">받은 시각 {shortTime(s.at)}{s.stale && " (지난 값)"}{s.from && ` · ${s.from}`}</p>}
          </section>
        ))}
        <p className="muted">Claude는 HB_Chat에서 Claude를 돌릴 때마다, Codex는 5분마다 계정에서, AGY는 agy를 띄워 둔 동안 갱신됩니다. 7일 창이 80 · 95%를 넘으면 한 번씩 알립니다.</p>
      </div>
    </details>
  );
}

const Window = ({ w }: { w: LimitWindowJson }) => (
  <div className="limit-row">
    <span>{w.label}</span>
    <span className="limit-bar"><span className={w.level ?? ""} style={{ width: `${w.percent}%` }} /></span>
    <span className={tone(w.level)}>{w.text}</span>
    <span className="muted limit-reset">{w.reset}</span>
  </div>
);
