import type { ModeAgent, ModeCall, ModeCardRow, ModeKind, ModeRowPick } from "../api-types";

/** 고를 수 있는 것: 모드가 쓰는 에이전트 줄 · 종류 · 둘째 검토자. */
export interface ModeChoices { rows: ModeCardRow[]; agents: ModeAgent[]; efforts: string[]; kinds: ModeKind[]; hasSecond: boolean }

/** 고른 값. rows는 원래 에이전트 이름 → 고른 에이전트 · 강도. */
export interface ModeValue { rows: Record<string, ModeRowPick>; kind: string; second: boolean }

export const firstValue = (rows: ModeCardRow[], call: ModeCall): ModeValue => ({
  rows: Object.fromEntries(rows.map((r) => [r.agent, { agent: r.pick, effort: r.effort }])), kind: call.kind ?? "", second: call.second,
});

/** 이번에 도는 줄 — 둘째 검토자 줄은 켰을 때만. */
const running = (c: ModeChoices, v: ModeValue) => c.rows.filter((r) => !r.second || v.second);

/** 서버에 보낼 칸. 고를 것이 없는 모드에는 종류 · 둘째 검토자를 보내지 않는다 (서버가 거절한다). 종류를 고르는 칸이 없으면 지휘자가 넣은 종류는 뺀다. */
export function modeFields(c: ModeChoices, v: ModeValue): Record<string, string> {
  return {
    picks: JSON.stringify(Object.fromEntries(running(c, v).map((r) => [r.agent, v.rows[r.agent]]))),
    ...(c.kinds.length || c.hasSecond ? { kind: c.kinds.length ? v.kind : "", second: String(v.second) } : {}),
  };
}

/** 에이전트마다 교체 · 추론 강도를 고르는 줄. 목록에 없는 이름(지휘자가 넣은 값)도 그대로 보인다 — 허용하면 서버가 다시 검사한다. */
export function ModeRows({ choices, value, disabled, onChange }: { choices: ModeChoices; value: ModeValue; disabled: boolean; onChange: (v: ModeValue) => void }) {
  const { kinds, hasSecond, agents, efforts } = choices;
  const role = kinds.find((k) => k.name === value.kind)?.role;
  return (
    <div className="mode-rows">
      {(kinds.length > 0 || hasSecond) && (
        <div className="mode-row">
          {kinds.length > 0 && (
            <select className="field" aria-label="종류" disabled={disabled} value={value.kind} onChange={(e) => onChange({ ...value, kind: e.target.value })}>
              <option value="">기본 종류</option>
              {kinds.map((k) => <option key={k.name} value={k.name}>종류 {k.name} — {k.role}</option>)}
              {value.kind && !kinds.some((k) => k.name === value.kind) && <option value={value.kind}>종류 {value.kind}</option>}
            </select>
          )}
          {hasSecond && <label className="opt"><input type="checkbox" disabled={disabled} checked={value.second} onChange={(e) => onChange({ ...value, second: e.target.checked })} />둘째 검토자도</label>}
        </div>
      )}
      {running(choices, value).map((r) => {
        const pick = value.rows[r.agent]!;
        const label = role || r.roles.filter(Boolean).join(" · ") || r.agent;
        const change = (p: Partial<ModeRowPick>) => onChange({ ...value, rows: { ...value.rows, [r.agent]: { ...pick, ...p } } });
        const base = agents.find((a) => a.name === pick.agent)?.reasoning;
        return (
          <div key={r.agent} className="mode-row" data-agent={r.agent}>
            <span className="mode-roles" title={`원래 에이전트: ${r.agent}`}>{label}</span>
            <select className="field" aria-label={`${label} 에이전트`} disabled={disabled} value={pick.agent} onChange={(e) => change({ agent: e.target.value })}>
              {!agents.some((a) => a.name === pick.agent) && <option value={pick.agent}>{pick.agent}{pick.agent === r.agent && " (기본)"}</option>}
              {agents.map((a) => <option key={a.name} value={a.name}>{a.name} — {a.model}{a.name === r.agent && " (기본)"}</option>)}
            </select>
            <select className="field" aria-label={`${label} 추론 강도`} disabled={disabled} value={pick.effort ?? ""} onChange={(e) => change({ effort: e.target.value || null })}>
              <option value="">강도 설정값{base && ` (${base})`}</option>
              {efforts.map((e) => <option key={e} value={e}>강도 {e}</option>)}
            </select>
          </div>
        );
      })}
    </div>
  );
}
