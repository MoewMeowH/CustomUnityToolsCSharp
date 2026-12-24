import { useEffect, useEffectEvent, useState } from "react";

/** 브라우저에 남기는 켬 · 끔 ("1" · "0") — 다른 창에서 바꿔도 따라간다. */
export function useStoredFlag(key: string, fallback: boolean): [boolean, (on: boolean) => void] {
  const parse = (v: string | null) => (v === null ? fallback : v === "1");
  const [on, setOn] = useState(() => parse(localStorage.getItem(key)));
  const change = useEffectEvent((e: StorageEvent) => { if (e.key === key) setOn(parse(e.newValue)); });
  useEffect(() => {
    const listen = (e: StorageEvent) => change(e);
    addEventListener("storage", listen);
    return () => removeEventListener("storage", listen);
  }, []);
  return [on, (next) => { localStorage.setItem(key, next ? "1" : "0"); setOn(next); }];
}

function readSet(key: string): ReadonlySet<string> {
  try { return new Set(JSON.parse(localStorage.getItem(key) ?? "[]") as string[]); } catch { return new Set(); }
}

/** 브라우저에 남긴 글 목록 (JSON 배열). 깨졌으면 빈 목록. 바꿀 때는 지금 저장된 것에서 바꾼다 — 다른 창이 바꾼 것을 덮지 않게. */
export function useStoredSet(key: string): [ReadonlySet<string>, (change: (now: ReadonlySet<string>) => ReadonlySet<string>) => void] {
  const [set, setSet] = useState(() => readSet(key));
  useEffect(() => {
    const listen = (e: StorageEvent) => { if (e.key === key) setSet(readSet(key)); };
    addEventListener("storage", listen);
    return () => removeEventListener("storage", listen);
  }, [key]);
  return [set, (change) => {
    const next = change(readSet(key));
    localStorage.setItem(key, JSON.stringify([...next]));
    setSet(next);
  }];
}
