import { useState } from "react";
import type { OpinionFindingJson, OpinionJson, OpinionsJson, OpinionVerdictJson } from "../api-types";
import { Html } from "../chat/Body";
import type { Spot } from "../chat/Find";
import { Avatar } from "../chat/Messages";
import { shortTime } from "../shared/format";
import { useRoomJson } from "../shared/useRoomJson";
import { followDocLink } from "./docLinks";
import type { TabProps } from "./Runs";

const severe = ["critical", "major", "high"];

/** 실행 하나의 답과 지휘자 판정. 칸이 넓으면 나란히, 좁으면 세로로 쌓인다. */
export function Opinions({ room, run, shown, refresh, onBack, onGo }: TabProps & { run: string; onBack: () => void; onGo: (spot: Spot) => void }) {
  const { data, error } = useRoomJson<OpinionsJson>(room, `OpinionsJson&run=${encodeURIComponent(run)}`, shown, refresh);
  return (
    <div className="scroll">
      <div className="dock-tools">
        <button type="button" className="btn" autoFocus onClick={onBack}>← 목록</button>
        {data && <><b className="mono cut">{data.mode}</b><span className="muted cut">{shortTime(data.at)}</span></>}
        {data?.link && <a className="push" href={data.link} target="_blank" rel="noopener">대시보드</a>}
      </div>
      {error && <p className="error-line" role="alert">실행을 받지 못했어요 — {error}</p>}
      {!data && !error && <p className="muted">받는 중…</p>}
      {data?.reason && <p className="muted">{data.reason}</p>}
      {data && (
        <div className={data.answers.length > 1 ? "ops many" : "ops"} onClick={(e) => followDocLink(e, "", () => {})}>
          {data.answers.map((a) => <Answer key={a.step} a={a} verdicts={data.verdicts} />)}
          <Judged data={data} onGo={onGo} />
        </div>
      )}
    </div>
  );
}

function Answer({ a, verdicts }: { a: OpinionJson; verdicts: OpinionVerdictJson[] }) {
  const [whole, setWhole] = useState(!a.fold);
  return (
    <article className={`op ${a.class}${a.failed ? " failed" : ""}`} aria-label={a.who.name}>
      <header>
        <Avatar who={a.who} />
        <b className="cut" title={a.who.source ?? undefined}>{a.who.name}</b>
        {a.link && <a className="push" href={a.link} target="_blank" rel="noopener" title="호출 상세 (대시보드)">상세</a>}
      </header>
      <p className="muted op-detail">{a.detail}</p>
      {a.findings?.map((f) => <Finding key={f.id} f={f} verdict={verdicts.find((v) => v.findingIds.includes(f.id))} />)}
      <div className={whole ? "op-text" : "op-text part"}><Html className="md body" html={a.html} /></div>
      {a.fold && <button type="button" className="link" aria-expanded={whole} onClick={() => setWhole(!whole)}>{whole ? "앞부분만 보기" : `전체 보기 (${a.chars.toLocaleString()}자)`}</button>}
    </article>
  );
}

const Finding = ({ f, verdict }: { f: OpinionFindingJson; verdict: OpinionVerdictJson | undefined }) => (
  <details className="op-row">
    <summary>
      <span className={severe.includes(f.severity) ? "sev high" : "sev"}>{f.severity}</span>
      {verdict && <Mark v={verdict} />}
      <span className="op-line">{f.problem}</span>
      <span className="mono muted op-where" title={f.location ?? undefined}>{f.id} · {f.location ?? "위치 없음"}</span>
    </summary>
    <Html className="md body" html={f.html} />
  </details>
);

const Mark = ({ v }: { v: OpinionVerdictJson }) => <span className={`mark ${v.verdict}`}>{v.label}</span>;

/** 지휘자 판정: 답에 대한 것 → 지휘자만 찾은 것 → 자료 요청 처리. */
function Judged({ data, onGo }: { data: OpinionsJson; onGo: (spot: Spot) => void }) {
  const names = new Map(data.answers.map((a) => [a.step, a.who.name]));
  const groups: [string, OpinionVerdictJson[]][] = [
    ["", data.verdicts.filter((v) => !v.request && v.steps.length > 0)],
    ["지휘자만 찾은 것", data.verdicts.filter((v) => !v.request && v.steps.length === 0)],
    ["자료 요청 처리", data.verdicts.filter((v) => v.request)],
  ];
  return (
    <article className="op judged" aria-label="지휘자 판정">
      <header>
        <b>지휘자 판정</b>
        <button type="button" className="link push" onClick={() => onGo({ line: data.line, key: data.key })}>대화에서 보기</button>
      </header>
      {data.verdicts.length === 0 && <p className="muted">아직 남긴 판정이 없어요.</p>}
      {groups.map(([title, list]) => list.length > 0 && (
        <section key={title}>
          {title && <h3 className="side-h">{title}</h3>}
          {list.map((v) => (
            <div key={v.key} className="op-row">
              <Mark v={v} /> {v.summary}
              {v.reason && <p className="op-why">{v.reason}</p>}
              <p className="muted op-where">{[...v.steps.map((s) => names.get(s) ?? `${s}단계`), ...v.findingIds, v.file].filter(Boolean).join(" · ")}</p>
            </div>
          ))}
        </section>
      ))}
    </article>
  );
}
