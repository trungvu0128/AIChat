import { defineConfig } from "vite";

const backend = "http://localhost:5074";
const proxy = {
  "/api": {
    target: backend,
    changeOrigin: true,
    headers: { Origin: backend }
  }
};

export default defineConfig({
  esbuild: { jsx: "automatic" },
  server: { host: "localhost", port: 5173, strictPort: true, proxy },
  preview: { host: "localhost", port: 5173, strictPort: true, proxy }
});
