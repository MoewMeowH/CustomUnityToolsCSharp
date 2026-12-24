import react from "@vitejs/plugin-react";
import { defineConfig } from "vite";

// 결과는 HB.Chat의 wwwroot/v2 (git 제외) — 서버가 /v2/assets/…로 준다
export default defineConfig({
  base: "/v2/",
  plugins: [react()],
  build: { outDir: "../HB.Chat/wwwroot/v2", emptyOutDir: true },
});
