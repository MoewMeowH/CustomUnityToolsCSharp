import { useState } from "react";
import type { AgyJson } from "../api-types";
import { CopyButton } from "../shared/CopyButton";
import { shortTime } from "../shared/format";
import { More } from "../shared/rules";
import { Section, useSave, Warn } from "./parts";

export function Agy({ agy, reload }: { agy: AgyJson; reload: () => void }) {
  const save = useSave(reload);
  const canary = useSave(reload);
  const warn = agy.enabled && (agy.problems.length > 0 || (!!agy.version && !agy.verified) || !!agy.relayProblem);
  return (
    <Section id="agy" title="agy (Antigravity CLI)" warn={warn} save={save}>
      <p className="muted note">요청 · 코드 사본을 agy에 주고 답을 받아요. <b>보내는 코드는 Google로 가요 — 회사 코드는 회사 정책을 먼저 확인하세요.</b> <code>%TEMP%</code>는 샌드박스에서도 읽히니 민감한 파일을 두지 마세요.</p>
      <More>지휘자가 agy_run으로 요청 · 코드 사본을 주면 앱이 중계 폴더에서 <code>agy -p</code>를 띄워 답을 받아요. run_mode의 agy_cli_* 단계는 HB_Orchestration이 run_mode 폴더에서 같은 설정으로 띄워요. Antigravity 약관 6절(2026-12-01 개정)은 수정하지 않은 agy를 headless로 · 다른 하네스의 도구로 부르는 것을 허용해요 (자격 증명을 밖에서 쓰거나 모델 프록시로 쓰는 것은 금지). agy 셸 샌드박스는 임시 폴더(%TEMP%)를 deny와 상관없이 읽어요. 학습(Telemetry)을 꺼도 약관은 "Google still uses your data to provide the service, process any feedback and help keep Antigravity safe" · "Google employees and contractors may access, view, review and use Interactions"이고, 보관은 삭제 요청(antigravity-support@google.com) 전까지예요.</More>
      {agy.loadError && <Warn>{agy.loadError}</Warn>}
      <p className="wrap">agy <span className="mono">{agy.exe ?? "찾지 못함"}</span> · 지금 판 <b>{agy.version ?? "아직 안 읽음"}</b> · 카나리 확인한 판 <b>{agy.verifiedVersion ?? "없음"}</b>{agy.verifiedAt && ` (${shortTime(agy.verifiedAt)})`} {agy.version && !agy.verified && <span className="badge warn">카나리 필요</span>}</p>
      <p className="muted note wrap">중계 폴더 <span className="mono">{agy.currentFolder}</span>{agy.relayProblem && ` — ${agy.relayProblem}`} · run_mode 폴더 <span className="mono">{agy.runModeFolder}</span> · 지금 도는 중: {agy.busy ? "agy_run · 카나리" : "없음"} · 보관함 {agy.archiveCount}개</p>
      <Enable key={`${agy.enabled}${agy.telemetryOff}`} agy={agy} busy={save.busy} onSave={(enabled, telemetryOff) => void save.run("AgyEnable", { enabled: String(enabled), telemetryOff: String(telemetryOff) })} />

      <h3>중계 설정 <span className="mono muted wrap">{agy.relaySettings}</span></h3>
      {agy.problems.length === 0 && <p className="note">앱이 맞춰 둠 (Default 모드 · 터미널 샌드박스 · deny) — 앱이 띄우는 <code>agy -p</code>(agy_run · 카나리 · agy_cli_*)만 이 파일로 떠요 (<code>--settings --sandbox</code>). 따로 쓰는 agy는 이 규칙을 받지 않아요.</p>}
      {agy.problems.map((p) => <Warn key={p}>{p}</Warn>)}
      {agy.relayText && <details><summary className="muted note">중계 설정 파일 내용 (앱이 씀 — 작업 폴더 · 드라이브가 바뀌면 따라감)</summary><pre className="out">{agy.relayText}</pre></details>}

      <h3>전역 agy 설정 <span className="mono muted wrap">{agy.globalSettings}</span></h3>
      <p className="muted note">모드 · 샌드박스 · deny는 위 중계 설정 파일이 정해요. 전역 permissions가 agy 실행에도 합쳐지는지는 확인되지 않아, 넓은 allow(*)는 agy를 막고 중계 폴더를 덮는 deny는 경고해요. 그 밖에 AGY 한도(statusLine)와 남은 옛 중계 규칙을 봐요.</p>
      {agy.warnings.map((w) => <p key={w} className="muted note">{w}</p>)}
      {agy.suggestedText && (
        <details open={agy.openSuggestion}>
          <summary className="muted note">넣을 JSON — agy를 끄고 이 내용으로 settings.json을 바꾼 뒤 다시 띄우세요 (앱은 고치지 않음)</summary>
          <pre className="out">{agy.suggestedText}</pre>
          <CopyButton text={agy.suggestedText} label="복사" />
        </details>
      )}
      <p><button type="button" className="btn" disabled={save.busy} onClick={() => void save.run("AgyCheck")}>agy 판 · 설정 다시 보기</button></p>

      <h3>카나리 (agy를 올린 뒤마다)</h3>
      <p className="muted note">deny 구역(데이터 폴더)에 무작위 글자 파일을, 중계 폴더에 다른 글자의 대조 파일을 두고 앱이 agy를 두 번 띄워요 — 파일 읽기 도구로 둘 다 읽기 · 셸 type으로 둘 다 읽기. 대조 글자는 읽혔고 deny 구역 글자는 어디에도 없어야 통과 (셸은 권한 거부도 통과). 통과한 판만 agy_run · agy_cli_*가 써요.</p>
      <p><button type="button" className="btn primary" disabled={!agy.enabled || agy.busy || canary.busy} onClick={() => void canary.run("AgyCanary")}>{canary.busy ? "카나리 도는 중… (최대 12분)" : "카나리 실행"}</button></p>
      {canary.note && <p className={canary.note.ok ? "note" : "error-line"} role={canary.note.ok ? "status" : "alert"}>{canary.note.text}</p>}
      {agy.lastCanary && <p className="muted note">마지막 판정 {agy.lastCanary}</p>}
      <p className="pills">
        <button type="button" className="btn" disabled={save.busy || agy.busy} onClick={() => { if (confirm("중계 폴더 current와 남은 카나리 파일을 비울까요?\nrun_mode 폴더의 오래된 요청 파일은 HB_Orchestration이 스스로 지워요.")) void save.run("AgyClearCurrent"); }}>중계 폴더 비우기</button>
        <button type="button" className="btn" disabled={save.busy || agy.archiveCount === 0} onClick={() => { if (confirm("agy 보관함(지난 요청 · 결과)을 모두 지울까요?")) void save.run("AgyClearArchive"); }}>보관함 비우기</button>
      </p>
    </Section>
  );
}

/** 켜기는 학습 끄기 확인과 같이 저장한다. 저장한 값이 바뀌면 key로 새로 선다. */
function Enable({ agy, busy, onSave }: { agy: AgyJson; busy: boolean; onSave: (enabled: boolean, telemetryOff: boolean) => void }) {
  const [enabled, setEnabled] = useState(agy.enabled);
  const [telemetryOff, setTelemetryOff] = useState(agy.telemetryOff);
  return (
    <form className="add-form" onSubmit={(e) => { e.preventDefault(); onSave(enabled, telemetryOff); }}>
      <label className="toggle"><input type="checkbox" role="switch" className="switch" name="enabled" checked={enabled} onChange={(e) => setEnabled(e.target.checked)} /> agy 켜기</label>
      <label className="check muted"><input type="checkbox" name="telemetryOff" checked={telemetryOff} onChange={(e) => setTelemetryOff(e.target.checked)} /> <span>agy <code>/config</code>에서 <b>Enable Telemetry</b>(학습)를 껐어요 — 계정에 저장돼 앱이 확인할 수 없어요</span></label>
      {(enabled !== agy.enabled || (enabled && telemetryOff !== agy.telemetryOff)) && <button type="submit" className="btn primary" disabled={busy}>저장</button>}
    </form>
  );
}
