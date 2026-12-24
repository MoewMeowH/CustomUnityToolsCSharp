import type { ReactNode } from "react";
import type { RoomOpenCard } from "../api-types";
import { useDraft } from "./drafts";
import { DenyBox, ErrorLine, Frame, useAnswer } from "./Frame";

const levelNames: Record<string, string> = { read: "읽기", command: "명령", app: "앱" };
const levelName = (level: string) => levelNames[level] ?? level;

/** 지휘자가 새 방을 열겠다는 요청. 값을 고쳐 허용할 수 있고, 이 방보다 넓은 권한이면 경고한다. */
export function RoomOpenCardView({ room, id, expires, r, onClose }: { room: string; id: string; expires: string; r: RoomOpenCard; onClose: (id: string) => void }) {
  const { locked, error, allow, deny } = useAnswer(room, id, onClose);
  const [v, setV] = useDraft(id, "room", () => ({ workspace: r.workspace, level: r.level, model: r.model, title: r.title ?? "", prompt: r.prompt, sub: r.sub, worktree: r.worktree, effort: r.effort }));
  const change = (part: Partial<typeof v>) => setV({ ...v, ...part });
  const lines = v.prompt.split("\n").length;
  const higher = r.levels.indexOf(v.level) > r.levels.indexOf(r.fromLevel);
  const long = lines > 30 || v.prompt.length > 3000;
  return (
    <Frame id={id} title="새 방 열기 요청" expires={expires}>
      <div className="desc">허용하면 새 방이 아래 첫 말로 바로 시작하고, 이 방에는 [열기] 줄이 남습니다. 새 방은 이 대화를 모릅니다 — 첫 말이 인계의 전부입니다.</div>
      {r.note && <div className="warn-line">{r.note}</div>}
      <fieldset className="room-fields" disabled={locked}>
        <Field label="작업 폴더"><Select values={r.workspaces} value={v.workspace} onChange={(workspace) => change({ workspace })} /></Field>
        {r.fromWorkspace && v.workspace !== r.fromWorkspace && <div className="warn-line">이 방({r.fromWorkspace})과 다른 작업 폴더입니다 — 새 방은 그 폴더에서 일합니다.</div>}
        <Field label="권한 단계"><Select values={r.levels} value={v.level} name={levelName} onChange={(level) => change({ level })} /></Field>
        {higher && (
          <div className="warn-line">이 방({levelName(r.fromLevel)})보다 높은 단계입니다 — {v.sub ? "하위 방은 이렇게 열 수 없습니다. 단계를 낮추거나 하위 방을 끄세요." : "새 방에서 지휘자가 더 많은 일을 묻지 않고 합니다."}</div>
        )}
        <Field label="모델"><Select values={r.models} value={v.model} onChange={(model) => change({ model })} /></Field>
        <Field label="추론 강도"><Select values={["", ...r.efforts]} value={v.effort} name={(e) => e || "기본"} onChange={(effort) => change({ effort })} /></Field>
        <label className="opt"><input type="checkbox" checked={v.sub} onChange={(e) => change({ sub: e.target.checked })} />하위 방</label>
        {v.sub && <div className="desc">끝나거나 막히면 이 방에 보고가 오고, 그때 이 방 지휘자가 이어서 일합니다. 승인 카드는 그 방에서 직접 답합니다.</div>}
        <label className="opt"><input type="checkbox" checked={v.worktree} onChange={(e) => change({ worktree: e.target.checked })} />워크트리</label>
        {v.worktree && (
          <div className="desc">
            {r.fromBranch ? `이 방 브랜치(${r.fromBranch})가 아니라 원래 폴더의 지금 커밋에서` : "작업 폴더의 지금 커밋에서"} 새 브랜치로 갈라집니다. 커밋하지 않은 변경은 따라가지 않습니다.
          </div>
        )}
        <Field label="제목"><input className="field" type="text" maxLength={200} placeholder="비우면 첫 말로" value={v.title} onChange={(e) => change({ title: e.target.value })} /></Field>
        <Field label="첫 말"><textarea className="field" rows={5} value={v.prompt} onChange={(e) => change({ prompt: e.target.value })} /></Field>
      </fieldset>
      <div className={long ? "warn-line" : "desc"}>
        {v.prompt.length.toLocaleString()}자 · {lines.toLocaleString()}줄{long && " — 길어요. 끝까지 읽어 본 뒤 허용하세요 (새 방에서는 이 글이 사용자 말로 읽힙니다)."}
      </div>
      <ErrorLine text={error} />
      <div className="acts">
        <button type="button" className="btn primary" disabled={locked || (v.sub && higher)} onClick={() => allow("allow", { room: JSON.stringify({ ...v, title: v.title.trim() || null }) })}>허용</button>
        <DenyBox id={id} locked={locked} onDeny={deny} />
      </div>
    </Frame>
  );
}

const Field = ({ label, children }: { label: string; children: ReactNode }) => <label className="room-field"><span className="muted">{label}</span>{children}</label>;

/** 목록에 없는 값도 그대로 보인다 — 안 그러면 보이는 값(첫 항목)과 보내는 값이 달라진다. */
function Select({ values, value, name = (v) => v, onChange }: { values: string[]; value: string; name?: (v: string) => string; onChange: (v: string) => void }) {
  return (
    <select className="field" value={value} onChange={(e) => onChange(e.target.value)}>
      {(values.includes(value) ? values : [value, ...values]).map((v) => <option key={v} value={v}>{name(v)}</option>)}
    </select>
  );
}
