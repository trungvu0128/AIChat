import { defineConfig } from "vite";

const localBackend = "http://localhost:5074";
const proxy = {
  "/api": {
    target: process.env.AICHAT_WEB_PROXY_TARGET ?? localBackend,
    changeOrigin: true,
    headers: { Origin: localBackend }
  }
};

export default defineConfig({
  esbuild: { jsx: "automatic" },
  server: { host: "localhost", port: 5173, strictPort: true, proxy },
  preview: { host: "localhost", port: 5173, strictPort: true, proxy }
});
