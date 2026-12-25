import { useState } from "react";
import type { ConnectJson, PathJson } from "../api-types";
import { FolderPicker, type FolderUse } from "./FolderPicker";
import { Section, useSave, Warn } from "./parts";

/** 서버가 준 줄(key)의 이름과, 바꾸면 언제부터 · 무엇이 달라지는지. use가 없으면 보기만. */
const Rows: Record<string, { label: string; use?: FolderUse; note?: string; auto?: string }> = {
  claude: { label: "Claude 실행 파일", use: "exe", note: "다음 실행부터 써요. 바꾸면 아래 카드 자가 시험으로 확인하세요." },
  codex: { label: "Codex 실행 파일", use: "exe", note: "이 앱의 Codex 방이 다음 실행부터 써요. 외부 에이전트의 Codex는 오케스트레이션이 따로 찾아요." },
  unity: { label: "Unity CLI 실행 파일", use: "exe", note: "다음 실행부터 써요." },
  agy: { label: "agy 실행 파일", use: "exe", note: "바로 바뀌어요. 바꾸면 아래 agy 절에서 카나리를 다시 통과해야 써요." },
  worktrees: { label: "워크트리 폴더", use: "worktrees", auto: "기본", note: "새 워크트리 방부터 써요. 이미 있는 방은 그 자리에서 계속 되고, 옛 폴더의 워크트리는 방을 지워도 남아 직접 지워야 해요." },
  agyRelay: { label: "agy 중계 폴더", use: "agyRelay", auto: "기본", note: "빈 폴더만 골라요 — 앱이 권한을 이 사용자로 좁히고 안을 비워요. 바로 바뀌고, 카나리를 다시 통과해야 써요." },
  publish: { label: "오케스트레이션 publish 폴더", use: "publish", note: "다음 저장소 추가부터 .mcp.json에 채워요. 이미 있는 .mcp.json은 고치지 않아요." },
  data: { label: "데이터 폴더", auto: "기본" },
  claudeProjects: { label: "Claude 기록 폴더", auto: "기본" },
  codexHome: { label: "Codex 홈 폴더", auto: "기본" },
  callLog: { label: "외부 에이전트 호출 기록", auto: "기본" },
  stickers: { label: "스티커 폴더", auto: "없음" },
};

/** 앱이 쓰는 경로를 보고 고른다. 고르면 바로 저장하고, 앱을 다시 켜지 않아도 된다. */
export function Paths({ data, reload }: { data: ConnectJson; reload: () => void }) {
  const save = useSave(reload);
  const [picking, setPicking] = useState<PathJson | null>(null);
  const [saving, setSaving] = useState<string | null>(null);
  const set = async (key: string, path: string) => {
    setSaving(key);
    await save.run("SetPath", { key, path, confirm: "true" });
    setSaving(null);
  };
  const auto = (row: PathJson) => Rows[row.key]!.auto ?? "자동";
  const reset = (row: PathJson) => {
    if (confirm(`${Rows[row.key]!.label} — 고른 값을 지우고 ${auto(row)}으로 되돌릴까요?`)) void set(row.key, "");
  };
  const line = (row: PathJson) => {
    const { label, use, note } = Rows[row.key]!;
    return (
      <li key={row.key} data-path={row.key}>
        <div className="grow">
          <b>{label}</b> <span className="badge">{row.from === "file" ? "설정 파일" : row.from === "screen" ? "고른 값" : auto(row)}</span>
          <div className="mono muted wrap">{row.path ?? "찾지 못함"}</div>
          {row.why && <Warn>{row.why}</Warn>}
          {use && <div className="muted note">{row.from === "file" ? <>설정 파일(<code>{row.setting}</code>)에 적혀 있어 여기서는 못 바꿔요.</> : note}</div>}
        </div>
        {use && row.from !== "file" && (
          <>
            <button type="button" className="btn" disabled={save.busy || !!data.pathsError} onClick={() => setPicking(row)}>{saving === row.key ? "확인 중…" : "고르기"}</button>
            {row.from === "screen" && <button type="button" className="btn" disabled={save.busy || !!data.pathsError} onClick={() => reset(row)}>{auto(row)}으로</button>}
          </>
        )}
      </li>
    );
  };
  return (
    <Section id="paths" title="경로" warn={data.paths.some((p) => p.why && p.from !== "auto")} save={save}>
      <p className="muted note">앱이 쓰는 실행 파일과 폴더예요. 고르면 앱을 다시 켜지 않아도 돼요.</p>
      {data.pathsError && <Warn>paths.json을 읽지 못해 고른 값 없이 돌고, 바꾸기도 막았어요 (덮어쓰지 않음): {data.pathsError}</Warn>}
      <ul className="set-rows">{data.paths.filter((p) => Rows[p.key]!.use).map(line)}</ul>
      <details>
        <summary className="muted note">보기만 하는 경로</summary>
        <ul className="set-rows">{data.paths.filter((p) => !Rows[p.key]!.use).map(line)}</ul>
        <p className="muted note">바꾸면 이미 있는 방 · 기록과 끊길 수 있어 여기서는 보기만 해요. 꼭 바꿔야 하면 앱을 끄고 설정 파일(<code>appsettings.local.json</code>)에 적으세요.</p>
      </details>
      {picking && (
        <FolderPicker
          use={Rows[picking.key]!.use!} title={`${Rows[picking.key]!.label} 고르기`} from={picking.path ?? ""}
          pickText={Rows[picking.key]!.use === "exe" ? "이 파일로 쓰기" : "이 폴더로 쓰기"}
          agree={Rows[picking.key]!.use === "exe" ? "앱이 이 파일을 그대로 실행해요 — 직접 설치한 것이 맞아요" : undefined}
          onPick={(got) => { setPicking(null); void set(picking.key, got.path); }} onClose={() => setPicking(null)}
        />
      )}
    </Section>
  );
}
