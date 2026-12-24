import { useEffect, useRef, useState } from "react";
import type { ModeAgent, ModeCardRow, ModeKind } from "../api-types";
import { firstValue, modeFields, ModeRows, type ModeChoices, type ModeValue } from "../cards/ModeRows";
import { errorText, roomJson } from "../shared/api";
import type { ModeRequest } from "./draft";

interface ModeStep { role: string; agent: string; second: boolean }
interface Mode { name: string; description: string; flow: string; steps: ModeStep[]; kinds: ModeKind[]; ownReview: boolean }
interface Modes { modes: Mode[]; agents: ModeAgent[]; efforts: string[]; error: string | null }

const arrows: Record<string, string> = { Concurrent: " | ", Debate: " ⇄ ", Graph: ", " };
const flowText = (m: Mode) => m.steps.map((s) => `${s.role}@${s.agent}${s.second ? "(둘째 검토자)" : ""}`).join(arrows[m.flow] ?? " → ");

/** 같은 에이전트가 여러 단계를 맡으면 한 줄로 — 교체는 에이전트 단위다 (카드와 같다). */
function rowsOf(m: Mode): ModeCardRow[] {
  const rows: ModeCardRow[] = [];
  for (const s of m.steps) {
    const row = rows.find((r) => r.agent.toLowerCase() === s.agent.toLowerCase());
    if (!row) rows.push({ agent: s.agent, roles: [s.role], pick: s.agent, effort: null, second: s.second });
    else if (!row.roles.includes(s.role)) row.roles.push(s.role);
  }
  return rows;
}

const choicesOf = (m: Mode, list: Modes): ModeChoices => ({ rows: rowsOf(m), agents: list.agents, efforts: list.efforts, kinds: m.kinds, hasSecond: m.steps.some((s) => s.second) });

function labelOf(m: Mode, c: ModeChoices, v: ModeValue): string {
  const changes = c.rows.filter((r) => !r.second || v.second).flatMap((r) => {
    const p = v.rows[r.agent]!;
    if (p.agent === r.agent && !p.effort) return [];
    return [(p.agent === r.agent ? r.agent : `${r.agent}→${p.agent}`) + (p.effort ? ` · ${p.effort}` : "")];
  });
  const all = [...(v.kind ? [`종류 ${v.kind}`] : []), ...(v.second ? ["둘째 검토자"] : []), ...changes];
  return m.name + (all.length ? ` (${all.join(", ")})` : "");
}

/** 외부 에이전트 요청 창. 정하면 입력칸 위 칩으로 남고, 보낼 때 그 값이 말과 함께 간다. */
export function ModePick({ room, current, onPick, onClose }: { room: string; current: ModeRequest | null; onPick: (r: ModeRequest) => void; onClose: () => void }) {
  const [list, setList] = useState<Modes | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [picked, setPicked] = useState<{ mode: string; value?: ModeValue } | null>(null);
  useEffect(() => {
    const abort = new AbortController();
    roomJson<Modes>(room, "Modes", abort.signal).then(
      (l) => { if (l.modes.length) setList(l); else setError(l.error ?? "모드 목록을 읽지 못했어요."); },
      (e: unknown) => { if (!abort.signal.aborted) setError(errorText(e)); },
    );
    return () => abort.abort();
  }, [room]);
  const select = useRef<HTMLSelectElement>(null);
  useEffect(() => { if (list) select.current?.focus(); }, [list]);

  const closeButton = <button type="button" className="btn" onClick={onClose}>닫기</button>;
  if (!list) {
    return (
      <div className="mode-pick" role="group" aria-label="외부 에이전트 요청">
        {error ? <div className="warn-line" role="alert">{error}</div> : <div className="muted">모드 목록을 읽는 중…</div>}
        <div className="acts">{closeButton}</div>
      </div>
    );
  }
  const saved = picked ?? current;
  const mode = list.modes.find((m) => m.name === saved?.mode) ?? list.modes[0]!;
  const choices = choicesOf(mode, list);
  const base = firstValue(choices.rows, { kind: null, second: false });
  const last = saved?.mode === mode.name ? saved.value : undefined;
  // 그 사이 모드 구성이 바뀌었을 수 있다 — 지금 있는 줄에만 앞서 고른 값을 쓴다
  const value: ModeValue = last ? { ...last, rows: Object.fromEntries(Object.entries(base.rows).map(([agent, first]) => [agent, last.rows[agent] ?? first])) } : base;
  return (
    <div className="mode-pick" role="group" aria-label="외부 에이전트 요청">
      <div className="mode-row">
        <b>외부 에이전트 요청</b>
        <select ref={select} className="field" aria-label="모드" value={mode.name} onChange={(e) => setPicked({ mode: e.target.value, value: current?.mode === e.target.value ? current.value : undefined })}>
          {list.modes.map((m) => <option key={m.name} value={m.name}>{m.name}</option>)}
        </select>
      </div>
      <div className="desc">{mode.description}  [{flowText(mode)}]{mode.ownReview && " · 지휘자 자체 검토 필수"}</div>
      <ModeRows choices={choices} value={value} disabled={false} onChange={(v) => setPicked({ mode: mode.name, value: v })} />
      <div className="muted note">정한 뒤 입력칸에 요청을 쓰고 보내면, 지휘자가 이 모드로 외부 에이전트를 부르기 전에 카드로 한 번 더 확인해요.</div>
      <div className="acts">
        <button type="button" className="btn primary" onClick={() => onPick({ mode: mode.name, value, fields: { mode: mode.name, ...modeFields(choices, value) }, label: labelOf(mode, choices, value) })}>정하기</button>
        {closeButton}
      </div>
    </div>
  );
}
