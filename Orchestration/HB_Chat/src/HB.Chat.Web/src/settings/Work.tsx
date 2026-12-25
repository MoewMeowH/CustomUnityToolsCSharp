import { useState } from "react";
import type { AppWritesJson, RoomTitleJson, UnityRowJson, WorkJson, WorkspaceRowJson } from "../api-types";
import { inApp, roomPage, type Go } from "../shared/nav";
import { More, unityRule } from "../shared/rules";
import { useJson } from "../shared/useRoomJson";
import { AddRepos } from "./AddRepos";
import { FolderField } from "./FolderPicker";
import { AddForm, Loading, saveShown, Section, useSave, Warn, type SetData, type TabProps } from "./parts";

export function Work({ active, go }: TabProps & { go: Go }) {
  const { data, error, setData, reload } = useJson<WorkJson>("/Settings?handler=WorkJson", active, 0);
  if (!data) return <Loading error={error} onRetry={reload} />;
  return (
    <>
      <Loading has error={error} onRetry={reload} />
      <Workspaces data={data} reload={reload} />
      <AppWrites writes={data.appWrites ?? null} setData={setData} reload={reload} />
      <Chrome data={data} setData={setData} reload={reload} />
      <Unity data={data} setData={setData} reload={reload} />
      <Rooms data={data} setData={setData} reload={reload} go={go} />
    </>
  );
}

interface PartProps { data: WorkJson; setData: SetData<WorkJson>; reload: () => void }

/** 폴더 줄의 공통 부분: 이름 · 경로 · 쓸 수 없는 까닭. */
const Folder = ({ f }: { f: WorkspaceRowJson | UnityRowJson }) => (
  <div className="grow">
    <b>{f.name}</b> <span className="muted note">{f.fromConfig ? "설정 파일" : "앱"} · 방 {f.rooms}개</span>
    <div className="mono wrap">{f.path}{!f.exists && " (없는 폴더)"}</div>
    {f.unusable && <Warn>지금 쓸 수 없음 — {f.unusable}</Warn>}
  </div>
);

const pathRule = "드라이브 문자 경로만 받아요. 드라이브 루트 · Windows · Program Files · 사용자 홈 전체 · 이 앱과 그 저장소 · 데이터 폴더 · Claude 설정 폴더(.claude)를 품거나 그 안인 폴더, 링크(정션)를 거치는 경로는 받지 않아요.";

const workspaceKnown = "이 폴더에서 지휘자가 편집 · 명령 실행을 하고, 그 폴더의 MCP 서버 명령 · 프로젝트 훅이 돈다는 것을 알아요";

function Workspaces({ data, reload }: { data: WorkJson; reload: () => void }) {
  const save = useSave(reload);
  const [adding, setAdding] = useState(false);
  return (
    <Section title="작업 폴더" save={save}>
      <p className="muted note">방은 작업 폴더 안에서 읽고 편집하고 명령을 실행해요. 그 폴더 .mcp.json의 <span className="mono">{data.mcpServer}</span> 서버 명령과 .claude/settings.json의 훅이 <b>승인 없이</b> 돌아요 — 믿을 수 있는 폴더만 더하세요.</p>
      <More>MCP 서버는 읽기 이상 방에서, 명령은 명령 단계부터 돌아요. 설정 파일(appsettings)에 적힌 폴더는 여기서 바꿀 수 없어요. {pathRule} 방이 쓰던 이름도 받지 않아요.</More>
      {data.workspacesError && <Warn>workspaces.json을 읽지 못해 더하기 · 지우기를 막았어요 (덮어쓰지 않음): {data.workspacesError}</Warn>}
      {data.workspaceWarnings.map((w) => <Warn key={w}>쓰지 않는 앱 항목 — {w} (workspaces.json에는 남겨 둠 — 고치려면 앱을 끄고 그 파일을 고친 뒤 다시 켜요)</Warn>)}
      <ul className="set-rows">
        {data.workspaces.map((w) => (
          <li key={w.name} data-workspace={w.name}>
            <div className="grow">
              <Folder f={w} />
              <div className="muted note wrap">MCP 서버 <span className="mono">{w.mcpCommand ?? "없음 (새 방은 연결을 끈 채 시작)"}</span> · 훅 {w.hasHooks ? "있음" : "없음"}</div>
            </div>
            {!w.fromConfig && <button type="button" className="btn" disabled={save.busy || w.rooms > 0} title={w.rooms > 0 ? "이 폴더를 쓰는 방(휴지통 포함)이 있어 뺄 수 없어요" : "목록에서 빼기"}
              onClick={() => { if (confirm("목록에서 뺄까요?\n폴더 · 파일은 지우지 않아요.")) void save.run("RemoveWorkspace", { name: w.name }); }}>빼기</button>}
          </li>
        ))}
      </ul>
      <p><button type="button" className="btn" onClick={() => setAdding(true)}>저장소 추가</button> <span className="muted note">규칙 파일 · 훅 · 외부 연결까지 한 번에 맞추고 등록해요. 여러 개도 돼요.</span></p>
      {adding && <AddRepos mcpServer={data.mcpServer} confirmText={workspaceKnown} onClose={() => { setAdding(false); reload(); }} />}
      <AddForm save={save} handler="AddWorkspace" confirmText={workspaceKnown}>
        <input className="field" name="name" aria-label="작업 폴더 이름" placeholder="이름 (예: MyProject)" maxLength={40} required />
        <FolderField use="workspace" label="작업 폴더 경로" placeholder="절대 경로 (예: F:/AI/MyProject)" />
      </AddForm>
    </Section>
  );
}

function AppWrites({ writes, setData, reload }: { writes: AppWritesJson | null; setData: SetData<WorkJson>; reload: () => void }) {
  const save = useSave(reload);
  const setMode = (ask: boolean) => {
    // 넓히는 쪽만 확인 — 한 번 누르면 바로 저장된다
    if (!ask && !confirm("작업 폴더 밖 쓰기를 묻지 않게 할까요?\n모든 앱 단계 방에서 지휘자가 CLI auto 판정대로 묻지 않고 써요.")) return;
    void saveShown(save, setData, { appWrites: writes }, { appWrites: { ...writes!, ask } }, "AppWrites", { mode: ask ? "ask" : "allow" });
  };
  return (
    <Section title="앱 단계 폴더 밖 쓰기" save={save}>
      <p className="muted note">앱 단계 방에서 지휘자가 작업 폴더 밖에 쓰려 할 때 카드로 물을지 정해요. <b>그냥 허용</b>이면 CLI auto 판정대로 묻지 않고 써요.</p>
      <More>Write · Edit로 쓸 때의 규칙이에요. <b>묻기</b>면 카드에서 허용 · 이 폴더 늘 허용 · 거절을 고르고, 작업 폴더 안 · 자동 메모리 · 아래 늘 허용 폴더는 묻지 않아요. 명령(Bash · PowerShell)으로 쓰는 것은 어느 쪽이든 auto 판정만 받아요. 방의 다음 실행부터 적용돼요.</More>
      {!writes ? <Warn>설정 저장소가 준비되지 않았어요.</Warn> : (
        <>
          {writes.loadError && <Warn>app-writes.json을 읽지 못해 바꾸기를 막고 묻기로 둬요 (덮어쓰지 않음): {writes.loadError}</Warn>}
          {writes.warnings.map((w) => <Warn key={w}>쓰지 않는 늘 허용 폴더 — {w}</Warn>)}
          <div className="pills" role="radiogroup" aria-label="작업 폴더 밖 쓰기">
            <label className={writes.ask ? "pill on" : "pill"}><input type="radio" name="mode" value="ask" checked={writes.ask} onChange={() => setMode(true)} />묻기 (카드)</label>
            <label className={writes.ask ? "pill" : "pill on"}><input type="radio" name="mode" value="allow" checked={!writes.ask} onChange={() => setMode(false)} />그냥 허용</label>
          </div>
          <h3>늘 허용 폴더 <span className="muted note">하위 포함 · 모든 앱 단계 방</span></h3>
          {writes.folders.length === 0 && <p className="muted note">없음 — 카드의 '이 폴더 늘 허용'이나 아래에서 더해요.</p>}
          <ul className="set-rows">
            {writes.folders.map((f) => <li key={f}><span className="mono wrap grow">{f}</span><button type="button" className="btn" disabled={save.busy} onClick={() => void save.run("RemoveAppWriteFolder", { folder: f })}>빼기</button></li>)}
          </ul>
          <AddForm save={save} handler="AddAppWriteFolder"><FolderField use="write" label="늘 허용 폴더 경로" placeholder="절대 경로 (예: D:/Exports)" /></AddForm>
          <p className="muted note">늘 허용 폴더의 파일은 어느 방에서든 대화에 보여 줄 때도 묻지 않아요. 지시 · 설정 · 실행으로 이어지는 파일은 이 안이어도 쓰지 않아요.</p>
          <More>{pathRule}</More>
        </>
      )}
    </Section>
  );
}

function Chrome({ data, setData, reload }: PartProps) {
  const save = useSave(reload);
  const [draft, setDraft] = useState<string | null>(null);
  const now = draft ?? data.chromeBrowser;
  const send = async () => { if (await save.run("ChromeBrowser", { deviceId: now })) { setData((d) => d && { ...d, chromeBrowser: now.trim() }); setDraft((d) => (d === draft ? null : d)); } }; // 저장하는 동안 이어 쓴 것은 남긴다
  return (
    <Section title="기본 Chrome 브라우저" save={save}>
      <p className="muted note">Chrome이 여러 개(프로필 등) 연결돼 있을 때 지휘자가 바로 고를 브라우저의 deviceId를 적어요. 비우면 실행마다 질문 카드로 물어요.</p>
      <More>앱 단계 방의 'Chrome 쓰기'를 켜면 지휘자가 Claude in Chrome 확장으로 로그인된 내 실제 Chrome을 써요. 이 앱 · 대시보드 주소는 열지 않아요. deviceId는 Chrome 쓰기 방에서 "연결된 Chrome 목록 보여 줘"라고 하면 지휘자가 알려 줘요.</More>
      <form className="add-form" onSubmit={(e) => { e.preventDefault(); void send(); }}>
        <input className="field mono grow" name="deviceId" aria-label="기본 Chrome 브라우저 deviceId" placeholder="비우면 질문 카드 (예: 7b91b95c-…)" maxLength={40} value={now} onChange={(e) => setDraft(e.target.value)} />
        {now !== data.chromeBrowser && <button type="submit" className="btn primary" disabled={save.busy}>저장</button>}
      </form>
    </Section>
  );
}

function Unity({ data, setData, reload }: PartProps) {
  const save = useSave(reload);
  const measure = (u: UnityRowJson, on: boolean) => {
    // 켜는 쪽만 확인 — 실측 전용이면 지휘자가 그 프로젝트에서 실험 · 되돌리기를 한다
    if (on && !confirm("실측 전용으로 바꿀까요?\n연결한 방의 지휘자가 이 프로젝트에서 위험 실측(실험 코드 실행 · 되돌리기)을 해요. 작업 프로젝트는 켜지 마세요.")) return;
    const unity = data.unity.map((x) => (x.name === u.name ? { ...x, measure: on } : x));
    void saveShown(save, setData, { unity: data.unity }, { unity }, "MeasureUnity", { name: u.name, on: String(on) });
  };
  return (
    <Section title="Unity 프로젝트" save={save}>
      <p className="muted note">명령 · 앱 단계 방의 곁칸 → 연결에서 골라요. {unityRule} Unity CLI: <span className="mono wrap">{data.unityCli ?? "찾지 못함 — 연결 탭의 경로에서 고를 수 있어요"}</span></p>
      {data.unityError && <Warn>unity-projects.json을 읽지 못해 더하기 · 지우기를 막았어요 (덮어쓰지 않음): {data.unityError}</Warn>}
      {data.unityWarnings.map((w) => <Warn key={w}>쓰지 않는 앱 항목 — {w}</Warn>)}
      {data.unity.length === 0 && <p className="muted note">아직 없어요.</p>}
      <ul className="set-rows">
        {data.unity.map((u) => (
          <li key={u.name} data-unity={u.name}>
            <Folder f={u} />
            <label className="toggle"><input type="checkbox" role="switch" className="switch" checked={u.measure} onChange={(e) => measure(u, e.target.checked)} /> 실측 전용</label>
            {!u.fromConfig && <button type="button" className="btn" disabled={save.busy || u.rooms > 0} title={u.rooms > 0 ? "이 프로젝트를 연결한 방(휴지통 포함)이 있어 뺄 수 없어요" : "목록에서 빼기"}
              onClick={() => { if (confirm("목록에서 뺄까요?\n프로젝트 파일은 지우지 않아요.")) void save.run("RemoveUnity", { name: u.name }); }}>빼기</button>}
          </li>
        ))}
      </ul>
      <AddForm save={save} handler="AddUnity" confirmText="연결한 방의 지휘자가 이 프로젝트 에디터를 묻지 않고 조작한다는 것을 알아요">
        <input className="field" name="name" aria-label="Unity 프로젝트 이름" placeholder="이름 (예: ToolCreate)" maxLength={40} required />
        <FolderField use="unity" label="Unity 프로젝트 경로" placeholder="프로젝트 폴더 (예: F:/AI/ToolCreate)" />
        <label className="check muted"><input type="checkbox" name="measure" value="true" /> 실측 전용</label>
      </AddForm>
    </Section>
  );
}

function Rooms({ data, setData, reload, go }: PartProps & { go: Go }) {
  const save = useSave(reload);
  return (
    <Section title="방 이름" save={save}>
      <p className="muted note">비우면 첫 말이 제목이 돼요. 방의 작업 폴더는 바꿀 수 없어요. 세션 기록이 폴더마다 저장돼서 새 방을 만들어야 해요.</p>
      {data.rooms.length === 0 && <p className="muted note">아직 방이 없어요.</p>}
      <ul className="set-rows">
        {data.rooms.map((r) => <RoomTitle key={r.id} r={r} busy={save.busy} go={go} onSave={async (title) => {
          const ok = await save.run("Rename", { id: r.id, title });
          if (ok) setData((d) => d && { ...d, rooms: d.rooms.map((x) => (x.id === r.id ? { ...x, title: title.trim() || null } : x)) });
          return ok;
        }} />)}
      </ul>
    </Section>
  );
}

function RoomTitle({ r, busy, onSave, go }: { r: RoomTitleJson; busy: boolean; onSave: (title: string) => Promise<boolean>; go: Go }) {
  const [draft, setDraft] = useState<string | null>(null);
  const now = draft ?? r.title ?? "";
  return (
    <li data-title={r.id}>
      <form onSubmit={(e) => { e.preventDefault(); void onSave(now).then((ok) => { if (ok) setDraft((d) => (d === draft ? null : d)); }); }}>
        <input className="field grow" name="title" aria-label={`${r.shown} 방 제목`} placeholder={r.shown} maxLength={200} value={now} onChange={(e) => setDraft(e.target.value)} />
        {now !== (r.title ?? "") && <button type="submit" className="btn primary" disabled={busy}>바꾸기</button>}
        <span className="muted note">{r.workspace} · {r.level}</span>
        <a href={roomPage(r.id)} onClick={inApp(go)}>열기</a>
      </form>
    </li>
  );
}
