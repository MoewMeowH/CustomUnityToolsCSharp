import { memo } from "react";
import type { BgTaskView, ChatJson, PersonJson, SubagentBubble, TaskEvent } from "../api-types";
import { CardView } from "../cards/ApprovalCard";
import type { Card } from "../cards/cards";
import { clock } from "../shared/format";
import { useAction } from "../shared/useAction";
import { displayText, relayName, type Kind, type LiveItem } from "./live";
import { LiveText } from "./LiveText";
import { Answers, Bubble, Chips, Files, Message, NarrationNote, OpenRoom, Relay } from "./Messages";

const nobody = (name: string, letter: string): PersonJson => ({ name, letter });
const dots = <span className="typing" role="img" aria-label="입력 중"><i /><i /><i /></span>;
export type People = Pick<ChatJson, "user" | "conductor" | "subagents"> | null;

interface Props { room: string; items: LiveItem[]; cards: Card[]; people: People; busy: boolean; typing: boolean; onClose: (id: string) => void }

/** 진행 중인 턴. 카드는 온 자리에, 자리가 없는 기다리는 카드(기록을 받는 사이에 온 것)는 맨 아래에 — 같은 key라 자리를 잡아도 쓰던 글이 남는다. */
export function LiveItems({ room, items, cards, people, busy, typing, onClose }: Props) {
  const placed = new Set(items.flatMap((i) => (i.kind === "card" ? [i.id] : [])));
  const list: LiveItem[] = [...items, ...cards.filter((c) => !c.done && !placed.has(c.id)).map((c): LiveItem => ({ kind: "card", id: c.id, open: true, key: `card:${c.id}` }))];
  const conductor = people?.conductor ?? nobody("지휘자", "C");
  return (
    <>
      {list.map((i) => {
        if (i.kind !== "card") return <Item key={i.key} i={i} room={room} people={people} open={busy && i === items.at(-1)} />;
        const card = cards.find((c) => c.id === i.id);
        if (!card) return null;
        const answers = card.done?.answers;
        return answers
          ? <Bubble key={i.key} cls="user answer" who={people?.user ?? nobody("나", "나")} note={<span className="detail">질문에 답함</span>} reply>
              <div className="body"><Answers list={card.question!.questions.map((q) => [q.question, answers[q.question]])} /></div>
            </Bubble>
          : <CardView key={i.key} room={room} card={card} onClose={onClose} />;
      })}
      {typing && <Bubble cls="conductor" who={conductor}>{dots}</Bubble>}
    </>
  );
}

/** open은 답하는 중인 턴의 마지막 칸. */
export const Item = memo(function Item({ i, room, people, open = false }: { i: LiveItem; room: string; people: People; open?: boolean }) {
  switch (i.kind) {
    case "user": {
      const relay = relayName(i.text);
      if (relay) return <Relay name={relay} cls={i.failed ? "failed" : ""}>{i.failed && <span className="when">보내지 못함</span>}<div className="body stream">{i.text}</div></Relay>;
      const who = people?.user ?? nobody("나", "나");
      return (
        <Bubble cls={i.failed ? "user failed" : "user pending"} who={who} note={i.failed && <span className="detail">보내지 못함</span>}>
          <div className="body stream">{displayText(i.text)}</div>
        </Bubble>
      );
    }
    case "talk": {
      const more = open && !i.narration; // 중간 설명은 한 번에 다 온다
      return (
        <Bubble cls={`conductor${i.narration ? " narration" : ""}${i.unsaved ? " unsaved" : ""}`} who={people?.conductor ?? nobody("지휘자", "C")} note={
          i.narration ? <NarrationNote /> : i.unsaved && <span className="detail" title="멈춘 턴의 글이라 새로 열면 사라져요">기록에 없음</span>
        }>
          {i.chips.length > 0 && <div className="chips"><Chips chips={i.chips} /></div>}
          {i.text && <LiveText room={room} text={i.text} open={more} />}
          {i.text && more && dots}
        </Bubble>
      );
    }
    case "run": return <Message m={i.run} room={room} />;
    case "files": return <Files id={i.key} who={people?.conductor ?? nobody("지휘자", "C")} at={i.shown.at} note={i.shown.note} files={i.shown.files} />;
    case "line": return <div className={i.warn ? "live-line denied" : "live-line"}>{i.text}{i.room && <> <OpenRoom id={i.room} /></>}</div>;
    case "task": return <TaskLine t={i.task} />;
    case "sub": return <SubBubble b={i.sub} who={people?.subagents[i.sub.agent ?? ""]} />;
    case "shell": return <ShellRun i={i} room={room} />;
    default: return null;
  }
});

const ended = (status: string | null | undefined) => (status === "completed" ? "끝" : `끝남(${status || "?"})`);

function TaskLine({ t }: { t: TaskEvent }) {
  const bash = t.kind === "local_bash"; // 지휘자의 백그라운드 명령
  const done = t.phase === "done";
  const state = done ? ended(t.status) : bash ? "실행 중" : `진행 중${t.toolUses ? ` · 도구 ${t.toolUses}` : ""}`;
  return (
    <div className={done && t.status !== "completed" ? "live-line denied" : "live-line"}>
      {bash ? "백그라운드 명령" : `서브에이전트 ${t.agent || "서브에이전트"}`}{t.description && `: ${t.description}`} — {state}
    </div>
  );
}

function SubBubble({ b, who }: { b: SubagentBubble; who?: PersonJson }) {
  const name = b.agent || "서브에이전트";
  const state = b.done ? ended(b.status) : `진행 중${b.toolUses ? ` · 도구 ${b.toolUses}` : ""}`;
  return (
    <Bubble cls={`subagent live-sub${b.done ? " sub-done" : ""}`} who={who ?? nobody(name, [...name][0]!.toUpperCase())}
      note={<><span className="detail">{b.title}</span><span className={b.done && b.status !== "completed" ? "detail warn" : "detail"}>{state}</span></>}>
      <div className="body stream">
        {b.done && b.summary ? b.summary
          : b.said.length > 0 ? b.said.map((s, n) => <div key={n} className={s.narration ? "sub-line narration" : "sub-line"}>{s.text}</div>)
          : !b.done && <span className="muted">작업 중…</span>}
      </div>
    </Bubble>
  );
}

/** 사용자가 '!'로 직접 돌리는 명령. 끝나면 결과가 지휘자에게 말로 간다. */
function ShellRun({ i, room }: { i: Kind<"shell">; room: string }) {
  const { busy, error, run } = useAction(room);
  return (
    <div className={i.state && !i.ok ? "shell-run failed-run" : "shell-run"}>
      <div className="shell-head">
        <code className="shell-cmd">! {i.command}</code>
        <span className="shell-state">{i.state ? `(${i.state}) → 지휘자에게 보냄` : "도는 중 · 직접 실행 (승인 없음)"}</span>
        {!i.state && <button type="button" className="btn" disabled={busy} onClick={() => void run("ShellStop")}>중지</button>}
      </div>
      {i.output && <pre className="shell-out" ref={(el) => { if (el) el.scrollTop = el.scrollHeight; }}>{i.output}</pre>}
      {error && <div className="error-line" role="alert">{error}</div>}
    </div>
  );
}

/** 답이 끝난 뒤에도 도는 백그라운드 작업. 정리 시각이 있는 동안 보인다 — 작업이 0개여도 지휘자가 이어 답하는 중일 수 있다. */
export function BackgroundLine({ room, bg }: { room: string; bg: { count: number; until: string; tasks: BgTaskView[] } }) {
  const { busy, error, run } = useAction(room);
  return (
    <div className="bg-wait" role="status">
      <span>
        {bg.count ? `백그라운드 작업 ${bg.count}개가 돌고 있어요. 그동안 말을 보낼 수 있고, 끝나면 지휘자가 이어 답해요` : "백그라운드 작업이 끝나 지휘자가 이어 답하는 중이에요"}
        {` — ${clock(bg.until)}까지 안 끝나면 정리해요`}
      </span>
      <button type="button" className="btn" disabled={busy} onClick={() => void run("WrapUp")}>지금 끝내기</button>
      {bg.tasks.map((t) => <BgTask key={t.id} room={room} t={t} />)}
      {error && <span className="error-line" role="alert">{error}</span>}
    </div>
  );
}

function BgTask({ room, t }: { room: string; t: BgTaskView }) {
  const { busy, error, run } = useAction(room);
  const kind = t.kind === "agent" ? `서브에이전트${t.agent ? ` ${t.agent}` : ""}` : t.kind === "command" ? (t.fromAgent ? "서브에이전트의 명령" : "명령") : `작업 (${t.kind})`;
  return (
    <div className="bg-task">
      <span className="cut">{kind}: {t.description || t.id} · {clock(t.since)}부터</span>
      <button type="button" className="btn" disabled={busy} onClick={() => void run("StopTask", { task: t.id })}>끝내기</button>
      {error && <span className="error-line" role="alert">{error}</span>}
    </div>
  );
}
