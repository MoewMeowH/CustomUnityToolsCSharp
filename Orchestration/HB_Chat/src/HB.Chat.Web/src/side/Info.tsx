import { useState, type ReactNode } from "react";
import type { OptionJson, RoomInfoJson } from "../api-types";
import { errorText, HttpError, post } from "../shared/api";
import { longTime, shortTime, tokens } from "../shared/format";
import type { useRoomJson } from "../shared/useRoomJson";
import { LevelHelp } from "../shared/rules";
import type { AskRest } from "./live";

type InfoState = ReturnType<typeof useRoomJson<RoomInfoJson>>;
/** 저장한 값을 먼저 보인다 — 새 정보가 올 때까지 옛 값으로 튀지 않게. */
type Patch = (saved: Partial<RoomInfoJson>) => void;

export function Info({ room, info: { data, error, setData, reload }, askRest }: { room: string; info: InfoState; askRest: AskRest }) {
  const patch: Patch = (saved) => setData((d) => d && { ...d, ...saved });
  return (
    <div className="scroll">
      {error && <p className="error-line" role="alert">방 정보를 받지 못했어요 — {error}</p>}
      {!data && !error && <p className="muted">받는 중…</p>}
      {data && (
        <>
          <Rename room={room} info={data} patch={patch} onSaved={reload} />
          <Settings room={room} info={data} askRest={askRest} patch={patch} onSaved={reload} />
          <Facts room={room} info={data} patch={patch} onSaved={reload} />
          {data.memo && data.memoAt && (
            <div className="memo">
              <p className="muted">방 메모 — 지휘자가 적음 · {shortTime(data.memoAt)}</p>
              <pre>{data.memo}</pre>
            </div>
          )}
        </>
      )}
    </div>
  );
}

/** 저장 한 번: 도는 동안 busy, 실패하면 글. */
function useSave(onSaved: () => void) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const save = async (work: () => Promise<unknown>) => {
    setBusy(true);
    setError(null);
    try {
      await work();
      onSaved();
    } catch (e) {
      setError(errorText(e));
      if (e instanceof HttpError && e.status === 409) onSaved(); // 다른 곳에서 바뀌었다 — 지금 값을 다시 보인다
    } finally {
      setBusy(false);
    }
  };
  return { busy, error, save };
}

function Rename({ room, info, patch, onSaved }: { room: string; info: RoomInfoJson; patch: Patch; onSaved: () => void }) {
  const [title, setTitle] = useState<string | null>(null); // 고치는 중인 글
  const { busy, error, save } = useSave(onSaved);
  const submit = () => save(async () => {
    const next = title ?? "";
    await post(room, "Rename", { title: next });
    patch({ title: next.trim() || null });
    setTitle(null);
  });
  return (
    <form className="side-form" onSubmit={(e) => { e.preventDefault(); void submit(); }}>
      <label><span>제목</span><input className="field" name="title" maxLength={200} readOnly={busy} value={title ?? info.title ?? ""} placeholder={`비우면 첫 말 (${info.firstWords})`} onChange={(e) => setTitle(e.target.value)} /></label>
      <button type="submit" className="btn" disabled={busy || title === null}>제목 바꾸기</button>
      {error && <p className="error-line" role="alert">{error}</p>}
    </form>
  );
}

const Options = ({ list }: { list: OptionJson[] }) => list.map((o) => <option key={o.value} value={o.value} disabled={o.disabled}>{o.label}</option>);

/** 모델 · 강도 · 권한. 고르기만 한 값은 정보를 다시 받아도 남는다 — 단 권한은 그사이 다른 곳에서 바뀌었으면 버린다 (방금 내린 단계를 모르고 올리지 않게). */
function Settings({ room, info, askRest, patch, onSaved }: { room: string; info: RoomInfoJson; askRest: AskRest; patch: Patch; onSaved: () => void }) {
  const [draft, setDraft] = useState<{ model?: string; effort?: string; level?: string; from?: string }>({});
  const { busy, error, save } = useSave(onSaved);
  const model = draft.model ?? info.model;
  const effort = draft.effort ?? info.effort;
  const level = draft.level !== undefined && draft.from === info.level ? draft.level : info.level;
  const changed = model !== info.model || effort !== info.effort || level !== info.level;
  const submit = () => {
    const endRest = level === info.level ? async () => {} : askRest();
    if (!endRest) { setDraft((d) => ({ ...d, level: undefined })); return; } // 취소 — 적용된 것처럼 보이지 않게
    void save(async () => {
      await post(room, "Settings", { model, effort, level, expectedLevel: info.level });
      patch({ model, effort, level });
      setDraft({});
      onSaved(); // 아래가 실패해도 설정은 이미 바뀌었다
      await endRest();
    });
  };
  return (
    <form className="side-form" onSubmit={(e) => { e.preventDefault(); submit(); }}>
      <label><span>모델</span><select className="field" name="model" value={model} disabled={busy} onChange={(e) => setDraft((d) => ({ ...d, model: e.target.value }))}><Options list={info.models} /></select></label>
      <label><span>추론 강도</span><select className="field" name="effort" value={effort} disabled={busy} onChange={(e) => setDraft((d) => ({ ...d, effort: e.target.value }))}><Options list={info.efforts} /></select></label>
      <label><span>권한</span>
        <select className="field" name="level" value={level} disabled={busy} onChange={(e) => setDraft((d) => ({ ...d, level: e.target.value, from: info.level }))}>
          {info.levels.map((l) => <option key={l.value} value={l.value}>{l.label}</option>)}
        </select>
      </label>
      <LevelHelp level={info.levels.find((l) => l.value === level)} />
      <button type="submit" className="btn" disabled={busy || !changed}>설정 바꾸기</button>
      {error && <p className="error-line" role="alert">{error}</p>}
      <p className="muted note">다음 말부터 적용돼요. 명령 아래로 내리면 돌던 명령이 바로 거절되고, 앱에서 내리면 지금 턴이 멈춰요.</p>
    </form>
  );
}

function Facts({ room, info, patch, onSaved }: { room: string; info: RoomInfoJson; patch: Patch; onSaved: () => void }) {
  const { busy, error, save } = useSave(onSaved);
  return (
    <dl className="facts">
      <Fact name="작업 폴더">{info.workspace} <span className="mono muted">{info.folder ?? "(허용 목록에 없음)"}</span></Fact>
      {info.branch && <Fact name="워크트리" title={`시작: ${info.branchFrom} · git 밖 설정은 실행 전에 원래 폴더에서 복사해요`}><span className="mono">{info.branch}</span></Fact>}
      {info.codex ? (
        <>
          <Fact name="Codex 대화" title="다음 말이 이어 갈 Codex 스레드 (/clear는 새 방)"><span className="mono">{info.session ?? "첫 말 뒤에 생겨요"}</span></Fact>
          <Fact name="토큰" title="이 방 누적 토큰 (ChatGPT 구독이라 비용 대신)">입력 {tokens(info.inputTokens)} · 출력 {tokens(info.outputTokens)}</Fact>
        </>
      ) : (
        <>
          <Fact name="세션" title="HB Chat 전용 세션 — Claude 앱 · CLI에서 이어 쓰지 마세요"><span className="mono">{info.session}</span></Fact>
          <Fact name="컨텍스트">{info.contextTokens == null ? "—" : tokens(info.contextTokens)}{info.contextTokens != null && !!info.contextWindow && ` / ${tokens(info.contextWindow)}`}</Fact>
          <Fact name="비용" title="이 방 누적 예상 비용 (claude 추정)">{info.costUsd == null ? "—" : `≈$${info.costUsd.toFixed(3)}`}</Fact>
        </>
      )}
      <Fact name="만든 때">{longTime(info.createdAt)}</Fact>
      <Fact name="마지막 실행">{info.lastRunAt ? longTime(info.lastRunAt) : "—"}</Fact>
      {info.packs.length > 0 && (
        <Fact name="스티커 팩">
          <select className="field" name="pack" aria-label="스티커 팩" value={info.pack} disabled={busy} onChange={(e) => { const pack = e.target.value; void save(async () => { await post(room, "StickerPack", { pack }); patch({ pack }); }); }}><Options list={info.packs} /></select>
          {error && <p className="error-line" role="alert">{error}</p>}
        </Fact>
      )}
      {info.allowsAgents && <Fact name="서브에이전트">{info.agents?.length ? info.agents.join(" · ") : "이 방이 한 번 돈 뒤에 보여요"} <span className="muted">(이 방 권한 안에서만)</span></Fact>}
      {!info.allowsAgents && !info.codex && info.level === "Command" && <Fact name="서브에이전트"><span className="muted">명령 방에서는 쓰지 않아요 — 에이전트가 명령 승인을 건너뛸 수 있어서예요 (읽기 · 앱 방에서 써요).</span></Fact>}
      {info.dashboard && <Fact name="대시보드"><a href={info.dashboard} target="_blank" rel="noopener">채팅방 열기</a></Fact>}
    </dl>
  );
}

const Fact = ({ name, title, children }: { name: string; title?: string; children: ReactNode }) => <><dt>{name}</dt><dd title={title}>{children}</dd></>;
