import { useState } from "react";
import type { GeneralJson, ProfileRowJson, SnippetJson } from "../api-types";
import { More } from "../shared/rules";
import { useJson } from "../shared/useRoomJson";
import { avatarFile } from "./avatarFile";
import { AddForm, Loading, saveShown, Section, useSave, Warn, type SetData, type TabProps } from "./parts";

export function General({ active, onTheme }: TabProps & { onTheme: () => void }) {
  const { data, error, setData, reload } = useJson<GeneralJson>("/Settings?handler=GeneralJson", active, 0);
  const theme = useSave(reload);
  const notify = useSave(reload);
  if (!data) return <Loading error={error} onRetry={reload} />;
  return (
    <>
      <Loading has error={error} onRetry={reload} />
      <Section title="화면 테마" save={theme}>
        <p className="muted note">데스크톱 앱에서는 대시보드 탭과 맨 위 줄도 같은 테마로 보여요.</p>
        <select className="field" name="theme" aria-label="화면 테마" value={data.theme} onChange={(e) => {
          const next = e.target.value;
          void saveShown(theme, setData, { theme: data.theme }, { theme: next }, "Theme", { theme: next }).then((ok) => { if (ok) onTheme(); });
        }}>{data.themes.map((t) => <option key={t.value} value={t.value}>{t.label}</option>)}</select>
      </Section>
      <Profiles data={data} setData={setData} reload={reload} />
      <SnippetList data={data} setData={setData} reload={reload} />
      <Section title="데스크톱 알림" save={notify}>
        <p className="muted note">켜면 '답 끝' · '실패' 알림에 답 앞부분(80자)이 보여요. Windows 알림 센터에 남으니 회사에서는 끄세요. 승인 · 질문 알림은 늘 방 제목만 보여요.</p>
        <label className="toggle"><input type="checkbox" role="switch" className="switch" name="notifyBody" checked={data.notifyBody} onChange={(e) => {
          const on = e.target.checked;
          void saveShown(notify, setData, { notifyBody: !on }, { notifyBody: on }, "Notify", { notifyBody: String(on) });
        }} /> 알림에 답 앞부분 보이기</label>
      </Section>
    </>
  );
}

interface PartProps { data: GeneralJson; setData: SetData<GeneralJson>; reload: () => void }

function Profiles({ data, setData, reload }: PartProps) {
  const save = useSave(reload);
  return (
    <Section title="프로필" save={save}>
      <p className="muted note">말풍선 · 방 목록 · 미니 창에 보일 이름과 아바타를 정해요. 비우면 기본값을 써요.</p>
      <More>그림은 png · jpg · webp, {data.maxImageKb}KB까지이고 고르면 바로 바뀌어요 (회사 모드에서는 숨겨요). 외부 에이전트는 호출 기록에 나온 이름, 서브에이전트는 종류(기본 종류 · 작업 폴더 .claude/agents)로 나와요.</More>
      {data.profilesError && <Warn>profiles.json을 읽지 못해 저장을 막았어요 (덮어쓰지 않음): {data.profilesError}</Warn>}
      <ul className="set-rows">
        {data.profiles.map((p) => (
          <Profile key={p.key} p={p} max={data.maxProfileName} busy={save.busy}
            onSave={(name, color, extra) => save.run("Profile", Promise.resolve(extra).then((more) => ({ key: p.key, name, color, ...more }))).then((ok) => {
              if (ok) setData((d) => d && { ...d, profiles: d.profiles.map((x) => (x.key === p.key ? { ...x, name: name.trim() || null, color: color.trim() || null } : x)) });
              return ok;
            })} />
        ))}
      </ul>
    </Section>
  );
}

type Extra = Record<string, string | File>;

function Profile({ p, max, busy, onSave }: { p: ProfileRowJson; max: number; busy: boolean; onSave: (name: string, color: string, extra?: Extra | Promise<Extra>) => Promise<boolean> }) {
  // 쓰는 중인 값 — null이면 저장한 값 그대로
  const [name, setName] = useState<string | null>(null);
  const [color, setColor] = useState<string | null>(null);
  const savedName = p.name ?? "";
  const savedColor = p.color ?? "";
  const dirty = (name ?? savedName) !== savedName || (color ?? savedColor) !== savedColor;
  const saveText = async () => { 
    if (!await onSave(name ?? savedName, color ?? savedColor)) return;
    setName((now) => (now === name ? null : now)); // 저장하는 동안 이어 쓴 것은 남긴다
    setColor((now) => (now === color ? null : now));
  };
  return (
    <li data-profile={p.key}>
      <form onSubmit={(e) => { e.preventDefault(); void saveText(); }}>
        <span className="avatar" style={{ background: p.color ?? undefined }}>{p.imageUrl && <img src={p.imageUrl} alt="" />}<span className="avatar-letter">{p.letter}</span></span>
        <span className="who-key">{p.label}</span>
        <input className="field" name="name" aria-label={`${p.label} 보이는 이름`} placeholder={p.defaultName} maxLength={max} value={name ?? savedName} onChange={(e) => setName(e.target.value)} />
        <input className="field mono color" name="color" aria-label={`${p.label} 색`} placeholder="#c26b3a" maxLength={7} value={color ?? savedColor} onChange={(e) => setColor(e.target.value)} />
        {/* 그림만 바꿀 때 쓰다 만 이름 · 색이 같이 저장되지 않게 저장한 값을 보낸다 */}
        <label className="btn file-btn">그림<input type="file" name="image" className="sr-only" aria-label={`${p.label} 그림`} accept="image/png,image/jpeg,image/webp" disabled={busy} onChange={(e) => {
          const file = e.target.files?.[0];
          e.target.value = "";
          if (file) void onSave(savedName, savedColor, avatarFile(file).then((image) => ({ image })));
        }} /></label>
        {p.imageUrl && <button type="button" className="btn" disabled={busy} onClick={() => void onSave(savedName, savedColor, { clearImage: "true" })}>그림 지우기</button>}
        {dirty && <button type="submit" className="btn primary" disabled={busy}>저장</button>}
      </form>
    </li>
  );
}

function SnippetList({ data, setData, reload }: PartProps) {
  const save = useSave(reload);
  return (
    <Section title="지시 상용구" save={save}>
      <p className="muted note">방 입력칸에 <code>;</code>로 시작해 이름을 치면 목록이 뜨고, 고르면 글이 입력칸에 들어가요 (보내지 않음). 이름 {data.maxSnippetName}자 · 글 {data.maxSnippetText}자 · {data.maxSnippets}개까지.</p>
      <ul className="set-rows">
        {data.snippets.map((s) => (
          <Snippet key={s.name} s={s} data={data} busy={save.busy}
            onSave={async (next) => {
              const ok = await save.run("SnippetSave", { original: s.name, name: next.name, text: next.text });
              if (ok) setData((d) => d && { ...d, snippets: d.snippets.map((x) => (x.name === s.name ? { name: next.name.trim(), text: next.text } : x)) });
              return ok;
            }}
            onRemove={() => { if (confirm(`상용구 "${s.name}"을 지울까요?`)) void save.run("SnippetRemove", { original: s.name }); }} />
        ))}
      </ul>
      <AddForm save={save} handler="SnippetSave">
        <input className="field" name="name" aria-label="새 상용구 이름" placeholder="이름 (예: 리뷰)" maxLength={data.maxSnippetName} required />
        <textarea className="field grow" name="text" aria-label="새 상용구 글" rows={2} placeholder="넣을 글 (예: /self-review sub)" maxLength={data.maxSnippetText} required />
      </AddForm>
    </Section>
  );
}

function Snippet({ s, data, busy, onSave, onRemove }: { s: SnippetJson; data: GeneralJson; busy: boolean; onSave: (next: SnippetJson) => Promise<boolean>; onRemove: () => void }) {
  const [draft, setDraft] = useState<SnippetJson | null>(null);
  const [sending, setSending] = useState(false); // 이름이 바뀌면 줄이 새로 서므로, 보내는 동안은 이어 쓰지 못하게
  const now = draft ?? s;
  const dirty = now.name !== s.name || now.text !== s.text;
  return (
    <li data-snippet={s.name}>
      <form onSubmit={(e) => { e.preventDefault(); setSending(true); void onSave(now).then((ok) => { setSending(false); if (ok) setDraft(null); }); }}>
        <input className="field" name="name" aria-label="상용구 이름" maxLength={data.maxSnippetName} readOnly={sending} value={now.name} onChange={(e) => setDraft({ ...now, name: e.target.value })} />
        <textarea className="field grow" name="text" aria-label={`${s.name} 글`} rows={2} maxLength={data.maxSnippetText} readOnly={sending} value={now.text} onChange={(e) => setDraft({ ...now, text: e.target.value })} />
        {dirty && <button type="submit" className="btn primary" disabled={busy}>저장</button>}
        <button type="button" className="btn" disabled={busy} onClick={onRemove}>지우기</button>
      </form>
    </li>
  );
}
