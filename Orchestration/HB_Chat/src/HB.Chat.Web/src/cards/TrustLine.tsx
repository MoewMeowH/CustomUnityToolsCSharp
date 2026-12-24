import { useState } from "react";
import { errorText, post } from "../shared/api";

/** 이 턴은 명령 카드가 뜨지 않는다는 표시와 끄기. 꺼지면 서버가 trust 알림을 보내 사라진다. */
export function TrustLine({ room }: { room: string }) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const off = async () => {
    setBusy(true);
    setError(null);
    try {
      await post(room, "TrustOff", {});
    } catch (e) {
      setBusy(false);
      setError(errorText(e));
    }
  };
  return (
    <div className="trust-line warn-line" role="status">
      <span>이번 턴은 명령을 묻지 않고 바로 실행해요</span>
      <button type="button" className="btn" disabled={busy} onClick={() => void off()}>끄기</button>
      {error && <span className="error-line" role="alert">{error}</span>}
    </div>
  );
}
