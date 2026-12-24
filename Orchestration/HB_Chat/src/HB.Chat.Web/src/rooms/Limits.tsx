import { useEffect, useState } from "react";
import type { LimitsJson, LimitWindowJson, SharesJson } from "../api-types";
import { errorText, getJson } from "../shared/api";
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
export function Limits({ limits, onPick }: { limits: LimitsJson | null; onPick: (id: string) => void }) {
  const [open, setOpen] = useState(false);
  if (!limits) return null;
  return (
    <details className="limits" onToggle={(e) => setOpen(e.currentTarget.open)}>
      <summary title="구독 사용량 · 눌러서 자세히 보기">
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
        <p className="muted">Claude는 HB_Chat에서 돌릴 때마다, Codex는 5분마다, AGY는 agy를 띄워 둔 동안 새로 받아요. 7일 창이 80 · 95%를 넘으면 한 번씩 알려요.</p>
        {open && <Shares limits={limits} onPick={onPick} />}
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

const ShareHelp = "이 PC의 세션 기록에서 센 토큰의 몫이에요. 구독 한도의 %가 아니에요.\n어림식: 입력 1 · 캐시 쓰기 5분 1.25 · 1시간 2 · 캐시 읽기 0.1 · 출력 5\n모델마다 다르게 셀 수 있는 것은 넣지 않았어요.\n'방이 아닌 세션'은 터미널 등 이 앱 밖에서 쓴 것과 지운 방의 것이에요.\n외부 의견(run_mode)으로 부른 Codex는 세션 기록을 남기지 않아 세지 못해요.";
const share = (percent: number) => (percent < 1 ? "1% 미만" : `${Math.round(percent)}%`);

/** 방마다 쓴 몫. 한도 칸을 편 동안만 센다 — 한도를 새로 받을 때마다(턴이 끝날 때 등) 다시. */
function Shares({ limits, onPick }: { limits: LimitsJson; onPick: (id: string) => void }) {
  const [hours, setHours] = useState(5);
  const [data, setData] = useState<SharesJson | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    const abort = new AbortController();
    getJson<SharesJson>("/?handler=SharesJson", abort.signal).then((d) => { setData(d); setError(null); }, (e: unknown) => { if (!abort.signal.aborted) setError(errorText(e)); });
    return () => abort.abort();
  }, [limits]);
  const tables = data?.tables.filter((t) => t.hours === hours) ?? [];
  return (
    <section className="shares">
      <div className="shares-head">
        <b title={ShareHelp}>방마다 쓴 몫 (어림)</b>
        {[5, 168].map((h) => <button key={h} type="button" className={h === hours ? "btn on" : "btn"} aria-pressed={h === hours} onClick={() => setHours(h)}>{h === 5 ? "5시간" : "7일"}</button>)}
      </div>
      {error ? <p className="error-line" role="alert">세지 못했어요 — {error}</p> : !data && <p className="muted" role="status">세는 중이에요…</p>}
      {tables.map((t) => (
        <div key={t.source}>
          <p><b>{t.source}</b></p>
          {t.rows.length === 0 && <p className="muted">쓴 기록이 없어요.</p>}
          {t.rows.map((r) => (
            <div key={r.room ?? r.title} className="share-row">
              {r.room ? <button type="button" className="link cut" title={r.title} onClick={() => onPick(r.room!)}>{r.title}</button> : <span className="muted cut">{r.title}</span>}
              <span>{share(r.percent)}</span>
              <span className="limit-bar"><span style={{ width: `${r.percent}%` }} /></span>
              {r.subPercent >= 1 && <span className="muted share-sub">그중 서브에이전트 {share(r.subPercent)}</span>}
            </div>
          ))}
        </div>
      ))}
      {data && <p className="muted">세션 기록의 토큰으로 어림한 값이에요. 구독 한도의 %와는 달라요.</p>}
    </section>
  );
}
