import { memo, useState, type ReactNode } from "react";
import type { ChipJson, MessageJson, PersonJson, ShownFileView } from "../api-types";
import { roomUrl } from "../shared/api";
import { clock, fileSize, fullTime } from "../shared/format";
import { mini, roomPage } from "../shared/nav";
import { Html } from "./Body";
import { hideTags, relayName } from "./live";
import { ConductorBody } from "./RunCmd";

export function Avatar({ who }: { who: PersonJson }) {
  return (
    <span className="avatar" title={who.source ?? undefined} style={who.color && !who.image ? { background: who.color } : undefined}>
      {who.image && <img src={who.image} alt="" />}
      <span className="avatar-letter">{who.letter}</span>
    </span>
  );
}

export const Chips = ({ chips }: { chips: ChipJson[] }) => chips.map((c, i) => (
  <span key={i} className={c.count === 0 ? "chip older-chips" : "chip"}>{c.count > 1 ? `${c.label} ×${c.count}` : c.label}</span>
));

interface BubbleProps { cls: string; id?: string; who: PersonJson; name?: string; note?: ReactNode; at?: string | null; line?: number | null; reply?: boolean; raw?: string | null; link?: string | null; children: ReactNode }

/** 말풍선 틀: 아바타 · 이름 줄 · 내용. data-line은 세션 기록에 자기 줄이 있는 말에만 단다 (검색 결과로 갈 자리). 줄이 없는 질문 답은 id(data-key)로 간다. */
export function Bubble({ cls, id, who, name, note, at, line, reply, raw, link, children }: BubbleProps) {
  return (
    <div className={`msg ${cls}`} data-line={line ?? undefined} data-key={id}>
      <Avatar who={who} />
      <div className="bubble">
        <div className="who">
          <b title={who.source ?? undefined}>{name ?? who.name}</b>
          {note}
          {at && <span className="when">{fullTime(at)}</span>}
          {link && <a href={link} target="_blank" rel="noopener" title="호출 상세 (대시보드)">호출 상세</a>}
          {reply && <ReplyButton />}
          {raw && <CopyRaw raw={raw} />}
        </div>
        {children}
      </div>
    </div>
  );
}

/** 누르기는 대화 칸이 받는다. */
const ReplyButton = () => <button type="button" className="reply" title="이 말에 답장 (인용)">답장</button>;

/** 원문 Markdown 복사 (화면 글자가 아니다). 스티커 태그는 앱 표시라 뺀다. */
function CopyRaw({ raw }: { raw: string }) {
  const [copied, setCopied] = useState(false);
  const copy = () => void navigator.clipboard.writeText(hideTags(raw).trim()).then(() => {
    setCopied(true);
    setTimeout(() => setCopied(false), 1500);
  }, () => { /* 복사 권한이 없으면 표시가 바뀌지 않는다 */ });
  return <button type="button" className="copy-raw" title="이 말의 원문(Markdown) 복사" onClick={copy}>{copied ? "복사됨" : "복사"}</button>;
}

/** 다른 방의 글을 앱이 전한 것. 첫 줄이 누구의 글인지 말한다. */
export const Relay = ({ name, cls = "", at, line, reply, children }: { name: string; cls?: string; at?: string | null; line?: number | null; reply?: boolean; children: ReactNode }) => (
  <div className={`relay ${cls}`} role="note" aria-label={name} tabIndex={0} data-line={line ?? undefined}>{at && <span className="when">{fullTime(at)}</span>}{reply && <ReplyButton />}{children}</div>
);

export const NarrationNote = () => <span className="detail" title="중간 글을 요약한 것이라 지휘자 원문이 아니에요">요약</span>;

/** 가운데 작은 줄. */
function Line({ m, cls = "", id, children }: { m: MessageJson; cls?: string; id?: string; children: ReactNode }) {
  return <div className={`system ${cls}`} data-key={id}>{children}{m.at && <span className="when">{clock(m.at)}</span>}</div>;
}

const Long = ({ m, label }: { m: MessageJson; label: string }) => m.fold
  ? <details className="long"><summary>{label} 펼치기 ({m.chars.toLocaleString()}자)</summary><Html className="body" html={m.html ?? ""} /></details>
  : <Html className="body" html={m.html ?? ""} />;

/** 긴 이름은 앞쪽만 줄인다 — 확장자는 늘 보이게 (받기 전에 무슨 파일인지 알게). */
function FileName({ name }: { name: string }) {
  const [, stem, ext] = /^(.+)(\.[^.\s]{1,16})$/.exec(name) ?? [];
  return stem ? <span className="shown-name"><span className="cut">{stem}</span>{ext}</span> : <span className="cut">{name}</span>;
}

/** 지휘자가 보여 준 파일: 그림은 바로, 나머지(열리지 않는 그림도)는 내려받기 단추로. 주소가 없으면 자리를 비우려고 사본을 지운 것. */
export function Files({ id, who, at, note, files }: { id: string; who: PersonJson; at?: string | null; note?: string | null; files: ShownFileView[] }) {
  const [broken, setBroken] = useState<string[]>([]);
  const isPic = (f: ShownFileView) => f.image && f.url && !broken.includes(f.url);
  const pics = files.filter(isPic), rest = files.filter((f) => !isPic(f));
  return (
    <Bubble cls="conductor files" id={id} who={who} at={at}>
      {note && <div className="body stream">{note}</div>}
      {pics.length > 0 && <div className="shown-pics">{pics.map((f) => <a key={f.url} className="shown-pic" href={f.url!} title={`${f.name} (${fileSize(f.bytes)}) — 크게 보기`}><img src={f.url!} alt={f.name} loading="lazy" onError={() => setBroken((b) => [...b, f.url!])} /><span className="cut">{f.name}</span></a>)}</div>}
      {rest.length > 0 && (
        <div className="shown-files">
          {rest.map((f, i) => f.url
            ? <a key={i} className="btn" href={f.url} download={f.name} title={`${f.name} 내려받기`}><FileName name={f.name} /> <span className="muted">{fileSize(f.bytes)}</span></a>
            : <span key={i} className="muted" title="방에 모인 사본이 많아 오래된 것부터 지웠어요">{f.name} — 지워진 파일</span>)}
        </div>
      )}
    </Bubble>
  );
}

/** 세션 기록의 한 줄. 누르기(답장 · 복사 · 그림 · 방 열기)는 대화 칸이 한곳에서 받는다. */
export const Message = memo(function Message({ m, room }: { m: MessageJson; room: string }) {
  switch (m.kind) {
    case "tools": return <div className="tools"><Chips chips={m.chips ?? []} /></div>;
    case "stopped": return <div className="system" data-line={m.line}><span>중지된 턴</span>{m.at && <span className="when">{clock(m.at)}</span>}</div>;
    case "system": return <div className="system" data-line={m.line}><Html className="body" html={m.html ?? ""} />{m.at && <span className="when">{clock(m.at)}</span>}</div>;
    case "run-start":
      return (
        <Line m={m} cls="run-start" id={m.key}>
          <Html className="body" html={m.html ?? ""} /><span>{m.detail}</span>
          {!mini && <button type="button" className="link" data-run={m.run}>나란히 비교 보기</button>}
          {m.link && <a href={m.link} target="_blank" rel="noopener">호출 상세</a>}
        </Line>
      );
    case "declined": return <Line m={m}><span title={m.detail ?? undefined}>질문에 답하지 않음 — {m.text}</span></Line>;
    case "note": {
      const shot = m.shot && roomUrl(room, `Shot&name=${encodeURIComponent(m.shot)}`);
      return (
        <Line m={m} cls={m.failed ? "note denied" : "note"}>
          <span className="body">{m.text}</span>
          {m.room && <OpenRoom id={m.room} />}
          {shot && <a className="note-shot" href={shot}><img src={shot} alt="지휘자 브라우저 스크린샷" loading="lazy" /></a>}
        </Line>
      );
    }
    case "files": return <Files id={m.key} who={m.who!} at={m.at} note={m.text} files={m.files ?? []} />;
    case "answer":
      return (
        <Bubble cls="user answer" id={m.key} who={m.who!} note={<span className="detail">질문에 답함</span>} at={m.at} reply
          raw={(m.answers ?? []).map((a) => `${a.question}\n${a.answer ?? "(답 글을 읽지 못함)"}`).join("\n\n")}>
          <div className="body"><Answers list={(m.answers ?? []).map((a) => [a.question, a.answer ?? "(답 글을 읽지 못함)"])} /></div>
        </Bubble>
      );
    case "run":
      return (
        <Bubble cls={`${m.class}${m.failed ? " error" : ""}`} who={m.who!} note={<span className="detail">{m.detail}</span>} at={m.at} link={m.link} raw={m.raw}>
          <Long m={m} label="응답" />
          {m.sticker && <Html className="sticker-box" html={m.sticker} />}
        </Bubble>
      );
    case "subagent":
      return (
        <Bubble cls={m.interim ? "subagent interim" : "subagent"} who={m.who!} at={m.at} line={m.line} raw={m.raw} note={
          <>
            <span className="detail">{m.detail}</span>
            {m.interim && <span className="detail" title="백그라운드 작업이 남은 보고예요. 끝나면 또 올 수 있어요">중간 보고</span>}
          </>
        }>
          <Long m={m} label="답" />
        </Bubble>
      );
    default: {
      const relay = m.kind === "user" && relayName(m.head);
      if (relay) return <Relay name={relay} at={m.at} line={m.line} reply><Html className="body" html={m.html ?? ""} /></Relay>;
      return (
        <Bubble cls={`${m.kind}${m.narration ? " narration" : ""}`} who={m.who!} at={m.at} line={m.line} note={m.narration && <NarrationNote />} reply raw={m.raw}>
          {m.chips && <div className="chips"><Chips chips={m.chips} /></div>}
          {m.kind === "conductor" && !m.narration ? <ConductorBody html={m.html ?? ""} /> : <Html className="body" html={m.html ?? ""} />}
        </Bubble>
      );
    }
  }
});

export const Answers = ({ list }: { list: [string, string | undefined][] }) => list.map(([q, a]) => (
  <div key={q}><div className="answer-q">{q}</div><div className="answer-a">{a}</div></div>
));

export const OpenRoom = ({ id }: { id: string }) => <a className="note-room" href={roomPage(id)} data-open={id}>열기</a>;
