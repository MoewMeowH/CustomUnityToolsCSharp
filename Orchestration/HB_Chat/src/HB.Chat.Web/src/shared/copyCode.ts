/** 코드 블록의 복사 단추(.copy)를 눌렀으면 복사하고 true. */
export function copyCode(target: Element): boolean {
  const button = target.closest(".copy");
  const pre = button?.closest("pre");
  if (!button || !pre) return false;
  navigator.clipboard.writeText((pre.querySelector("code") ?? pre).textContent ?? "").then(() => {
    button.classList.add("copied");
    setTimeout(() => button.classList.remove("copied"), 1500);
  }, () => { /* 복사 권한이 없으면 표시가 바뀌지 않는다 */ });
  return true;
}
