import { useEffect, useRef, useState } from "react";
import type { HomeJson, OptionJson, WorktreeNoticeJson } from "../api-types";
import { errorText, post, postPage } from "../shared/api";
import { inApp, roomPage, type Go } from "../shared/nav";
import { LevelHelp, More } from "../shared/rules";
import { useJson } from "../shared/useRoomJson";
import { emptyDraft, subRequest, SubPicker, usePicks, type SubChoice } from "../side/SubPicker";

/** 첫 화면: 방 색인 알림과 새 방 만들기. */
export function NewRoom({ onPick, go }: { onPick: (id: string) => void; go: Go }) {
  const { data, error, reload } = useJson<HomeJson>("/?handler=HomeJson", true, 0);
  return (
    <>
      {error && <p className="error-line" role="alert">첫 화면을 받지 못했어요 — {error} <button type="button" className="link" onClick={reload}>다시</button></p>}
      {!data && !error && <p className="muted">받는 중…</p>}
      {data && (
        <>
          <StoreNotice data={data} />
          <Notices notices={data.notices} onChanged={reload} />
          <Form data={data} onPick={onPick} go={go} />
        </>
      )}
    </>
  );
}

export function StoreNotice({ data }: { data: HomeJson }) {
  if (data.loadError) return <div className="banner err" role="alert">방 색인을 읽지 못했어요 (덮어쓰지 않음): {data.loadError}</div>;
  if (!data.brokenRooms) return null;
  return data.listLost ? (
    <div className="banner warn" role="alert">
      방 목록 파일과 직전 저장본이 없어져 빈 목록으로 시작했어요. 전에 쓰던 방의 첨부 · 메모는 그대로 남아 있어요. 백업이 있으면 앱을 끄고 rooms.json을 되돌려 놓으세요.
      <p>표시 파일 <code>{data.brokenRooms}</code>을 지우고 앱을 다시 켜면 이 알림이 사라지고, 그때 목록에 없는 방의 파일은 자동으로 지워져요. 그때까지 휴지통 30일 지우기 등 자동 정리를 하지 않아요.</p>
    </div>
  ) : (
    <div className="banner warn" role="alert">
      방 목록 파일이 깨졌거나 없어져 직전 저장 상태로 되돌렸어요. 마지막에 만든 방이나 바꾼 설정이 빠졌을 수 있어요. 남겨 둔 파일: <code>{data.brokenRooms}</code>
      <p>확인한 뒤 이 파일을 지우거나 옮기고 앱을 다시 켜면 이 알림이 사라져요. 그때까지 휴지통 30일 지우기, 주인 없는 파일 · 워크트리 치우기 등 자동 정리를 하지 않아요.</p>
    </div>
  );
}

/** 워크트리를 남겼다 · 치우지 못했다는 알림. 닫기는 알림만 지운다 (폴더 · 브랜치는 그대로). */
export function Notices({ notices, onChanged }: { notices: WorktreeNoticeJson[]; onChanged: () => void }) {
  const [error, setError] = useState<string | null>(null);
  const close = async (id: string) => {
    setError(null);
    try { await postPage("/", "DismissWorktreeNotice", { id }); onChanged(); } catch (e) { setError(errorText(e)); }
  };
  return (
    <>
      {notices.map((n) => (
        <div key={n.id} className="banner warn notice" role="status">
          <span>워크트리 <code>{n.path}</code>: {n.text}</span>
          <button type="button" className="btn" onClick={() => void close(n.id)}>닫기</button>
        </div>
      ))}
      {error && <p className="error-line" role="alert">{error}</p>}
    </>
  );
}

const Options = ({ list }: { list: OptionJson[] }) => list.map((o) => <option key={o.value} value={o.value}>{o.label}</option>);

function Form({ data, onPick, go }: { data: HomeJson; onPick: (id: string) => void; go: Go }) {
  const [title, setTitle] = useState("");
  const [workspace, setWorkspace] = useState(data.workspaces[0]?.name ?? "");
  const [level, setLevel] = useState("Command");
  const [wantCodex, setWantCodex] = useState(false);
  // 엔진마다 고른 것을 따로 둔다 — 엔진을 오가도 남게
  const [claude, setClaude] = useState({ model: (data.models.find((m) => m.value === data.defaultModel) ?? data.models[0])?.value ?? "", effort: "" });
  const [codexRun, setCodexRun] = useState({ model: "", effort: "" });
  const [worktree, setWorktree] = useState(false);
  const [wantLead, setWantLead] = useState(false);
  const [subs, setSubs] = useState<SubChoice[]>([]);
  const [draft, setDraft] = useState(emptyDraft);
  const [missed, setMissed] = useState<{ id: string; subs: { title: string; why: string }[] } | null>(null); // 총괄 방은 만들었는데 넣지 못한 하위 방
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const folder = data.workspaces.find((w) => w.name === workspace);
  const codex = wantCodex && !!folder?.codex;
  const run = codex ? codexRun : claude;
  const setRun = codex ? setCodexRun : setClaude;
  const lead = wantLead && !codex;
  const picks = usePicks(`level=${level}`, lead);
  const whyNot = (s: SubChoice) => picks.data?.find((p) => p.id === s.id)?.why; // 담은 뒤 권한을 낮췄거나 그 방이 답하는 중일 때
  const here = useRef(true); // 만드는 동안 다른 화면으로 갔는가
  useEffect(() => { here.current = true; return () => { here.current = false; }; }, []);
  const create = async () => {
    setBusy(true);
    setError(null);
    try {
      const { id } = await postPage("/", "Create", { workspace, level, title, engine: codex ? "codex" : "claude", model: run.model, effort: run.effort, worktree: String(worktree) });
      const failed: { title: string; why: string }[] = [];
      // 제목만 쓰고 담지 않은 새 하위 방도 만든다. 하나가 안 돼도 나머지는 넣는다
      if (id && lead) for (const s of draft.title.trim() ? [...subs, { title: draft.title.trim(), worktree: draft.worktree }] : subs) {
        try { await post(id, ...subRequest(s)); } catch (e) { failed.push({ title: s.title, why: errorText(e) }); }
      }
      if (id && failed.length) {
        if (here.current) setMissed({ id, subs: failed });
        else alert(`총괄 방 "${title.trim() || "새 방"}" — 방은 만들었는데, 하위 방 ${failed.length}개는 넣지 못했어요.\n${failed.map((f) => `· ${f.title}: ${f.why}`).join("\n")}\n총괄 방 곁칸의 "하위 방"에서 다시 더할 수 있어요.`);
      } else if (id && here.current) onPick(id); // 다른 화면으로 갔으면 끌고 오지 않는다
    } catch (e) {
      setError(errorText(e));
    } finally {
      setBusy(false);
    }
  };
  const settings = <a href="/Settings#tab-work" onClick={inApp(go)}>설정</a>;
  if (data.workspaces.length === 0) return <p>작업 폴더가 없어요 — {settings}에서 먼저 더하세요.</p>;
  if (missed) return (
    <div className="card-form" role="alert">
      <p>총괄 방은 만들었는데, 하위 방 {missed.subs.length}개는 넣지 못했어요. 총괄 방 곁칸의 "하위 방"에서 다시 더할 수 있어요.</p>
      <ul className="pick-list">{missed.subs.map((s, i) => <li key={i}><div className="pick-name"><span className="cut" title={s.title}>{s.title}</span><span className="err">{s.why}</span></div></li>)}</ul>
      <div className="form-end"><a className="btn primary" href={roomPage(missed.id)} onClick={inApp(() => onPick(missed.id))}>총괄 방 열기</a></div>
    </div>
  );
  return (
    <form className="card-form" onSubmit={(e) => { e.preventDefault(); void create(); }}>
      <label><span>제목</span><input className="field" name="title" maxLength={200} placeholder="비우면 첫 말" value={title} onChange={(e) => setTitle(e.target.value)} /></label>
      <label><span>작업 폴더</span><select className="field" name="workspace" value={workspace} onChange={(e) => setWorkspace(e.target.value)}>{data.workspaces.map((w) => <option key={w.name} value={w.name}>{w.name}</option>)}</select></label>
      <p className="form-note muted note"><span className="mono">{folder?.path}</span> · 폴더는 {settings}에서 더해요</p>
      <fieldset>
        <legend>권한</legend>
        <div className="pills">{data.levels.map((l) => <label key={l.value} className={l.value === level ? "pill on" : "pill"}><input type="radio" name="level" value={l.value} checked={l.value === level} onChange={() => setLevel(l.value)} />{l.label}</label>)}</div>
      </fieldset>
      <div className="form-note"><LevelHelp level={data.levels.find((l) => l.value === level)} /></div>
      <details className="more">
        <summary>더 고르기 <span className="muted">— {codex ? "Codex" : "Claude"} · {run.model || "기본 모델"} · 강도 {run.effort || "기본"}{worktree && " · 워크트리"}</span></summary>
        <label><span>엔진</span>
          <select className="field" name="engine" value={codex ? "codex" : "claude"} onChange={(e) => setWantCodex(e.target.value === "codex")}>
            <option value="claude">Claude</option>
            <option value="codex" disabled={!folder?.codex}>{folder?.codex ? "Codex" : "Codex — 이 폴더는 설정에서 켜야 해요"}</option>
          </select>
        </label>
        {codex && <p className="form-note muted note">같은 세 단계를 Codex 샌드박스 · 승인 카드로 지키고, 터미널 · 지휘자 브라우저 · 기억 · 외부 에이전트(작업 모드 빼고)를 써요. 계획 먼저 · Unity · 크롬 · 질문 카드는 없어요.</p>}
        <label><span>모델</span><select className="field" name="model" value={run.model} onChange={(e) => setRun({ ...run, model: e.target.value })}><Options list={codex ? data.codexModels : data.models} /></select></label>
        <label><span>추론 강도</span><select className="field" name="effort" value={run.effort} onChange={(e) => setRun({ ...run, effort: e.target.value })}><Options list={codex ? data.codexEfforts : data.efforts} /></select></label>
        <label className="check"><input type="checkbox" name="worktree" checked={worktree} onChange={(e) => setWorktree(e.target.checked)} /> 워크트리에서 (새 브랜치)</label>
        <div className="form-note muted note">지금 커밋에서 새 브랜치와 폴더를 만들어 그 안에서 작업해요. <More><span className="mono">{data.worktreeFolder}</span> 아래에 만들어요. 그 워크트리를 쓰는 방을 모두 휴지통에서 지웠을 때, 커밋 안 한 변경이 없으면 폴더를 치우고 브랜치는 남겨요.</More></div>
      </details>
      <label className="toggle" title={codex ? "Codex 방에는 하위 방을 둘 수 없어요" : undefined}><input type="checkbox" role="switch" className="switch" name="lead" checked={lead} disabled={codex} onChange={(e) => setWantLead(e.target.checked)} /><span>총괄 방으로 시작</span></label>
      {lead && (
        <div className="lead-box">
          <p className="muted note">큰 일을 하위 방으로 나눠 맡기는 방이에요. 하위 방은 끝나거나 막히면 이 방에 보고해요. 나중에 곁칸 "하위 방"에서 더하고 뺄 수도 있어요.</p>
          {subs.length > 0 && (
            <ul className="pick-list" aria-label="담은 하위 방">
              {subs.map((s, i) => (
                <li key={s.id ?? `new-${i}`} data-chosen={s.title}>
                  <div className="pick-name"><span className="cut" title={s.title}>{s.title}</span><span className="muted">{s.id ? "있는 방" : s.worktree ? "새로 만들기 · 워크트리" : "새로 만들기"}</span>{whyNot(s) && <span className="err">{whyNot(s)}</span>}</div>
                  <button type="button" className="btn" disabled={busy} aria-label={`${s.title} 빼기`} onClick={() => setSubs(subs.filter((x) => x !== s))}>빼기</button>
                </li>
              ))}
            </ul>
          )}
          <SubPicker list={picks} taken={subs.flatMap((s) => s.id ?? [])} draft={draft} setDraft={setDraft} busy={busy} newLabel="담기" roomLabel="담기"
            note={worktree ? "총괄 방의 워크트리가 아니라 원래 폴더에서 시작해요." : undefined}
            onAdd={(s) => { setSubs([...subs, s]); if (!s.id) setDraft(emptyDraft); }} />
        </div>
      )}
      {error && <p className="error-line" role="alert">{error}</p>}
      <div className="form-end"><button type="submit" className="btn primary" disabled={busy || (lead && subs.some(whyNot))}>{busy ? "만드는 중…" : "만들기"}</button><span className="muted note">HB Chat 전용 세션이에요. Claude 앱 · CLI에서 이어 쓰지 마세요.</span></div>
    </form>
  );
}
