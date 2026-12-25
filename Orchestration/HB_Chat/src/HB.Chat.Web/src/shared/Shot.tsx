import { useEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { Icon } from "./Icons";

/** 그림 크게 보기: Esc · ✕ · 바깥 누르기로 닫고, 그림을 누르면(Enter · Space도) 원본 크기와 화면 맞춤을 오간다. 연 칸이 숨어도(창을 줄임) 보이지 않는 창이 화면을 막지 않게 body에 붙인다. */
export function Shot({ src, label, onClose }: { src: string; label: string; onClose: () => void }) {
  const box = useRef<HTMLDialogElement>(null);
  const [full, setFull] = useState(false);
  useEffect(() => { box.current?.showModal(); }, []);
  return createPortal(
    <dialog ref={box} className={full ? "shot full" : "shot"} aria-label={label} onClose={onClose} onClick={(e) => { if (!(e.target instanceof HTMLImageElement)) box.current?.close(); }}>
      <div className="shot-frame">
        <img src={src} alt={label} title={full ? "화면에 맞추기" : "원본 크기로 보기"} tabIndex={0} role="button" aria-pressed={full} onClick={() => setFull(!full)}
          onKeyDown={(e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); setFull(!full); } }} />
        <button type="button" className="btn shot-x" title="닫기 (Esc)" aria-label="닫기"><Icon name="x" /></button>
      </div>
    </dialog>,
    document.body,
  );
}
