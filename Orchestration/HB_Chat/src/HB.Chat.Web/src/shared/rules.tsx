import type { ReactNode } from "react";
import type { LevelJson } from "../api-types";

/** Unity 프로젝트를 연결한 방에서 되는 일 — 곁칸과 설정이 같은 글을 쓴다. */
export const unityRule = "연결한 방의 지휘자는 열린 에디터를 묻지 않고 조작해요 (씬 · 에셋 편집 · 빌드 · 패키지 · C# 코드 실행 포함).";

const short: Record<string, string> = {
  Read: "읽기 · 검색 · 외부 에이전트만. 파일 편집과 명령 실행은 없어요.",
  Command: "작업 폴더 편집은 바로 하고, 명령은 카드로 물은 뒤 실행해요.",
  App: "작업 폴더 편집과 명령 실행을 묻지 않고 해요.",
};

/** 권한 단계 설명: 한 줄만 보이고, 전체 규칙은 펼쳐서 본다. */
export function LevelHelp({ level }: { level: LevelJson | undefined }) {
  if (!level) return null;
  return (
    <details className="level-help muted note">
      <summary>{short[level.value] ?? level.label} <span className="link">자세히</span></summary>
      <p>{level.description}</p>
    </details>
  );
}

/** 짧은 안내 아래에 접어 두는 나머지 설명. */
export const More = ({ children }: { children: ReactNode }) => (
  <details className="level-help muted note"><summary><span className="link">자세히</span></summary><p>{children}</p></details>
);
