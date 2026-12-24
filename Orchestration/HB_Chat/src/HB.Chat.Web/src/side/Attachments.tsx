import { useState } from "react";
import type { AttachmentsJson } from "../api-types";
import { roomUrl } from "../shared/api";
import { fileSize, shortTime } from "../shared/format";
import { Shot } from "../shared/Shot";
import { useRoomJson } from "../shared/useRoomJson";
import type { TabProps } from "./Runs";

/** 이 방에 올린 첨부. 그림은 화면 위에 크게, 그 밖은 내려받기 링크. */
export function Attachments({ room, shown, refresh }: TabProps) {
  const { data, error } = useRoomJson<AttachmentsJson>(room, "AttachmentsJson", shown, refresh);
  const [shot, setShot] = useState<string | null>(null);
  const url = (name: string) => roomUrl(room, `Attachment&name=${encodeURIComponent(name)}`);
  return (
    <div className="scroll">
      {error && <p className="error-line" role="alert">첨부 목록을 받지 못했습니다 — {error}</p>}
      {!data && !error && <p className="muted">받는 중…</p>}
      {data?.files.length === 0 && <p className="muted">이 방에 올린 첨부가 없습니다.</p>}
      <ul className="rows">
        {data?.files.map((f) => (
          <li key={f.name}>
            <a href={url(f.name)} target="_blank" rel="noopener" onClick={f.image ? (e) => { e.preventDefault(); setShot(f.name); } : undefined}>{f.name}</a>
            <span className="muted">{fileSize(f.bytes)} · {shortTime(f.at)}</span>
          </li>
        ))}
      </ul>
      {data?.more && <p className="muted">최근 {data.max}개만 보입니다.</p>}
      {shot !== null && <Shot src={url(shot)} label={`첨부 그림 ${shot}`} onClose={() => setShot(null)} />}
    </div>
  );
}
