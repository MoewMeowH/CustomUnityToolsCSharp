import type { DecorJson } from "../api-types";
import { useJson } from "../shared/useRoomJson";
import { Loading, saveShown, Section, useSave, type TabProps } from "./parts";

export function Decor({ active }: TabProps) {
  const { data, error, setData, reload } = useJson<DecorJson>("/Settings?handler=DecorJson", active, 0);
  const pack = useSave(reload);
  const face = useSave(reload);
  if (!data) return <Loading error={error} onRetry={reload} />;
  const setFace = (name: string, tag: string) => {
    const faces = data.faces.map((f) => (f.name === name ? { ...f, tag: tag || null } : f));
    void saveShown(face, setData, { faces: data.faces }, { faces }, "Faces", Object.fromEntries(faces.map((f) => [`face[${f.name}]`, f.tag ?? ""]))); // 서버가 통째로 바꾼다
  };
  return (
    <>
      <Loading has error={error} onRetry={reload} />
      <Section title="스티커 팩" save={pack}>
        <p className="muted note">스티커 폴더 아래 폴더 하나가 팩 하나예요 (안의 그림 이름은 기본과 같게, 팩에 없는 그림은 기본 것으로). 폴더에 pack.json(<span className="mono">{'{"name": "보이는 이름"}'}</span>)을 두면 그 이름으로 보여요. 방마다 다르게 하려면 방의 곁칸 → 방 정보에서 골라요.</p>
        {data.packs.length === 0 ? <p className="muted note">팩 폴더가 없어요 — 기본 그림만 써요.</p> : (
          <select className="field" name="pack" aria-label="전체 스티커 팩" value={data.pack} onChange={(e) => void saveShown(pack, setData, { pack: data.pack }, { pack: e.target.value }, "StickerPack", { pack: e.target.value })}>
            {data.packs.map((p) => <option key={p.value} value={p.value}>{p.label}</option>)}
          </select>
        )}
      </Section>
      <Section title="지휘자 표정" save={face}>
        <p className="muted note">상태마다 보일 스티커 (설정 파일 Chat:Expressions보다 먼저).</p>
        <ul className="set-rows faces">
          {data.faces.map((f) => (
            <li key={f.name} data-face={f.name}>
              <span className="face-img">{f.url && <img src={f.url} alt="" />}</span>
              <span className="who-key">{f.label}</span>
              <select className="field" aria-label={`${f.label} 스티커`} value={f.tag ?? ""} onChange={(e) => setFace(f.name, e.target.value)}>
                <option value="">기본 (설정 파일 Chat:Expressions, 없으면 {f.defaultTag})</option>
                {f.tag && !data.tags.includes(f.tag) && <option value={f.tag}>{f.tag} (지금 스티커 목록에 없음)</option>}
                {data.tags.map((t) => <option key={t} value={t}>{t}</option>)}
              </select>
            </li>
          ))}
        </ul>
      </Section>
    </>
  );
}
