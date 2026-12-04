import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import { defineConfig } from "vite";

const rootDir = dirname(fileURLToPath(import.meta.url));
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
  build: {
    rollupOptions: {
      input: {
        main: resolve(rootDir, "index.html"),
        widget: resolve(rootDir, "widget.html"),
        embedDemo: resolve(rootDir, "embed-demo.html")
      }
    }
  },
  server: { host: "localhost", port: 5173, strictPort: true, proxy },
  preview: { host: "localhost", port: 5173, strictPort: true, proxy }
});
