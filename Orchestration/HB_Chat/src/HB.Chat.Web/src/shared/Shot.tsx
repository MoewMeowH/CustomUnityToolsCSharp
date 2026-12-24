import { useEffect, useRef } from "react";

/** 그림 크게 보기: Esc · ✕ · 바깥 누르기로 닫는다. */
export function Shot({ src, label, onClose }: { src: string; label: string; onClose: () => void }) {
  const box = useRef<HTMLDialogElement>(null);
  useEffect(() => { box.current?.showModal(); }, []);
  return (
    <dialog ref={box} className="shot" aria-label={label} onClose={onClose} onClick={(e) => { if (!(e.target instanceof HTMLImageElement)) box.current?.close(); }}>
      <div className="shot-frame">
        <img src={src} alt={label} />
        <button type="button" className="btn shot-x" title="닫기 (Esc)" aria-label="닫기">✕</button>
      </div>
    </dialog>
  );
}
