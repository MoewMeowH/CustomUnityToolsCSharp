import { useEffect, useRef, useState, type KeyboardEvent, type ReactNode } from "react";
import { createPortal } from "react-dom";
import type { FoldersJson } from "../api-types";
import { errorText, postTo } from "../shared/api";
import { Icon } from "../shared/Icons";
import { Warn } from "./parts";

/** 고른 폴더를 쓸 곳 — 서버가 그곳의 검사로 고를 수 없는 까닭을 만든다. */
export type FolderUse = "workspace" | "write" | "unity" | "repos" | "publish" | "worktrees" | "agyRelay" | "exe";

let lastParent = ""; // 마지막에 고른 폴더의 위 — 빈 칸에서 열면 거기서 시작한다

const typed = (address: string) => address.trim().replace(/^"(.*)"$/, "$1"); // 탐색기의 "경로로 복사"는 따옴표를 붙인다
const plain = (path: string) => path.replace(/\//g, "\\").replace(/\\+$/, "").toLowerCase();

/** 폴더 고르기 창: 드라이브 → 폴더로 들어가고, 주소 칸에 붙여 넣으면 바로 간다. 고르면 onPick만, 그냥 닫으면 onClose만 부른다. 설정 양식 안에서 열려도 숨은 탭에 갇히지 않게 body에 붙인다. use가 exe면 .exe 파일을 고른다 (path가 그 파일). */
export function FolderPicker({ use, title, from, pickText = "이 폴더 고르기", agree, below, onPick, onClose, children }: {
  use: FolderUse; title: string; from: string; pickText?: string; onPick: (picked: FoldersJson) => void; onClose: () => void; children?: ReactNode;
  /** 고르기 전에 체크해야 하는 확인. */
  agree?: string;
  /** 고르기 옆의 다른 단추. */
  below?: { text: string; onPick: (picked: FoldersJson) => void };
}) {
  const box = useRef<HTMLDialogElement>(null);
  const list = useRef<HTMLUListElement>(null);
  const asked = useRef(0);
  const picked = useRef(false);
  const typing = useRef(false); // 폴더를 여는 사이 주소 칸을 고쳤다 — 늦게 온 답이 덮지 않게
  const [now, setNow] = useState<FoldersJson | null>(null);
  const [address, setAddress] = useState(from);
  const [filter, setFilter] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [file, setFile] = useState<string | null>(null);
  const [agreed, setAgreed] = useState(false);
  /** 그 폴더로. 못 열면 그 까닭 (보던 폴더는 그대로). 실행 파일 주소면 그 폴더를 열고 파일을 고른 채로. note는 열고 나서 보일 앞의 오류. */
  const open = async (path: string, note: string | null = null): Promise<string | null> => {
    const mine = ++asked.current; // 늦게 온 앞 답이 덮지 않게
    const exe = use === "exe" ? /^(.*[\\/])([^\\/]+\.exe)$/i.exec(path) : null;
    try {
      const got = (await (await postTo("/Settings?handler=Folders", { path: exe ? exe[1]! : path, use })).json()) as FoldersJson;
      if (mine !== asked.current) return null;
      setNow(got);
      const file = exe && (got.files.find((f) => f.toLowerCase() === exe[2]!.toLowerCase()) ?? (got.more ? exe[2]! : null)); // 목록이 잘렸으면 적은 대로 두고 서버 검사에 맡긴다
      setFile(file);
      if (!typing.current) setAddress(got.path);
      setFilter("");
      setError(exe && !file ? `이 폴더에 그 파일이 없어요: ${exe[2]}` : note);
      if (!typing.current) list.current?.focus(); // 누른 줄이 사라져도 키보드로 이어 가게
      list.current?.scrollTo(0, 0);
      return null;
    } catch (e) {
      if (mine !== asked.current) return null;
      setError(errorText(e));
      return errorText(e);
    }
  };
  useEffect(() => {
    box.current?.showModal();
    void (async () => {
      const why = await open(from || lastParent);
      if (why) await open("", from && `${from} — ${why}`); // 칸에 적어 둔 폴더를 못 열면 드라이브부터
    })();
  }, []); // eslint-disable-line react-hooks/exhaustive-deps
  const go = (path: string) => { typing.current = false; void open(path); };
  const inside = (name: string) => (now!.path === "" ? name : now!.path.endsWith("\\") ? now!.path + name : `${now!.path}\\${name}`);
  const pick = (to: (picked: FoldersJson) => void) => {
    picked.current = true;
    if (use !== "exe") lastParent = now!.parent ?? "";
    box.current?.close();
    to(file ? { ...now!, path: inside(file) } : now!);
  };
  const has = (name: string) => name.toLowerCase().includes(filter.trim().toLowerCase());
  const shown = now?.folders.filter(has) ?? [];
  const files = now?.files.filter(has) ?? [];
  const moved = now != null && typed(address) !== "" && plain(typed(address)) !== plain(now.path); // 적기만 하고 아직 열지 않은 주소 — 고르면 보던 폴더가 골라진다
  const closed = !now || now.why != null || moved;
  const blocked = closed || (use === "exe" && !file) || (!!agree && !agreed);
  const onKey = (e: KeyboardEvent) => {
    if (e.key !== "ArrowDown" && e.key !== "ArrowUp") return;
    e.preventDefault();
    const rows = [...list.current!.querySelectorAll("button")];
    rows[Math.max(0, rows.indexOf(document.activeElement as HTMLButtonElement) + (e.key === "ArrowDown" ? 1 : -1))]?.focus();
  };
  return createPortal(
    <dialog ref={box} className="picker" aria-label={title} onClose={() => { if (!picked.current) onClose(); }}>
      <div className="picker-top">
        <h2>{title}</h2>
        <button type="button" className="btn push" title="닫기 (Esc)" aria-label="닫기" onClick={() => box.current?.close()}><Icon name="x" /></button>
      </div>
      {children}
      {/* 창은 body에 붙지만 React의 submit은 연 양식까지 올라간다 — 여기서 멈춘다 */}
      <form className="picker-row" onSubmit={(e) => { e.preventDefault(); e.stopPropagation(); go(typed(address)); }}>
        <button type="button" className="btn" disabled={now?.parent == null} onClick={() => go(now!.parent!)}><Icon name="chevronUp" />위로</button>
        <input className="field mono grow" aria-label="폴더 주소" placeholder={use === "exe" ? "파일 경로를 붙여 넣고 Enter" : "경로를 붙여 넣고 Enter (예: F:/AI)"} maxLength={400} value={address} onChange={(e) => { typing.current = true; setAddress(e.target.value); }} />
        <button type="submit" className="btn">이동</button>
      </form>
      {error && <p className="error-line" role="alert">{error}</p>}
      {now && now.folders.length + now.files.length > 12 && <input className="field" aria-label="이름으로 거르기" placeholder="이름으로 거르기" value={filter} onChange={(e) => setFilter(e.target.value)} />}
      <ul ref={list} className="picker-list" tabIndex={-1} aria-label="하위 폴더" onKeyDown={onKey}>
        {!now && !error && <li className="muted note">받는 중…</li>}
        {now && shown.length + files.length === 0 && <li className="muted note">{now.folders.length + now.files.length > 0 ? "맞는 이름이 없어요." : use === "exe" ? "하위 폴더도 .exe 파일도 없어요." : "하위 폴더가 없어요."}</li>}
        {shown.map((f) => <li key={f}><button type="button" onClick={() => go(inside(f))}><span className="grow wrap">{f}</span><Icon name="chevronRight" size={14} /></button></li>)}
        {files.map((f) => <li key={`file ${f}`}><button type="button" className="mono" aria-pressed={f === file} onClick={() => setFile(f)}><span className="grow wrap">{f}</span>{f === file && <Icon name="check" size={14} />}</button></li>)}
      </ul>
      {now?.more && <p className="muted note">많아서 앞 {Math.max(now.folders.length, now.files.length).toLocaleString()}개만 보여요. 나머지는 주소 칸에 적어 들어가요.</p>}
      {moved && <p className="muted note">주소 칸이 지금 연 폴더와 달라요 — <b>이동</b>을 누르면 그 폴더를 열어요.</p>}
      {now?.why && now.path !== "" && <Warn>이 폴더는 고를 수 없어요 — {now.why}</Warn>}
      {agree && <label className="check"><input type="checkbox" name="agree" checked={agreed} onChange={(e) => setAgreed(e.target.checked)} /> <span>{agree}</span></label>}
      <div className="picker-row">
        <span className="mono wrap grow">{file ? inside(file) : now?.path}</span>
        {below && <button type="button" className="btn" disabled={closed} onClick={() => pick(below.onPick)}>{below.text}</button>}
        <button type="button" className="btn primary" disabled={blocked} onClick={() => pick(onPick)}>{pickText}</button>
      </div>
    </dialog>,
    document.body,
  );
}

/** 경로 칸 + 찾아보기. 고르면 칸만 채운다 — 더할 때의 서버 검사와 확인 칸은 그대로 거친다. 같은 양식의 이름 칸(name)이 비어 있거나 앞에 넣어 준 그대로면 폴더 이름을 넣는다. */
export function FolderField({ use, label, placeholder }: { use: FolderUse; label: string; placeholder: string }) {
  const input = useRef<HTMLInputElement>(null);
  const filled = useRef("");
  const [from, setFrom] = useState<string | null>(null);
  const pick = (picked: FoldersJson) => {
    input.current!.value = picked.path;
    const name = input.current!.form?.elements.namedItem("name");
    if (name instanceof HTMLInputElement && (!name.value.trim() || name.value === filled.current)) filled.current = name.value = picked.name;
    setFrom(null);
  };
  return (
    <>
      <input ref={input} className="field mono grow" name="path" aria-label={label} placeholder={placeholder} maxLength={400} required />
      <button type="button" className="btn" aria-label={`${label} 찾아보기`} onClick={() => setFrom(input.current!.value.trim())}>찾아보기</button>
      {from !== null && <FolderPicker use={use} title={`${label.replace(/ 경로$/, "")} 고르기`} from={from} onPick={pick} onClose={() => setFrom(null)} />}
    </>
  );
}
