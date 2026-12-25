import { useEffect, useRef, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";
import type { FoundRepoJson, RepoAddedJson, RepoPreviewJson, ReposJson } from "../api-types";
import { errorText, postTo, type Fields } from "../shared/api";
import { Icon } from "../shared/Icons";
import { FolderPicker } from "./FolderPicker";
import { mcpText, Warn } from "./parts";

interface Row {
  repo: FoundRepoJson;
  on: boolean;
  name: string;
  /** 규칙 파일까지 (아니면 작업 폴더만). */
  rules: boolean;
  /** 이미 있는 settings.json에 빠진 훅 · 허용 줄을 더할지. */
  hooks: boolean;
  preview?: RepoPreviewJson;
  result?: RepoAddedJson;
  error?: string;
}

type Stage = "where" | "choose" | "check" | "run";

const ask = async <T,>(handler: string, fields: Fields, signal?: AbortSignal) => (await (await postTo(`/Settings?handler=${handler}`, fields, signal)).json()) as T;

/** 고를 수 없는 까닭. 작업 폴더로만 있던 저장소는 규칙 파일을 더할 수 있다. */
const blocked = (r: FoundRepoJson, noRules: boolean) => r.why ?? (r.workspace && (r.target || noRules) ? `이미 '${r.workspace}'(으)로 있어요` : null);

const stepNames: Record<string, string> = { rules: "규칙 파일", settings: "훅 등록 (settings.json)", mcp: "외부 연결 (.mcp.json)", target: "동기화 대상 목록", workspace: "작업 폴더 등록" };
const stateNames: Record<string, string> = { done: "했어요", skip: "그대로 뒀어요", stop: "멈췄어요" };

/** 저장소 추가 창: 폴더 → 고르기 → 미리 보기와 확인 → 하기. 닫을 때 알린다(onClose). */
export function AddRepos({ mcpServer, confirmText, onClose }: { mcpServer: string; confirmText: string; onClose: () => void }) {
  const [stage, setStage] = useState<Stage>("where");
  const [root, setRoot] = useState("");
  const [found, setFound] = useState<ReposJson | null>(null);
  const [rows, setRows] = useState<Row[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [known, setKnown] = useState(false);
  const [busy, setBusy] = useState(false);
  const [publish, setPublish] = useState(false);
  const turn = useRef<AbortController | null>(null); // 단계를 옮기거나 창을 닫으면 앞 단계의 남은 일을 멈춘다
  const next = () => {
    turn.current?.abort();
    return (turn.current = new AbortController()).signal;
  };
  useEffect(() => () => turn.current?.abort(), []);
  const change = (path: string, to: Partial<Row>) => setRows((all) => all.map((r) => (r.repo.path === path ? { ...r, ...to } : r)));
  const picked = rows.filter((r) => r.on);

  /** 저장소마다 차례로 보낸다. 한 저장소가 실패해도 다음 것은 한다. */
  const each = async (list: Row[], one: (r: Row, signal: AbortSignal) => Promise<Partial<Row>>) => {
    const signal = next();
    setBusy(true);
    for (const r of list) {
      const got = await one(r, signal).catch((e: unknown) => ({ error: errorText(e) }));
      if (signal.aborted) return;
      change(r.repo.path, got);
    }
    setBusy(false);
  };

  const find = async (path: string, below: boolean) => {
    const signal = next();
    setRoot(path);
    setStage("choose");
    setFound(null);
    setRows([]);
    setError(null);
    try {
      const got = await ask<ReposJson>("FindRepos", { path, below: String(below) }, signal);
      if (signal.aborted) return;
      setFound(got);
      setRows(got.repos.map((repo) => ({ repo, on: got.repos.length === 1 && !blocked(repo, got.noRules != null), name: repo.workspace ?? repo.name, rules: got.noRules == null, hooks: false })));
    } catch (e) { if (!signal.aborted) setError(errorText(e)); }
  };
  const fields = (r: Row): Fields => ({ path: r.repo.path, name: r.name, rules: String(r.rules) });
  const check = (list: Row[]) => {
    setStage("check");
    setKnown(false);
    setRows((all) => all.map((r) => ({ ...r, on: list.some((l) => l.repo.path === r.repo.path), preview: undefined, result: undefined, error: undefined })));
    void each(list, async (r, signal) => ({ preview: await ask<RepoPreviewJson>("PreviewRepo", fields(r), signal) }));
  };
  const ready = picked.filter((r) => r.preview && !r.preview.stop && !r.preview.needPublish);
  const go = () => {
    setStage("run");
    setRows((all) => all.map((r) => ({ ...r, on: ready.includes(r) })));
    // 보낸 추가는 취소하지 않는다 — 서버가 끝까지 한다
    void each(ready, async (r) => ({ result: await ask<RepoAddedJson>("AddRepo", { ...fields(r), hooks: String(r.hooks), seen: r.preview!.seen, confirm: "true" }) }));
  };
  const savePublish = async (path: string) => {
    setPublish(false);
    const signal = turn.current!.signal; // 저장하는 사이 뒤로 갔거나 추가를 시작했으면 다시 보지 않는다
    try {
      await postTo("/Settings?handler=SetPath", { key: "publish", path });
      if (signal.aborted) return;
      setError(null);
      check(picked);
    } catch (e) { if (!signal.aborted) setError(errorText(e)); }
  };

  if (stage === "where")
    return (
      <FolderPicker use="repos" title="저장소 추가 — 폴더 고르기" from={root} pickText="이 폴더만" onPick={(f) => void find(f.path, false)}
        below={{ text: "아래에서 저장소 찾기", onPick: (f) => void find(f.path, true) }} onClose={onClose}>
        <p className="muted note">하나면 그 폴더를 열고 <b>이 폴더만</b>, 여러 개면 위 폴더를 열고 <b>아래에서 저장소 찾기</b>를 눌러요.</p>
      </FolderPicker>
    );

  const names = picked.filter((r) => !r.repo.workspace).map((r) => r.name.trim().toLowerCase());
  const twice = names.find((n, i) => n && names.indexOf(n) !== i);
  const left = picked.filter((r) => r.result && !r.result.ok || r.error);
  return (
    <Box title={{ choose: "저장소 추가 — 고르기", check: "저장소 추가 — 바뀔 것 확인", run: busy ? "저장소 추가 — 하는 중" : "저장소 추가 — 끝" }[stage]} locked={stage === "run" && busy} onClose={onClose}>
      {error && <p className="error-line" role="alert">{error}</p>}
      <div className="repo-rows">
        {stage === "choose" && !found && !error && <p className="muted note">찾는 중…</p>}
        {stage === "choose" && found && <Choose found={found} rows={rows} change={change} />}
        {stage === "check" && picked.map((r) => <Check key={r.repo.path} row={r} mcpServer={mcpServer} onHooks={(hooks) => change(r.repo.path, { hooks })} onPublish={() => setPublish(true)} />)}
        {stage === "run" && picked.map((r) => <Result key={r.repo.path} row={r} />)}
      </div>
      {stage === "choose" && twice && <Warn>이름이 겹쳐요: {twice}</Warn>}
      {stage === "check" && !busy && ready.length > 0 && <label className="check"><input type="checkbox" checked={known} onChange={(e) => setKnown(e.target.checked)} /> {confirmText}</label>}
      <div className="picker-row">
        <span className="grow muted note">{stage === "choose" && found && `${root} · ${picked.length}개 고름`}{stage === "check" && !busy && picked.length > ready.length && `${picked.length}개 중 ${ready.length}개만 할 수 있어요`}</span>
        {stage === "choose" && <button type="button" className="btn" onClick={() => { turn.current?.abort(); setStage("where"); }}>다른 폴더</button>}
        {stage === "choose" && <button type="button" className="btn primary" disabled={picked.length === 0 || twice !== undefined || picked.some((r) => !r.name.trim())} onClick={() => check(picked)}>바뀔 것 보기</button>}
        {stage === "check" && <button type="button" className="btn" onClick={() => { turn.current?.abort(); setBusy(false); setStage("choose"); }}>뒤로</button>}
        {stage === "check" && <button type="button" className="btn primary" disabled={busy || !known || ready.length === 0} onClick={go}>{ready.length}개 추가하기</button>}
        {stage === "run" && !busy && left.length > 0 && <button type="button" className="btn" onClick={() => check(left)}>안 된 {left.length}개 다시 보기</button>}
        {stage === "run" && !busy && <button type="button" className="btn primary" data-close>닫기</button>}
      </div>
      {publish && <FolderPicker use="publish" title="오케스트레이션 publish 폴더 고르기" from="" onPick={(f) => void savePublish(f.path)} onClose={() => setPublish(false)} />}
    </Box>
  );
}

/** 창 틀. 하는 중(locked)에는 닫지 않는다 — 보낸 저장소는 서버가 끝까지 한다. data-close 단추도 닫는다. */
function Box({ title, locked, onClose, children }: { title: string; locked: boolean; onClose: () => void; children: ReactNode }) {
  const box = useRef<HTMLDialogElement>(null);
  useEffect(() => box.current?.showModal(), []);
  useEffect(() => {
    if (!locked) return;
    // onCancel로 막은 뒤 또 누른 Esc는 브라우저가 막을 틈 없이 닫는다 — 키에서 막는다
    const stay = (e: KeyboardEvent) => { if (e.key === "Escape") e.preventDefault(); };
    document.addEventListener("keydown", stay);
    return () => document.removeEventListener("keydown", stay);
  }, [locked]);
  return createPortal(
    // React의 close는 안에서 연 창(폴더 고르기)의 것도 올라온다 — 이 창 것만 듣는다
    <dialog ref={box} className="picker repos" aria-label={title} onCancel={(e) => { if (locked && e.target === e.currentTarget) e.preventDefault(); }} onClose={(e) => { if (e.target === e.currentTarget) onClose(); }}
      onClick={(e) => { if ((e.target as Element).closest("[data-close]")) box.current?.close(); }}>
      <div className="picker-top">
        <h2>{title}</h2>
        <button type="button" className="btn push" title="닫기 (Esc)" aria-label="닫기" disabled={locked} data-close><Icon name="x" /></button>
      </div>
      {children}
    </dialog>,
    document.body,
  );
}

function Choose({ found, rows, change }: { found: ReposJson; rows: Row[]; change: (path: string, to: Partial<Row>) => void }) {
  return (
    <>
      {found.noRules && <Warn>작업 폴더 등록만 할 수 있어요 — {found.noRules}</Warn>}
      {rows.length === 0 && <p className="muted note">이 아래에서 git 저장소를 찾지 못했어요. 네 단계 아래까지만 봐요.</p>}
      <ul className="set-rows">
        {rows.map(({ repo, on, name, rules }) => {
          const why = blocked(repo, found.noRules != null);
          return (
            <li key={repo.path} data-repo={repo.path} className={why ? "off" : undefined}>
              <input type="checkbox" aria-label={`${repo.path} 고르기`} checked={on} disabled={why != null} onChange={(e) => change(repo.path, { on: e.target.checked })} />
              <div className="grow"><span className="mono wrap">{repo.path}</span>{why && <div className="muted note wrap">{why}</div>}</div>
              {!why && <>
                <input className="field" aria-label={`${repo.path} 이름`} maxLength={40} disabled={repo.workspace != null} value={name} onChange={(e) => change(repo.path, { name: e.target.value })} />
                <select className="field" aria-label={`${repo.path} 범위`} disabled={found.noRules != null || repo.workspace != null} value={rules ? "rules" : "only"} onChange={(e) => change(repo.path, { rules: e.target.value === "rules" })}>
                  <option value="rules">규칙 파일까지</option>
                  <option value="only">작업 폴더만</option>
                </select>
              </>}
            </li>
          );
        })}
      </ul>
      {found.more && <Warn>많아서 앞 {rows.length}개만 보여요. 더 안쪽 폴더를 골라 다시 찾으세요.</Warn>}
    </>
  );
}

const Files = ({ label, files }: { label: string; files: string[] }) =>
  files.length === 0 ? null : <details><summary>{label} {files.length}개</summary><div className="mono note wrap lines">{files.join("\n")}</div></details>;

function Check({ row, mcpServer, onHooks, onPublish }: { row: Row; mcpServer: string; onHooks: (on: boolean) => void; onPublish: () => void }) {
  const { repo, name, rules, preview: p } = row;
  return (
    <section className="repo-box" data-repo={repo.path}>
      <h3>{name} <span className="muted note mono wrap">{repo.path}</span></h3>
      {row.error && <p className="error-line" role="alert">{row.error}</p>}
      {!p && !row.error && <p className="muted note">비교하는 중…</p>}
      {p?.stop && <>
        <Warn>이 저장소는 하지 않아요 — {p.stop}</Warn>
        {p.differ.length > 0 && <>
          <div className="mono note wrap lines">{p.differ.join("\n")}</div>
          <p className="note">{p.differ.some((f) => f === "CLAUDE.md" || f === "AGENTS.md") ? "이 저장소만의 규칙이면 내용을 PROJECT.md로 옮기고 그 파일을 지운 뒤 다시 하세요." : "고친 내용을 원본(project-files)에 먼저 합치거나, 필요 없으면 그 파일을 지운 뒤 다시 하세요."}</p>
        </>}
      </>}
      {p && !p.stop && !rules && <ul className="note">
        <li>작업 폴더로 등록만 해요. 파일은 건드리지 않아요.</li>
        <li>외부 연결({mcpServer}) <span className="mono wrap">{mcpText(p.mcp, p.mcpCommand)}</span> · 훅 {p.hasHooks ? "있음" : "없음"}</li>
      </ul>}
      {p && !p.stop && rules && <>
        <Files label="새로 생길 규칙 파일" files={p.new} />
        <Files label="새 판으로 바뀔 규칙 파일" files={p.old} />
        <Files label="원본에서 없어져 지울 파일" files={p.removed} />
        <ul className="note">
          {p.new.length + p.old.length + p.removed.length === 0 && <li>규칙 파일은 이미 모두 같아요.</li>}
          <li><span className="mono">.claude/settings.json</span> — {{ new: "없어서 견본으로 만들어요 (훅 등록 · 허용 줄).", same: "그대로 둬요.", gaps: `덮지 않아요. 원본과 다른 것이 ${p.gaps.length}개 있어요.`, unreadable: "읽지 못해 그대로 둬요 — 훅이 등록되지 않으니 파일을 고치세요." }[p.settings]}</li>
          <li><span className="mono">.mcp.json</span> — {{
            new: p.mcpDll ? <>없어서 만들어요. 서버 <span className="mono wrap">{p.mcpDll}</span></> : "없어서 만들어야 하는데 publish 폴더를 몰라요.",
            same: <>그대로 둬요. 서버 <span className="mono wrap">{p.mcpCommand}</span></>,
            none: `덮지 않아요. ${mcpServer} 항목이 없어요 — 직접 더하기 전에는 새 방이 외부 에이전트 연결을 끈 채로 시작해요.`,
            placeholder: "덮지 않아요. 견본의 <publish 폴더>가 그대로예요 — 서버 경로를 직접 고치세요.",
            unreadable: "읽지 못해 그대로 둬요 — 고치기 전에는 새 방의 첫 말이 막혀요.",
          }[p.mcp]}</li>
          <li>{p.target ? "동기화 대상 목록에 이미 있어요." : "동기화 대상 목록에 더해요 — 규칙을 맞출 때 같이 맞춰져요."} {p.workspace ? `작업 폴더도 '${p.workspace}'(으)로 있어요.` : `작업 폴더 '${name.trim()}'(으)로 등록해요.`}</li>
        </ul>
        {p.gaps.length > 0 && <>
          <Files label="settings.json에 빠지거나 다른 것" files={p.gaps} />
          <label className="check"><input type="checkbox" checked={row.hooks} onChange={(e) => onHooks(e.target.checked)} /> 규칙 파일을 복사한 뒤 settings.json도 맞추기 (빠진 훅 · 허용 줄을 더하고, 바뀌거나 남은 훅은 원본대로 고치거나 빼요. 이 저장소만의 설정은 남고, 바꾸기 전 파일을 백업해요)</label>
        </>}
        {p.needPublish && <p className="note"><button type="button" className="btn" onClick={onPublish}>publish 폴더 고르기</button> 한 번 고르면 저장해 두고 다음부터 채워요.</p>}
        {p.git === "none" && <Warn>git 저장소가 아니에요 — 변경 탭과 워크트리 방은 못 써요.</Warn>}
        {p.git === "unknown" && <Warn>git이 답하지 않아 .gitignore를 확인하지 못했어요 — <span className="mono">.mcp.json</span> 같은 이 PC 파일이 git에 올라가지 않는지 직접 보세요.</Warn>}
        {p.ignore.length > 0 && <Warn>.gitignore에 없어요: <span className="mono">{p.ignore.join(" · ")}</span> — 이 PC 경로나 임시 파일이 git에 올라갈 수 있으니 직접 더하세요.</Warn>}
        {p.noPushGuard && <p className="muted note">개인 값(이메일 · 사용자 경로 등)이 push되는 것을 막으려면 <span className="mono">.claude/push_guard.local.txt</span>를 만드세요. 없으면 기본 검사만 해요.</p>}
      </>}
    </section>
  );
}

function Result({ row }: { row: Row }) {
  const { repo, name, result, error } = row;
  return (
    <section className="repo-box" data-repo={repo.path}>
      <h3>{name} <span className="muted note mono wrap">{repo.path}</span></h3>
      {!result && !error && <p className="muted note" role="status">하는 중이거나 차례를 기다려요…</p>}
      {error && <p className="error-line" role="alert">{error}</p>}
      {result?.changed && <Warn>미리 본 뒤에 달라져서 아무것도 하지 않았어요 — 다시 보고 추가하세요.</Warn>}
      {result && result.steps.length > 0 && <ul className="note">
        {result.steps.map((s) => <li key={s.step} className={s.state === "stop" ? "warn-text" : undefined}>{stepNames[s.step]} — {stateNames[s.state]}{s.note && <div className="mono wrap">{s.note}</div>}</li>)}
      </ul>}
      {result?.ok && <p className="ok note">추가했어요.</p>}
      {result && !result.ok && !result.changed && <p className="note">뒤 단계는 하지 않았어요. 까닭을 고치고 다시 하면 이어서 해요.</p>}
    </section>
  );
}
