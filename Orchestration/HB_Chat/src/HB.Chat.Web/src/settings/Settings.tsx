import { useRef, useState, type KeyboardEvent } from "react";
import type { Go } from "../shared/nav";
import { Connect } from "./Connect";
import { DataTab } from "./DataTab";
import { Decor } from "./Decor";
import { General } from "./General";
import { SectionTarget } from "./parts";
import { Work } from "./Work";

const tabs = [["general", "일반"], ["work", "작업"], ["connect", "연결"], ["decor", "꾸미기"], ["data", "데이터"]] as const;
type TabId = (typeof tabs)[number][0];
const tabKey = "hbchat.settingsTab";
const sections: Record<string, TabId> = { "cli-tools": "connect", cli: "connect", agy: "connect", backup: "data" };

const asTab = (id: string | null) => tabs.find(([t]) => t === id)?.[0];
const tabOf = (hash: string) => sections[hash.slice(1)] ?? (hash.startsWith("#tab-") ? asTab(hash.slice(5)) : undefined);

/** 설정. place는 옮겨 올 때마다 새 객체 — 그때 주소 #이 가리키는 탭 · 섹션을 연다. */
export function Settings({ place, warn, onTheme, go }: { place: { hash: string }; warn: boolean; onTheme: () => void; go: Go }) {
  const [tab, setTab] = useState<TabId>(() => tabOf(place.hash) ?? asTab(localStorage.getItem(tabKey)) ?? "general");
  const [seen, setSeen] = useState(place);
  const [visited, setVisited] = useState<ReadonlySet<TabId>>(() => new Set([tab])); // 한 번 연 탭은 숨기기만 한다 — 쓰던 글이 남게
  const show = (id: TabId) => { setTab(id); if (!visited.has(id)) setVisited(new Set([...visited, id])); };
  if (seen !== place) {
    setSeen(place);
    const next = tabOf(place.hash);
    if (next) show(next);
  }
  const row = useRef<HTMLDivElement>(null);
  const pick = (id: TabId) => {
    show(id);
    localStorage.setItem(tabKey, id);
    history.replaceState(null, "", `/v2/settings#tab-${id}`);
  };
  const onKey = (e: KeyboardEvent) => {
    const at = tabs.findIndex(([id]) => id === tab);
    const next = e.key === "ArrowRight" ? (at + 1) % tabs.length : e.key === "ArrowLeft" ? (at + tabs.length - 1) % tabs.length : e.key === "Home" ? 0 : e.key === "End" ? tabs.length - 1 : -1;
    if (next < 0) return;
    e.preventDefault();
    pick(tabs[next]![0]);
    (row.current!.children[next] as HTMLElement).focus();
  };
  const body = (id: TabId) => {
    const active = id === tab;
    switch (id) {
      case "general": return <General active={active} onTheme={onTheme} />;
      case "work": return <Work active={active} go={go} />;
      case "connect": return <Connect active={active} />;
      case "decor": return <Decor active={active} />;
      case "data": return <DataTab active={active} />;
    }
  };
  return (
    <SectionTarget value={place}>
      <div className="set-tabs" role="tablist" aria-label="설정 분류" ref={row} onKeyDown={onKey}>
        {tabs.map(([id, label]) => (
          <button key={id} type="button" role="tab" id={`tab-btn-${id}`} aria-controls={`tab-${id}`} aria-selected={id === tab} tabIndex={id === tab ? 0 : -1} onClick={() => pick(id)}>
            {label}{id === "connect" && warn && <span className="tab-dot" role="img" title="claude CLI 확인 필요" aria-label="확인 필요" />}
          </button>
        ))}
      </div>
      {tabs.filter(([id]) => visited.has(id)).map(([id]) => <div key={id} role="tabpanel" id={`tab-${id}`} aria-labelledby={`tab-btn-${id}`} hidden={id !== tab}>{body(id)}</div>)}
    </SectionTarget>
  );
}
