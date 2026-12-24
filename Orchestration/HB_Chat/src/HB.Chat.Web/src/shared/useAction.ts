import { useState } from "react";
import { errorText, post } from "./api";

/** 단추 하나의 서버 요청: 보내는 동안 busy, 실패하면 글. 성공 여부를 돌려준다. */
export function useAction(room: string) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const run = async (handler: string, fields: Record<string, string> = {}) => {
    setBusy(true);
    setError(null);
    try {
      await post(room, handler, fields);
      return true;
    } catch (e) {
      setError(errorText(e));
      return false;
    } finally {
      setBusy(false);
    }
  };
  return { busy, error, run };
}
