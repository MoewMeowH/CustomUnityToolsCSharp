import type { PostedJson } from "../api-types";

// 서버와 주고받기. 읽기는 JSON, 쓰기는 지금 화면과 같은 Razor 처리기(폼 + 위조 방지 토큰)를 쓴다.

export const roomUrl = (room: string, handler: string) => `/Room/${room}?handler=${handler}`;

async function get(url: string, signal?: AbortSignal): Promise<Response> {
  const res = await fetch(url, { cache: "no-store", signal });
  if (!res.ok) throw new HttpError(res.status, await failText(res));
  return res;
}

/** 실패한 답의 글. JSON을 받겠다고 한 요청에는 서버가 글을 따옴표로 싼 JSON 문자열로 주므로 푼다. */
async function failText(res: Response): Promise<string> {
  const text = await res.text();
  if (!res.headers.get("content-type")?.includes("json")) return text;
  const value: unknown = JSON.parse(text || '""');
  return typeof value === "string" ? value : text;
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

export const errorText = (e: unknown) => (e instanceof HttpError ? e.message : "서버에 닿지 못했어요 — 연결을 확인하세요.");

let token: Promise<string> | null = null;
function getToken(): Promise<string> {
  token ??= getJson<{ token: string }>("/v2/token").then((r) => r.token);
  token.catch(() => { token = null; });
  return token;
}

/** 보낼 칸들 — 배열은 같은 이름으로 여러 번. */
export type Fields = Record<string, string | File | string[]>;

/** 방 처리기로 POST. 실패하면 HttpError(서버가 준 글)를 던진다. */
export const post = (room: string, handler: string, fields: Fields) => postTo(roomUrl(room, handler), fields);

/** 첫 화면("/") · 설정("/Settings") 처리기로 POST. */
export const postPage = async (page: "/" | "/Settings", handler: string, fields: Fields = {}) =>
  (await (await postTo(`${page}?handler=${handler}`, fields)).json()) as PostedJson;

export async function postTo(url: string, fields: Fields, signal?: AbortSignal): Promise<Response> {
  const send = async () => {
    const body = new FormData();
    for (const [k, v] of Object.entries(fields)) for (const one of Array.isArray(v) ? v : [v]) body.append(k, one);
    body.append("__RequestVerificationToken", await getToken());
    return fetch(url, { method: "POST", body, headers: { Accept: "application/json" }, signal });
  };
  let res = await send();
  let text = res.ok ? "" : await failText(res);
  if (res.status === 400 && !text) {
    // 글 없는 400은 처리기 앞에서 토큰이 거절된 것 (서버를 다시 켠 뒤 등) — 토큰을 새로 받아 한 번만 다시
    token = null;
    res = await send();
    text = res.ok ? "" : await failText(res);
  }
  if (!res.ok) throw new HttpError(res.status, text);
  return res;
}
