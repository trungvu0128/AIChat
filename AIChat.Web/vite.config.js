import { fileURLToPath } from "node:url";
import { copyFileSync, existsSync, mkdirSync, readdirSync, readFileSync } from "node:fs";
import { dirname, extname, join, resolve } from "node:path";
import { defineConfig } from "vite";

const rootDir = dirname(fileURLToPath(import.meta.url));
const localBackend = "http://localhost:5074";
const proxy = {
  "/api": {
    target: process.env.AICHAT_WEB_PROXY_TARGET ?? localBackend,
    changeOrigin: true,
    ws: true,
    headers: { Origin: localBackend }
  }
};

function resolveVadAssetEntries() {
  const vadDist = resolve(rootDir, "node_modules/@ricky0123/vad-web/dist");
  const ortDist = resolve(rootDir, "node_modules/onnxruntime-web/dist");
  const entries = [];

  if (existsSync(vadDist)) {
    for (const name of readdirSync(vadDist)) {
      if (name.endsWith(".onnx") || name === "vad.worklet.bundle.min.js") {
        entries.push([name, join(vadDist, name)]);
      }
    }
  }

  if (existsSync(ortDist)) {
    for (const name of readdirSync(ortDist)) {
      if (name.startsWith("ort-wasm") && (name.endsWith(".wasm") || name.endsWith(".mjs"))) {
        entries.push([name, join(ortDist, name)]);
      }
    }
  }

  return entries;
}

const VAD_MIME_TYPES = {
  ".onnx": "application/octet-stream",
  ".wasm": "application/wasm",
  ".mjs": "text/javascript; charset=utf-8",
  ".js": "text/javascript; charset=utf-8"
};

function copyVadAssetsPlugin() {
  return {
    name: "copy-vad-assets",
    configureServer(server) {
      const assetMap = new Map(resolveVadAssetEntries());
      server.middlewares.use("/vad", (req, res, next) => {
        const cleanName = (req.url ?? "").split("?")[0].replace(/^\/+/, "");
        const filePath = assetMap.get(cleanName);
        if (!filePath || !existsSync(filePath)) {
          next();
          return;
        }
        const mime = VAD_MIME_TYPES[extname(cleanName)] ?? "application/octet-stream";
        res.setHeader("Content-Type", mime);
        res.end(readFileSync(filePath));
      });
    },
    writeBundle(options) {
      const outDir = options.dir ? resolve(options.dir, "vad") : resolve(rootDir, "dist/vad");
      mkdirSync(outDir, { recursive: true });
      for (const [name, src] of resolveVadAssetEntries()) {
        copyFileSync(src, join(outDir, name));
      }
    }
  };
}

export default defineConfig({
  esbuild: { jsx: "automatic" },
  plugins: [copyVadAssetsPlugin()],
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
