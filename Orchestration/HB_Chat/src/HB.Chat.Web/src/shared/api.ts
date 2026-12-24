// 서버와 주고받기. 읽기는 JSON, 쓰기는 지금 화면과 같은 Razor 처리기(폼 + 위조 방지 토큰)를 쓴다.

export const roomUrl = (room: string, handler: string) => `/Room/${room}?handler=${handler}`;

async function get(url: string, signal?: AbortSignal): Promise<Response> {
  const res = await fetch(url, { cache: "no-store", signal });
  if (!res.ok) throw new HttpError(res.status, await res.text());
  return res;
}

export const getJson = async <T>(url: string, signal?: AbortSignal) => (await (await get(url, signal)).json()) as T;
export const getText = async (url: string, signal?: AbortSignal) => (await get(url, signal)).text();

export const roomJson = <T>(room: string, handler: string, signal?: AbortSignal) => getJson<T>(roomUrl(room, handler), signal);

export class HttpError extends Error {
  readonly status: number;
  constructor(status: number, text: string) {
    super(text || `요청 실패 ${status}`);
    this.status = status;
  }
}

export const errorText = (e: unknown) => (e instanceof HttpError ? e.message : "서버에 닿지 못했습니다 — 연결을 확인하세요.");

let token: Promise<string> | null = null;
function getToken(): Promise<string> {
  token ??= getJson<{ token: string }>("/v2/token").then((r) => r.token);
  token.catch(() => { token = null; });
  return token;
}

/** 방 처리기로 POST. 실패하면 HttpError(서버가 준 글)를 던진다. */
export async function post(room: string, handler: string, fields: Record<string, string | File>): Promise<Response> {
  const send = async () => {
    const body = new FormData();
    for (const [k, v] of Object.entries(fields)) body.append(k, v);
    body.append("__RequestVerificationToken", await getToken());
    return fetch(roomUrl(room, handler), { method: "POST", body });
  };
  let res = await send();
  let text = res.ok ? "" : await res.text();
  if (res.status === 400 && !text) {
    // 글 없는 400은 처리기 앞에서 토큰이 거절된 것 (서버를 다시 켠 뒤 등) — 토큰을 새로 받아 한 번만 다시
    token = null;
    res = await send();
    text = res.ok ? "" : await res.text();
  }
  if (!res.ok) throw new HttpError(res.status, text);
  return res;
}
