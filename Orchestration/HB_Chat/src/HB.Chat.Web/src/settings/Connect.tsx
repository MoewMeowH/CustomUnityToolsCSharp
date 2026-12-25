import { useEffect, useState } from "react";
import type { CliToolJson, ConnectJson } from "../api-types";
import { shortTime } from "../shared/format";
import { More } from "../shared/rules";
import { useJson } from "../shared/useRoomJson";
import { Agy } from "./Agy";
import { Mcp } from "./Mcp";
import { Paths } from "./Paths";
import { Loading, saveShown, Section, useSave, Warn, type SetData, type TabProps } from "./parts";

export function Connect({ active }: TabProps) {
  const { data, error, setData, reload } = useJson<ConnectJson>("/Settings?handler=ConnectJson", active, 0);
  // 앞서 띄운 올리기 · 시험 · 카나리가 도는 중이면 끝날 때까지 몇 초마다 다시 본다
  const running = !!data && (data.toolsBusy || data.cli.running || data.agy.busy);
  useEffect(() => {
    if (!active || !running) return;
    const timer = setInterval(reload, 5000);
    return () => clearInterval(timer);
  }, [active, running, reload]);
  if (!data) return <Loading error={error} onRetry={reload} />;
  return (
    <>
      <Loading has error={error} onRetry={reload} />
      <Tools data={data} reload={reload} />
      <Paths data={data} reload={reload} />
      <CliTest data={data} reload={reload} />
      <Agy agy={data.agy} reload={reload} />
      <Codex data={data} setData={setData} reload={reload} />
      <Mcp data={data} setData={setData} reload={reload} />
    </>
  );
}

function Tools({ data, reload }: { data: ConnectJson; reload: () => void }) {
  const save = useSave(reload);
  const [doing, setDoing] = useState<string | null>(null);
  const update = async (t: CliToolJson) => {
    // 설치는 공식 스크립트가 돈다 — 돌릴 명령을 먼저 보인다
    if (t.install && !confirm(`${t.label}를 설치할까요? 이 명령을 돌려요:\n\n${t.installText}`)) return;
    setDoing(t.name);
    await save.run("CliUpdate", { tool: t.name, install: String(t.install) });
    setDoing(null);
  };
  const check = async () => { setDoing("check"); await save.run("CliCheck"); setDoing(null); };
  const last = data.lastUpdate;
  const blocked = data.toolsBusy || save.busy;
  return (
    <Section id="cli-tools" title="CLI 도구" save={save}>
      <p className="muted note">이 앱이 쓰는 명령줄 도구의 버전을 확인하고 올려요. 올리기 · 설치는 도는 방이 없을 때만 돼요 (최대 5분).</p>
      <More>없는 도구는 공식 방법으로 설치해요. claude를 올리면 아래 카드 자가 시험으로 확인하세요. agy는 백그라운드에서 스스로 올라가요 — 판이 바뀌면 아래 agy 절에서 카나리를 다시 돌려야 agy가 열려요.</More>
      <ul className="set-rows">
        {data.tools.map((t) => {
          const same = !!t.installed && t.installed === t.latest;
          return (
            <li key={t.name} data-tool={t.name}>
              <div className="grow">
                <b>{t.label}</b> <span className="note">설치 {t.installed ?? "—"} · 최신 {t.latest ?? "—"}{t.name === "claude" && t.latest && " (npm 기준)"}</span> {t.canaryAgain && <span className="badge warn" title="agy 절에서 카나리를 다시 돌리세요">카나리 다시</span>}
                <div className="mono muted wrap">{t.exe ?? "찾지 못함"}</div>
              </div>
              {t.whyNot ? <span className="muted note">{t.whyNot}</span>
                : <button type="button" className="btn" disabled={blocked || (!t.install && same)} onClick={() => void update(t)}>{doing === t.name ? `${t.install ? "설치하는" : "올리는"} 중… (최대 5분)` : t.install ? "설치" : same ? "최신" : "올리기"}</button>}
            </li>
          );
        })}
      </ul>
      {last && <p className="muted note">마지막 {last.install ? "설치" : "올리기"} {shortTime(last.at)} · {last.label} · {last.before ?? "?"} → {last.after ?? "?"} · {last.ok ? "성공" : "실패"}</p>}
      {last?.output && <details key={last.at} open={!last.ok}><summary className="muted note">출력</summary><pre className="out">{last.output}</pre></details>}
      <p><button type="button" className="btn" disabled={blocked} onClick={() => void check()}>{doing === "check" ? "확인 중…" : "버전 확인"}</button>{data.toolsCheckedAt && <span className="muted note"> 마지막 확인 {shortTime(data.toolsCheckedAt)}</span>}</p>
    </Section>
  );
}

function CliTest({ data: { cli }, reload }: { data: ConnectJson; reload: () => void }) {
  const save = useSave(reload);
  const test = cli.lastTest;
  const running = save.busy || cli.running;
  return (
    <Section id="cli" title="claude CLI · 카드 자가 시험" warn={cli.needsCheck} save={save}>
      <p className="muted note">승인 · 질문 카드는 claude CLI의 제어 요청 모양에 기대요. CLI가 바뀌면 자가 시험으로 확인하세요 — 임시 폴더에서 haiku로 짧은 턴 하나를 돌려 앱이 카드에 자동으로 답해요 (토큰 조금).</p>
      <p>지금 본 판 <b>{cli.seen ?? "아직 모름"}</b> · 확인한 판 <b>{cli.checked ?? "없음"}</b>{cli.checkedAt && ` (${shortTime(cli.checkedAt)})`} {cli.needsCheck && <span className="badge warn">확인 필요</span>}</p>
      {test && (
        <>
          <p className="muted note">마지막 자가 시험 {shortTime(test.at)} · 판 {test.version ?? "?"} · {test.passed ? "통과" : "통과 못 함"}{test.error && ` — ${test.error}`}</p>
          <ul className="cli-steps">{test.steps.map((s) => <li key={s.name} className={s.state === "통과" ? "ok" : s.state === "실패" ? "err" : "warn-text"}>{s.name}: {s.state}{s.detail && ` — ${s.detail}`}</li>)}</ul>
        </>
      )}
      <p><button type="button" className="btn" disabled={running} onClick={() => void save.run("CliSelfTest")}>{running ? "시험 중… (최대 2분)" : "카드 자가 시험"}</button></p>
    </Section>
  );
}

function Codex({ data, setData, reload }: { data: ConnectJson; setData: SetData<ConnectJson>; reload: () => void }) {
  const save = useSave(reload);
  const toggle = (name: string, on: boolean) => {
    // 켜는 쪽만 확인 — 한 번 누르면 바로 저장된다
    if (on && !confirm(`"${name}" 폴더에서 Codex 방을 만들 수 있게 할까요?\nCodex는 어느 단계든 디스크 전체를 읽을 수 있어요. 작업 폴더 밖 파일도 읽어 OpenAI로 보낼 수 있어요.`)) return;
    const codexFolders = data.codexFolders.map((f) => (f.name === name ? { ...f, on } : f));
    void saveShown(save, setData, { codexFolders: data.codexFolders }, { codexFolders }, "CodexWorkspaces", { names: codexFolders.filter((f) => f.on).map((f) => f.name) });
  };
  return (
    <Section title="Codex" save={save}>
      <p className="muted note">Codex 방을 만들 작업 폴더를 골라요. <b>Codex는 어느 단계든 디스크 전체를 읽고, 작업 폴더 밖 파일도 OpenAI로 보낼 수 있어요.</b> 사내 자료가 있는 PC에서는 켜지 마세요.</p>
      <More>Codex 방은 OpenAI Codex CLI가 지휘하고, ChatGPT 로그인(터미널에서 <code>codex login</code>)으로 돌아요. 처음에는 고른 폴더가 없어요.</More>
      {data.codexError && <Warn>{data.codexError}</Warn>}
      <p className="muted note wrap">실행 파일: {data.codexExe ?? "찾지 못함 — npm i -g @openai/codex (또는 위 '경로'에서 고르기)"} · 모델: {data.codexModels.join(", ") || "목록 없음 (Codex 기본만)"}</p>
      <div className="pills">{data.codexFolders.map((f) => <label key={f.name} className="toggle"><input type="checkbox" role="switch" className="switch" name="names" value={f.name} checked={f.on} onChange={(e) => toggle(f.name, e.target.checked)} /> {f.name}</label>)}</div>
    </Section>
  );
}
