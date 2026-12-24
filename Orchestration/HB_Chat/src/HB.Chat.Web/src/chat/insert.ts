import { createContext } from "react";

/** 곁칸의 글을 입력칸에 넣기 (보내지 않는다). */
export const InsertContext = createContext<(text: string) => void>(() => {});
