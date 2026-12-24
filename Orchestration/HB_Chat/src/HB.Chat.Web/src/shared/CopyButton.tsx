import { useState } from "react";

export function CopyButton({ text, label, title }: { text: string; label: string; title?: string }) {
  const [last, setLast] = useState({ text: "", label: "" }); // 복사할 글이 바뀌면 "복사함"을 물려받지 않는다
  return (
    <button type="button" className="btn" title={title} onClick={() => navigator.clipboard.writeText(text).then(() => setLast({ text, label: "복사함" }), () => setLast({ text, label: "복사 실패" }))}>
      {last.text === text && last.label ? last.label : label}
    </button>
  );
}
