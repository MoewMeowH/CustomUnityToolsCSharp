const two = (n: number) => String(n).padStart(2, "0");

/** "12-24 09:05" (이 PC 시각). */
export function shortTime(at: string): string {
  const d = new Date(at);
  return `${two(d.getMonth() + 1)}-${two(d.getDate())} ${two(d.getHours())}:${two(d.getMinutes())}`;
}

/** "12-24 09:05:31" */
export const fullTime = (at: string) => `${shortTime(at)}:${two(new Date(at).getSeconds())}`;
/** "09:05" */
export const clock = (at: string) => shortTime(at).slice(6);

/** 방 목록의 시각: 오늘이면 "09:05", 아니면 "12-24". */
export const listTime = (at: string) => (new Date(at).toDateString() === new Date().toDateString() ? clock(at) : shortTime(at).slice(0, 5));

export const longTime = (at: string) => `${new Date(at).getFullYear()}-${shortTime(at)}`;

const oneDigit = (n: number) => String(Math.round(n * 10) / 10);

export function fileSize(bytes: number): string {
  if (bytes < 1024) return `${bytes}B`;
  return bytes < 1024 * 1024 ? `${oneDigit(bytes / 1024)}KB` : `${oneDigit(bytes / 1024 / 1024)}MB`;
}

/** 토큰 수: 950 · 12K · 1.2M. */
export function tokens(n: number): string {
  if (n < 1000) return String(n);
  const k = Math.round(n / 1000);
  return k < 1000 ? `${k}K` : `${oneDigit(n / 1e6)}M`;
}
