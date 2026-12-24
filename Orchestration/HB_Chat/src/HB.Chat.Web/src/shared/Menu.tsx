import { useEffect, useRef, useState, type ReactNode } from "react";

/** 단추를 누르면 펴지는 목록. 항목을 고르거나 밖을 누르거나 Esc면 닫힌다. */
export function Menu({ label, title, up, children }: { label: ReactNode; title: string; up?: boolean; children: ReactNode }) {
  const [open, setOpen] = useState(false);
  const box = useRef<HTMLDivElement>(null);
  const button = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (!open) return;
    const out = (e: PointerEvent) => { if (!box.current?.contains(e.target as Node)) setOpen(false); };
    document.addEventListener("pointerdown", out);
    return () => document.removeEventListener("pointerdown", out);
  }, [open]);
  return (
    <div className="menu" ref={box} onKeyDown={(e) => {
      if (e.key !== "Escape" || !open) return;
      e.stopPropagation(); // 곁칸까지 닫히지 않게
      setOpen(false);
      button.current?.focus();
    }}>
      <button type="button" className="btn" ref={button} title={title} aria-label={title} aria-expanded={open} onClick={() => setOpen(!open)}>{label}</button>
      {open && <div className={up ? "menu-items up" : "menu-items"} onClick={() => setOpen(false)}>{children}</div>}
    </div>
  );
}
