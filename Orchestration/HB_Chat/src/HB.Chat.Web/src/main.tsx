import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { App } from "./App";
import "./shared/theme.css";
import "./shared/base.css";
import "./rooms/rooms.css";
import "./chat/chat.css";
import "./chat/embeds.css";
import "./cards/cards.css";
import "./side/side.css";
import "./pages.css";
import "./layout.css"; // 좁은 창 규칙이 위 모양을 덮으므로 맨 뒤

createRoot(document.getElementById("root")!).render(<StrictMode><App /></StrictMode>);
