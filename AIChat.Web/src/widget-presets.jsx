export const WIDGET_TEMPLATES = [
  {
    id: "modern",
    name: "Nova Modern",
    tagline: "Trắng tối giản · Viền sắc nét",
    preview: { header: "#182132", accent: "#2563eb", body: "#ffffff" }
  },
  {
    id: "glass",
    name: "Aurora Glass",
    tagline: "Gradient xanh tím · Hiện đại",
    preview: { header: "linear-gradient(135deg, #312e81, #0284c7)", accent: "#4f46e5", body: "#f8faff" }
  },
  {
    id: "luxury",
    name: "Showroom Boutique",
    tagline: "Kem ấm · Vàng đồng sang trọng",
    preview: { header: "#1f1a16", accent: "#b78338", body: "#fcfaf6" }
  },
  {
    id: "midnight",
    name: "Midnight Dark",
    tagline: "Nền tối · Xanh cyan nổi bật",
    preview: { header: "#0b1120", accent: "#38bdf8", body: "#111827" }
  },
  {
    id: "playful",
    name: "Friendly Pop",
    tagline: "San hô tươi sáng · Gần gũi",
    preview: { header: "linear-gradient(135deg, #e11d48, #f97316)", accent: "#e11d48", body: "#fffaf8" }
  }
];

export const BUBBLE_ICONS = [
  { id: "chat", label: "Bong bóng chat" },
  { id: "sparkle", label: "Nova Sparkle" },
  { id: "robot", label: "Trợ lý Robot" },
  { id: "bag", label: "Túi mua sắm" },
  { id: "headset", label: "CSKH 24/7" },
  { id: "bolt", label: "Hỗ trợ nhanh" }
];

export const ACCENT_SWATCHES = [
  { label: "Theo mẫu", value: "" },
  { label: "Xanh dương", value: "#2563eb" },
  { label: "Tím Indigo", value: "#6366f1" },
  { label: "Xanh ngọc", value: "#0d9488" },
  { label: "Vàng đồng", value: "#b78338" },
  { label: "Đỏ san hô", value: "#e11d48" },
  { label: "Than đậm", value: "#1e293b" }
];

export const DEFAULT_WIDGET_CONFIG = {
  siteKey: "",
  template: "modern",
  bubble: "chat",
  accent: "",
  position: "right",
  title: "Trợ lý Nova AI",
  subtitle: "Tư vấn sản phẩm & hỗ trợ 24/7",
  greeting: "Xin chào! Mình có thể giúp bạn tìm sản phẩm, báo giá hoặc giải đáp thắc mắc ngay bây giờ.",
  placeholder: "Nhập câu hỏi của bạn…",
  bubbleLabel: "",
  open: false,
  askName: true,
  useCatalog: true,
  useWebSearch: false
};

const VALID_TEMPLATES = new Set(WIDGET_TEMPLATES.map(item => item.id));
const VALID_BUBBLES = new Set(BUBBLE_ICONS.map(item => item.id));

function cleanText(value, fallback, maxLength) {
  if (typeof value !== "string") return fallback;
  const trimmed = value.trim();
  return trimmed ? trimmed.slice(0, maxLength) : fallback;
}

function cleanAccent(value) {
  if (typeof value !== "string") return "";
  const trimmed = value.trim();
  return /^#[0-9a-f]{3,8}$/i.test(trimmed) ? trimmed : "";
}

function parseBool(value, fallback) {
  if (value === "1" || value === "true") return true;
  if (value === "0" || value === "false") return false;
  return fallback;
}

export function normalizeWidgetConfig(raw) {
  const source = raw && typeof raw === "object" ? raw : {};
  const siteKey = typeof source.siteKey === "string" ? source.siteKey.trim().toLowerCase().slice(0, 64) : "";
  const template = VALID_TEMPLATES.has(source.template) ? source.template : DEFAULT_WIDGET_CONFIG.template;
  const bubble = VALID_BUBBLES.has(source.bubble) ? source.bubble : DEFAULT_WIDGET_CONFIG.bubble;
  const accent = cleanAccent(source.accent);
  const position = source.position === "left" ? "left" : "right";
  const title = cleanText(source.title, DEFAULT_WIDGET_CONFIG.title, 60);
  const subtitle = cleanText(source.subtitle, DEFAULT_WIDGET_CONFIG.subtitle, 90);
  const greeting = cleanText(source.greeting, DEFAULT_WIDGET_CONFIG.greeting, 240);
  const placeholder = cleanText(source.placeholder, DEFAULT_WIDGET_CONFIG.placeholder, 80);
  const bubbleLabel = typeof source.bubbleLabel === "string" ? source.bubbleLabel.trim().slice(0, 28) : "";
  const open = Boolean(source.open);
  const askName = typeof source.askName === "boolean" ? source.askName : true;
  const useCatalog = typeof source.useCatalog === "boolean" ? source.useCatalog : true;
  const useWebSearch = Boolean(source.useWebSearch);
  return { siteKey, template, bubble, accent, position, title, subtitle, greeting, placeholder, bubbleLabel, open, askName, useCatalog, useWebSearch };
}

export function parseWidgetConfig(search = "") {
  const params = new URLSearchParams(search);
  return normalizeWidgetConfig({
    siteKey: params.get("siteKey") ?? "",
    template: params.get("template") ?? DEFAULT_WIDGET_CONFIG.template,
    bubble: params.get("bubble") ?? DEFAULT_WIDGET_CONFIG.bubble,
    accent: params.get("accent") ?? "",
    position: params.get("position") ?? DEFAULT_WIDGET_CONFIG.position,
    title: params.get("title") ?? DEFAULT_WIDGET_CONFIG.title,
    subtitle: params.get("subtitle") ?? DEFAULT_WIDGET_CONFIG.subtitle,
    greeting: params.get("greeting") ?? DEFAULT_WIDGET_CONFIG.greeting,
    placeholder: params.get("placeholder") ?? DEFAULT_WIDGET_CONFIG.placeholder,
    bubbleLabel: params.get("bubbleLabel") ?? "",
    open: parseBool(params.get("open"), DEFAULT_WIDGET_CONFIG.open),
    askName: parseBool(params.get("askName"), DEFAULT_WIDGET_CONFIG.askName),
    useCatalog: parseBool(params.get("useCatalog"), DEFAULT_WIDGET_CONFIG.useCatalog),
    useWebSearch: parseBool(params.get("useWebSearch"), DEFAULT_WIDGET_CONFIG.useWebSearch)
  });
}

export function parseExplicitWidgetOverrides(search = "") {
  const params = new URLSearchParams(search);
  const overrides = {};
  if (params.has("siteKey")) overrides.siteKey = params.get("siteKey") ?? "";
  if (params.has("template")) overrides.template = params.get("template") ?? "";
  if (params.has("bubble")) overrides.bubble = params.get("bubble") ?? "";
  if (params.has("accent")) overrides.accent = params.get("accent") ?? "";
  if (params.has("position")) overrides.position = params.get("position") ?? "";
  if (params.has("title")) overrides.title = params.get("title") ?? "";
  if (params.has("subtitle")) overrides.subtitle = params.get("subtitle") ?? "";
  if (params.has("greeting")) overrides.greeting = params.get("greeting") ?? "";
  if (params.has("placeholder")) overrides.placeholder = params.get("placeholder") ?? "";
  if (params.has("bubbleLabel")) overrides.bubbleLabel = params.get("bubbleLabel") ?? "";
  if (params.has("open")) overrides.open = parseBool(params.get("open"), DEFAULT_WIDGET_CONFIG.open);
  if (params.has("askName")) overrides.askName = parseBool(params.get("askName"), DEFAULT_WIDGET_CONFIG.askName);
  if (params.has("useCatalog")) overrides.useCatalog = parseBool(params.get("useCatalog"), DEFAULT_WIDGET_CONFIG.useCatalog);
  if (params.has("useWebSearch")) overrides.useWebSearch = parseBool(params.get("useWebSearch"), DEFAULT_WIDGET_CONFIG.useWebSearch);
  return overrides;
}

export function buildWidgetUrl(origin, rawConfig) {
  const config = normalizeWidgetConfig(rawConfig);
  const params = new URLSearchParams();
  if (config.siteKey) params.set("siteKey", config.siteKey);
  if (config.template !== DEFAULT_WIDGET_CONFIG.template) params.set("template", config.template);
  if (config.bubble !== DEFAULT_WIDGET_CONFIG.bubble) params.set("bubble", config.bubble);
  if (config.accent) params.set("accent", config.accent);
  if (config.position !== DEFAULT_WIDGET_CONFIG.position) params.set("position", config.position);
  if (config.title !== DEFAULT_WIDGET_CONFIG.title) params.set("title", config.title);
  if (config.subtitle !== DEFAULT_WIDGET_CONFIG.subtitle) params.set("subtitle", config.subtitle);
  if (config.greeting !== DEFAULT_WIDGET_CONFIG.greeting) params.set("greeting", config.greeting);
  if (config.placeholder !== DEFAULT_WIDGET_CONFIG.placeholder) params.set("placeholder", config.placeholder);
  if (config.bubbleLabel) params.set("bubbleLabel", config.bubbleLabel);
  if (config.open) params.set("open", "1");
  if (!config.askName) params.set("askName", "false");
  if (!config.useCatalog) params.set("useCatalog", "false");
  if (config.useWebSearch) params.set("useWebSearch", "true");
  const query = params.toString();
  const base = origin ? origin.replace(/\/$/, "") : "";
  return `${base}/widget.html${query ? `?${query}` : ""}`;
}

export function widgetDimensions(config) {
  const normalized = normalizeWidgetConfig(config);
  return {
    collapsedWidth: normalized.bubbleLabel ? 216 : 88,
    collapsedHeight: 88,
    expandedWidth: 410,
    expandedHeight: 640
  };
}

export function buildEmbedSnippets(origin, rawConfig) {
  const config = normalizeWidgetConfig(rawConfig);
  const iframeUrl = buildWidgetUrl(origin, config);
  const baseOrigin = origin ? origin.replace(/\/$/, "") : "";
  const siteOnlyUrl = config.siteKey
    ? `${baseOrigin}/widget.html?siteKey=${encodeURIComponent(config.siteKey)}`
    : iframeUrl;
  const side = config.position === "left" ? "left:16px" : "right:16px";
  const dims = widgetDimensions(config);
  const initialW = config.open ? `${dims.expandedWidth}px` : `${dims.collapsedWidth}px`;
  const initialH = config.open ? `${dims.expandedHeight}px` : `${dims.collapsedHeight}px`;

  function wrapAutoResize(targetUrl) {
    return `<iframe
  id="nova-chat-widget"
  src="${targetUrl}"
  title="${config.title.replace(/"/g, "&quot;")}"
  allow="clipboard-write"
  style="position:fixed;bottom:16px;${side};width:${initialW};height:${initialH};max-width:calc(100vw - 24px);max-height:calc(100vh - 24px);border:0;background:transparent;z-index:2147483647;color-scheme:normal;transition:width .22s ease,height .22s ease;"
></iframe>
<script>
  window.addEventListener("message", function (event) {
    if (!event.data || event.data.type !== "nova-widget:resize") return;
    var frame = document.getElementById("nova-chat-widget");
    if (!frame || event.source !== frame.contentWindow) return;
    frame.style.width = event.data.open ? "min(calc(100vw - 24px), " + event.data.width + "px)" : event.data.width + "px";
    frame.style.height = event.data.open ? "min(calc(100vh - 24px), " + event.data.height + "px)" : event.data.height + "px";
  });
</script>`;
  }

  const iframeAutoResize = wrapAutoResize(iframeUrl);
  const iframeSiteKeyOnly = wrapAutoResize(siteOnlyUrl);

  const openUrl = buildWidgetUrl(origin, { ...config, open: true });
  const iframeOnly = `<iframe
  src="${openUrl}"
  title="${config.title.replace(/"/g, "&quot;")}"
  allow="clipboard-write"
  style="position:fixed;bottom:16px;${side};width:min(calc(100vw - 24px), 410px);height:min(calc(100vh - 24px), 640px);border:0;background:transparent;z-index:2147483647;color-scheme:normal;"
></iframe>`;

  return { iframeUrl, siteOnlyUrl, iframeSiteKeyOnly, iframeAutoResize, iframeOnly };
}

export function BubbleIcon({ name = "chat", size = 24 }) {
  const common = { width: size, height: size, viewBox: "0 0 24 24", fill: "none", "aria-hidden": "true" };
  switch (name) {
    case "sparkle":
      return (
        <svg {...common}>
          <path d="M12 2.5L14.3 9.2L21 11.5L14.3 13.8L12 20.5L9.7 13.8L3 11.5L9.7 9.2L12 2.5Z"
            stroke="currentColor" strokeWidth="1.9" strokeLinejoin="round" />
          <path d="M18.5 4.2L19.2 6.2L21.2 6.9L19.2 7.6L18.5 9.6L17.8 7.6L15.8 6.9L17.8 6.2L18.5 4.2Z"
            fill="currentColor" />
        </svg>
      );
    case "robot":
      return (
        <svg {...common}>
          <path d="M12 3v3" stroke="currentColor" strokeWidth="1.9" strokeLinecap="round" />
          <circle cx="12" cy="2.5" r="1" fill="currentColor" />
          <rect x="4" y="6" width="16" height="13" rx="4.5" stroke="currentColor" strokeWidth="1.9" />
          <circle cx="9.2" cy="12" r="1.4" fill="currentColor" />
          <circle cx="14.8" cy="12" r="1.4" fill="currentColor" />
          <path d="M9.2 15.6c.8.6 1.8.9 2.8.9s2-.3 2.8-.9" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" />
        </svg>
      );
    case "bag":
      return (
        <svg {...common}>
          <path d="M6.5 8h11l1 11.5a1.5 1.5 0 0 1-1.5 1.5H7a1.5 1.5 0 0 1-1.5-1.5L6.5 8Z"
            stroke="currentColor" strokeWidth="1.9" strokeLinejoin="round" />
          <path d="M9 8V6.5a3 3 0 0 1 6 0V8" stroke="currentColor" strokeWidth="1.9" strokeLinecap="round" />
          <path d="M9.5 12.2v.6M14.5 12.2v.6" stroke="currentColor" strokeWidth="2" strokeLinecap="round" />
        </svg>
      );
    case "headset":
      return (
        <svg {...common}>
          <path d="M4.5 13v-1a7.5 7.5 0 0 1 15 0v1" stroke="currentColor" strokeWidth="1.9" strokeLinecap="round" />
          <rect x="3.5" y="12.5" width="3.5" height="5.5" rx="1.5" stroke="currentColor" strokeWidth="1.8" />
          <rect x="17" y="12.5" width="3.5" height="5.5" rx="1.5" stroke="currentColor" strokeWidth="1.8" />
          <path d="M18.5 18v.8a2.7 2.7 0 0 1-2.7 2.7H13" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" />
        </svg>
      );
    case "bolt":
      return (
        <svg {...common}>
          <path d="M13.2 2.5L5.5 13h5.8l-.8 8.5L18.5 11h-5.8l.5-8.5Z"
            stroke="currentColor" strokeWidth="1.9" strokeLinejoin="round" />
        </svg>
      );
    default:
      return (
        <svg {...common}>
          <path d="M4.5 6.5A3.5 3.5 0 0 1 8 3h8a3.5 3.5 0 0 1 3.5 3.5v6.2A3.5 3.5 0 0 1 16 16.2H9.6L5 19.8v-3.7A3.5 3.5 0 0 1 4.5 12.7V6.5Z"
            stroke="currentColor" strokeWidth="1.9" strokeLinejoin="round" />
          <circle cx="9.2" cy="9.6" r="1.1" fill="currentColor" />
          <circle cx="12" cy="9.6" r="1.1" fill="currentColor" />
          <circle cx="14.8" cy="9.6" r="1.1" fill="currentColor" />
        </svg>
      );
  }
}
