import { useState } from "react";
import type { AppMcpJson, ConnectJson } from "../api-types";
import { More } from "../shared/rules";
import { AddForm, saveShown, Section, useSave, Warn, type SetData } from "./parts";

const know = "켠 방에서 이 서버 명령이 승인 없이 돈다는 것을 알아요";

export function Mcp({ data, setData, reload }: { data: ConnectJson; setData: SetData<ConnectJson>; reload: () => void }) {
  const save = useSave(reload);
  const always = (m: AppMcpJson) => {
    if (!confirm(m.alwaysOn ? "모든 방 기본 켬을 끌까요?\n방에서 직접 켠 방만 남고 나머지 방에서는 꺼져요."
      : "모든 방에 기본으로 켤까요?\n있던 방 · 새 방 모두(읽기 방 포함) 다음 말부터 이 서버가 붙고, 도구는 묻지 않고 써요. 방의 연결 탭에서 그 방만 끌 수 있어요.")) return;
    const mcp = data.mcp.map((x) => (x.name === m.name ? { ...x, alwaysOn: !m.alwaysOn } : x));
    void saveShown(save, setData, { mcp: data.mcp }, { mcp }, "McpAlwaysOn", { name: m.name, on: String(!m.alwaysOn) });
  };
  return (
    <Section title="MCP 서버 (앱)" save={save}>
      <p className="muted note">여기 더한 서버는 모든 방의 연결 탭에 보이고 방마다 켜요. <b>켠 방에서는 승인 없이 돌고 도구도 묻지 않고 써요.</b></p>
      <More>연결 탭에는 "앱 서버"로 보이고 처음에는 꺼져 있어요. '모든 방 기본 켬'을 켜면 모든 방에 켜진 채로 붙고, 방에서 끈 방만 빠져요. 서버가 응답 없이 멈춰 있으면 그 서버를 켠 방은 실행을 새로 띄울 때 시작이 늦어질 수 있어요(약 30초). 작업 폴더 .mcp.json에 같은 이름이 있으면 그쪽을 써요. OAuth로 로그인하는 서버(Notion 등)는 터미널 claude의 /mcp에서 한 번 로그인해 두세요.</More>
      {data.mcpError && <Warn>mcp-servers.json을 읽지 못해 더하기 · 빼기를 막았어요 (덮어쓰지 않음): {data.mcpError}</Warn>}
      {data.mcpWarnings.map((w) => <Warn key={w}>쓰지 않는 항목 — {w}</Warn>)}
      {data.mcp.length === 0 && <p className="muted note">아직 없어요.</p>}
      <ul className="set-rows">
        {data.mcp.map((m) => (
          <li key={m.name} data-mcp={m.name}>
            <div className="grow">
              <b>{m.name}</b> <span className="muted note">{m.transport} · 켠 방 {m.rooms}개</span>
              <div className="mono wrap">{m.command}</div>
              {m.secrets.length > 0 && <Warn>확인할 점: {m.secrets.join(" · ")} (토큰은 ${"{변수}"} 자리표시를 권해요)</Warn>}
            </div>
            <label className="toggle"><input type="checkbox" role="switch" className="switch" checked={m.alwaysOn} onChange={() => always(m)} /> 모든 방 기본 켬</label>
            <button type="button" className="btn" disabled={save.busy} onClick={() => { if (confirm("목록에서 뺄까요?\n켜 둔 방에서도 꺼져요. 같은 이름을 다시 더해도 방마다 다시 켜야 해요.")) void save.run("RemoveMcp", { name: m.name }); }}>빼기</button>
          </li>
        ))}
      </ul>
      <details><summary>더하기 — 칸 채우기</summary><FieldsForm save={save} /></details>
      <details>
        <summary>더하기 — JSON 붙여넣기</summary>
        <AddForm save={save} handler="AddMcpJson" confirmText={know}>
          <textarea className="field mono full" name="json" aria-label="MCP 서버 JSON" rows={6} maxLength={20000} placeholder={'{"mcpServers": {"이름": {"command": "…", "args": ["…"]}}} · {"이름": {…}} · 항목 하나(claude mcp add-json 모양 — 아래 이름 칸과 함께)'} />
          <input className="field" name="name" aria-label="MCP 서버 이름 (JSON)" placeholder="이름 (항목 하나만 붙일 때)" maxLength={64} />
        </AddForm>
      </details>
      <details>
        <summary>더하기 — ~/.claude.json에서 가져오기 ({data.imports.length}개)</summary>
        {data.imports.length === 0 && <p className="muted note">~/.claude.json에 서버가 없거나 읽지 못했어요.</p>}
        <ul className="set-rows">
          {data.imports.map((i) => (
            <li key={`${i.scope}|${i.name}`}>
              <div className="grow"><b>{i.name}</b> <span className="muted note">{i.scope}</span><div className="mono wrap">{i.command}</div></div>
              {i.added ? <span className="muted note">이미 있음</span> : (
                <AddForm save={save} handler="ImportMcp" confirmText="승인 없이 돈다는 것을 알아요" submit="가져오기"><input type="hidden" name="scope" value={i.scope} /><input type="hidden" name="name" value={i.name} /></AddForm>
              )}
            </li>
          ))}
        </ul>
      </details>
    </Section>
  );
}

function FieldsForm({ save }: { save: ReturnType<typeof useSave> }) {
  const [type, setType] = useState("stdio");
  return (
    <AddForm save={save} handler="AddMcpFields" confirmText={know} onAdded={() => setType("stdio")}>
      <input className="field" name="name" aria-label="MCP 서버 이름" placeholder="이름 (예: notion)" maxLength={64} required />
      <select className="field" name="type" aria-label="종류" value={type} onChange={(e) => setType(e.target.value)}><option value="stdio">stdio (명령)</option><option value="http">http (URL)</option><option value="sse">sse (URL)</option></select>
      {type === "stdio"
        ? <input className="field mono grow" name="command" aria-label="명령 줄" placeholder="예: npx -y @modelcontextprotocol/server-memory" maxLength={2000} required />
        : <input className="field mono grow" name="url" aria-label="URL" placeholder="예: https://mcp.notion.com/mcp" maxLength={2000} required />}
    </AddForm>
  );
}
