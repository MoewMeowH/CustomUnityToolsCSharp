import { useState } from "react";
import type { ConnectionJson, ConnectionsJson } from "../api-types";
import { errorText, post } from "../shared/api";
import { shortTime } from "../shared/format";
import { useRoomJson } from "../shared/useRoomJson";
import type { AskRest } from "./live";
import type { TabProps } from "./Runs";

const kindNames: Record<string, string> = { base: "기본", app: "앱", unity: "Unity", appserver: "앱 서버" };

export function Connections({ room, shown, refresh, askRest }: TabProps & { askRest: AskRest }) {
  const { data, error, setData, reload } = useRoomJson<ConnectionsJson>(room, "ConnectionsJson", shown, refresh);
  const [saving, setSaving] = useState(false);
  const [probing, setProbing] = useState<ReadonlySet<string>>(new Set()); // 확인은 30초까지 걸린다 — 그동안 다른 스위치를 잠그지 않는다
  const [failed, setFailed] = useState<Record<string, string>>({}); // 연결 이름 → 오류
  const run = async (name: string, work: () => Promise<unknown>) => {
    setFailed(({ [name]: _, ...rest }) => rest);
    try { await work(); } catch (e) { setFailed((f) => ({ ...f, [name]: errorText(e) })); }
    reload();
  };
  const save = async (name: string, work: () => Promise<unknown>) => {
    setSaving(true);
    await run(name, work);
    setSaving(false);
  };
  const probe = async (name: string) => {
    setProbing((p) => new Set(p).add(name));
    await run(name, () => post(room, "McpProbe", { name }));
    setProbing((p) => new Set([...p].filter((n) => n !== name)));
  };
  const toggle = (c: ConnectionJson) => {
    const endRest = askRest();
    if (!endRest) return;
    void save(c.name, async () => {
      await post(room, "McpToggle", { name: c.name, on: String(!c.on) });
      setData((d) => d && { ...d, connections: d.connections.map((x) => (x.name === c.name ? { ...x, on: !c.on } : x)) }); // 새 목록이 올 때까지 옛 값으로 튀지 않게
      await endRest();
    });
  };
  const pickUnity = (project: string) => {
    const endRest = askRest();
    if (!endRest) return;
    void save("Unity 프로젝트", async () => {
      await post(room, "Unity", { project });
      setData((d) => d && { ...d, unity: project });
      await endRest();
    });
  };
  return (
    <div className="scroll">
      <p className="muted note">다음 말부터 적용됩니다. 켠 연결의 도구는 지휘자가 <b>묻지 않고</b> 씁니다 — 방 권한 단계와 상관없이 (읽기 방이어도 그 서버의 쓰기 도구는 돕니다). 끄거나 권한을 내리면 실행 중인 턴에서도 바로 막힙니다. 상태는 이 방 마지막 실행 · '확인' 결과입니다.</p>
      {error && <p className="error-line" role="alert">연결을 받지 못했습니다 — {error}</p>}
      {Object.entries(failed).map(([name, text]) => <p key={name} className="error-line" role="alert">{name}: {text}</p>)}
      {!data && !error && <p className="muted">받는 중…</p>}
      <ul className="mcp-list">
        {data?.connections.map((c) => (
          <Connection key={c.name} c={c} statusAt={data.statusAt ?? null} busy={saving} probing={c.probing || probing.has(c.name)}
            onToggle={() => toggle(c)} onProbe={() => void probe(c.name)} />
        ))}
      </ul>
      {data && <Unity data={data} busy={saving} onPick={pickUnity} />}
    </div>
  );
}

function Connection({ c, statusAt, busy, probing, onToggle, onProbe }: { c: ConnectionJson; statusAt: string | null; busy: boolean; probing: boolean; onToggle: () => void; onProbe: () => void }) {
  return (
    <li className={c.on && c.applies ? "mcp" : "mcp off"} data-mcp={c.name}>
      <div className="mcp-head">
        <b className="mono">{c.name}</b><span className="badge">{kindNames[c.kind] ?? "작업 폴더"}</span><span className="badge">{c.transport}</span>
        {c.kind !== "unity" && <input type="checkbox" role="switch" className="switch push" aria-label={`${c.name} 켜기`} checked={c.on} disabled={busy} onChange={onToggle} />}
      </div>
      {c.command && <div className="mono muted cut" title={c.command}>{c.command}</div>}
      {c.shadowed && <p className="muted note">앱 서버 목록에도 같은 이름이 있습니다 — 이 작업 폴더 .mcp.json 것을 씁니다.</p>}
      {c.alwaysOn && <p className="muted note">모든 방 기본 켬 (설정) — 끄면 이 방에서만 꺼집니다.</p>}
      {c.needsLogin && <p className="muted note">OAuth로 로그인하는 서버(Notion 등)는 터미널 claude의 /mcp에서 한 번 로그인해 두면 이 방에서도 붙습니다.</p>}
      <div className="mcp-state">
        <State c={c} statusAt={statusAt} />
        {c.kind !== "app" && <button type="button" className="btn push" disabled={busy || probing} onClick={onProbe}>{probing ? "확인 중…" : "확인"}</button>}
      </div>
      {c.probe && (
        <p className="note">
          <span className="muted">확인 {shortTime(c.probe.at)} — </span>
          {c.probe.ok ? `도구 ${c.probe.tools}개 (${c.probe.millis}ms)` : <span className={c.probe.needsLogin ? "muted" : "err"}>{!c.probe.needsLogin && "실패: "}{c.probe.error}</span>}
          {c.probe.ok && c.kind === "unity" && c.probe.tools === 0 && <span className="warn-line"> — 에디터가 꺼져 있습니다 (그 프로젝트 에디터를 켜야 도구가 보입니다)</span>}
        </p>
      )}
      {c.toolCount > 0 && (
        <details>
          <summary>도구 {c.toolCount}개</summary>
          <ul className="tools">
            {c.tools.map((t) => <li key={t.name}><span className="mono">{t.name}</span>{t.description?.trim() && <span className="muted"> — {t.description}</span>}</li>)}
            {c.toolCount > c.tools.length && <li className="muted">앞 {c.tools.length}개만 보입니다.</li>}
          </ul>
        </details>
      )}
    </li>
  );
}

function State({ c, statusAt }: { c: ConnectionJson; statusAt: string | null }) {
  if (c.note) return <span className="muted">{c.note}</span>;
  if (!c.on) return <span className="muted">꺼짐</span>;
  if (!c.init) return <span className="muted">{statusAt ? "다음 실행부터 붙습니다" : "아직 상태 없음 — 이 방에서 말을 보내면 보입니다"}</span>;
  return (
    <span>
      <span className={c.init === "connected" ? "ok" : "err"}>● {c.init === "connected" ? "연결됨" : c.init}</span>
      {statusAt && <span className="muted" title="이 방 마지막 실행이 시작될 때 claude가 알려 준 상태"> (마지막 실행 {shortTime(statusAt)})</span>}
    </span>
  );
}

function Unity({ data, busy, onPick }: { data: ConnectionsJson; busy: boolean; onPick: (project: string) => void }) {
  if (data.codex) return <p className="muted note">Codex 방은 Unity 프로젝트를 연결하지 않습니다 — Claude 방을 쓰세요.</p>;
  const why = data.unity ? null : !data.runsCommands ? "명령 방에서만 연결합니다." : data.unityProjects.length === 0 ? "설정 화면에서 Unity 프로젝트를 먼저 더하세요." : null;
  return (
    <div className="side-form">
      {why ? <p className="muted note"><b>Unity 프로젝트</b> — {why}</p> : (
        <>
          <label><span>Unity 프로젝트</span>
            <select className="field" name="unity" value={data.unity} disabled={busy} onChange={(e) => onPick(e.target.value)}>
              <option value="">연결 안 함</option>
              {data.unityProjects.map((u) => <option key={u.value} value={u.value} disabled={u.disabled}>{u.label}</option>)}
            </select>
          </label>
          <p className="muted note">연결하면 지휘자가 열린 에디터를 묻지 않고 조작합니다 (씬 · 에셋 편집 · 빌드 · 패키지 포함). C# 코드 실행(script_eval · script_run)도 묻지 않고 돌며, 편집 금지 경로도 막지 못합니다. capture 그림(게임 · 씬 · 에디터 창)은 대화 기록에 남습니다.</p>
        </>
      )}
    </div>
  );
}
