// chat.embeds.js가 쓰는 도우미 — 화면(src/HB.Chat.Web의 chat/Body.tsx)이 그보다 먼저 불러온다. 둘은 window.HBChat으로 주고받는다.
(() => {
    "use strict";
    if (!document.querySelector(".app")) return;
    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
    window.HBChat = { el };
})();
