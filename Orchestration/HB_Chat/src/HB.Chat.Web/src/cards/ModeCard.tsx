import type { ModeCard } from "../api-types";
import { useDraft } from "./drafts";
import { DenyBox, ErrorLine, Frame, useAnswer } from "./Frame";
import { firstValue, modeFields, ModeRows } from "./ModeRows";

const MaxFiles = 12;

/** 지휘자의 외부 에이전트 요청. 모드 · 요청 글은 바꾸지 않는다 — 지휘자가 준비한 입력과 어긋나지 않게. */
export function ModeCardView({ room, id, expires, m, onClose }: { room: string; id: string; expires: string; m: ModeCard; onClose: (id: string) => void }) {
  const { locked, error, allow, deny } = useAnswer(room, id, onClose);
  const [value, setValue] = useDraft(id, "mode", () => firstValue(m.rows, m.call));
  const more = m.files.length - MaxFiles;
  return (
    <Frame id={id} title={`외부 에이전트 요청 · ${m.mode}`} expires={expires}>
      {m.description && <div className="desc">{m.description}</div>}
      {m.reason && <div className="desc">Claude 이유: {m.reason}</div>}
      <details>
        <summary className="muted">요청 글 {m.inputChars.toLocaleString()}자{m.inputCut && ` (앞 ${m.inputHeadLimit.toLocaleString()}자만 보임)`}</summary>
        <div className="approve-cmd" tabIndex={0}>{m.inputHead}</div>
      </details>
      {m.files.length > 0 && <div className="desc">보낼 파일: {m.files.slice(0, MaxFiles).join(", ")}{more > 0 && ` 외 ${more}개`}</div>}
      {m.images > 0 && <div className="desc">그림 {m.images}장</div>}
      {m.followUp && <div className="desc">자료 보충 재질문 — 원래 단계의 에이전트 · 강도로 보냅니다.</div>}
      {m.error && <div className="warn-line">{m.error}</div>}
      {m.prefilled && <div className="desc">요청 창에서 고른 값으로 채웠습니다.</div>}
      {m.rows.length > 0 && <ModeRows choices={m} value={value} disabled={locked} onChange={setValue} />}
      <ErrorLine text={error} />
      <div className="acts">
        <button type="button" className="btn primary" disabled={locked} onClick={() => allow("allow", m.rows.length > 0 ? modeFields(m, value) : {})}>허용</button>
        <DenyBox id={id} locked={locked} onDeny={deny} />
      </div>
    </Frame>
  );
}
