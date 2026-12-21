const allCatalogKinds = ["product", "service", "knowledge"];

export const REASONING_EFFORTS = [
  { value: "low", label: "Thấp" },
  { value: "medium", label: "Vừa" },
  { value: "high", label: "Cao" },
  { value: "xhigh", label: "Rất cao" }
];

const validEffortSet = new Set(REASONING_EFFORTS.map(item => item.value));

export function normalizeReasoningEffort(raw) {
  if (typeof raw !== "string") return "medium";
  const key = raw.trim().toLowerCase();
  if (key === "extra_high" || key === "extra-high" || key === "extrahigh") return "xhigh";
  return validEffortSet.has(key) ? key : "medium";
}

export const defaultChatSettings = {
  channel: "web",
  domain: "",
  siteKey: "",
  useCatalog: true,
  catalogKinds: [...allCatalogKinds],
  useWebSearch: false,
  sttLanguage: "auto",
  ttsModel: "",
  visionEnabled: true,
  thinkingEnabled: true,
  reasoningEffort: "medium",
  addOns: []
};

export function normalizeSettings(raw) {
  const source = raw && typeof raw === "object" ? raw : {};
  const channel = source.channel === "robot" || source.channel === "api" ? source.channel : "web";
  const domain = typeof source.domain === "string" ? source.domain.slice(0, 80) : "";
  const siteKey = typeof source.siteKey === "string" ? source.siteKey.trim().toLowerCase().slice(0, 64) : "";
  const useCatalog = typeof source.useCatalog === "boolean" ? source.useCatalog : true;
  const useWebSearch = typeof source.useWebSearch === "boolean" ? source.useWebSearch : false;
  const sttLanguage = source.sttLanguage === "vi" || source.sttLanguage === "en" ? source.sttLanguage : "auto";
  const ttsModel = typeof source.ttsModel === "string" ? source.ttsModel.trim().slice(0, 120) : "";
  const visionEnabled = typeof source.visionEnabled === "boolean" ? source.visionEnabled : true;
  const thinkingEnabled = typeof source.thinkingEnabled === "boolean" ? source.thinkingEnabled : true;
  const reasoningEffort = normalizeReasoningEffort(source.reasoningEffort);
  const validKinds = Array.isArray(source.catalogKinds)
    ? source.catalogKinds.filter(kind => allCatalogKinds.includes(kind))
    : [];
  const catalogKinds = validKinds.length > 0 ? Array.from(new Set(validKinds)) : [...allCatalogKinds];
  const addOns = Array.isArray(source.addOns)
    ? source.addOns.slice(0, 10).map(item => ({
      id: typeof item?.id === "string" ? item.id : crypto.randomUUID(),
      name: typeof item?.name === "string" ? item.name.slice(0, 64) : "",
      content: typeof item?.content === "string" ? item.content.slice(0, 4000) : "",
      priority: Number.isFinite(Number(item?.priority)) ? Math.max(-100, Math.min(1000, Math.trunc(Number(item.priority)))) : 50,
      enabled: item?.enabled !== false
    }))
    : [];
  return {
    channel,
    domain,
    siteKey,
    useCatalog,
    catalogKinds,
    useWebSearch,
    sttLanguage,
    ttsModel,
    visionEnabled,
    thinkingEnabled,
    reasoningEffort,
    addOns
  };
}

export function activeAddOns(addOns) {
  return (addOns ?? [])
    .filter(item => item?.enabled !== false && item.name?.trim() && item.content?.trim())
    .slice(0, 10)
    .map(item => ({
      name: item.name.trim(),
      content: item.content,
      priority: Number.isFinite(Number(item.priority)) ? Math.trunc(Number(item.priority)) : 50
    }));
}

export function buildChatQuery(settings) {
  const normalized = normalizeSettings(settings);
  const params = new URLSearchParams();
  if (normalized.channel !== "web") params.set("channel", normalized.channel);
  if (normalized.domain.trim()) params.set("domain", normalized.domain.trim());
  if (normalized.siteKey) params.set("siteKey", normalized.siteKey);
  if (!normalized.useCatalog) params.set("useCatalog", "false");
  if (normalized.useCatalog && normalized.catalogKinds.length < allCatalogKinds.length) {
    params.set("catalogKinds", normalized.catalogKinds.join(","));
  }
  if (normalized.useWebSearch) params.set("useWebSearch", "true");
  if (!normalized.visionEnabled) params.set("vision", "false");
  if (normalized.channel !== "robot") {
    if (!normalized.thinkingEnabled) params.set("thinkingEnabled", "false");
    else if (normalized.reasoningEffort !== "medium") params.set("reasoningEffort", normalized.reasoningEffort);
  }
  const query = params.toString();
  return query ? `?${query}` : "";
}

export async function fetchAdminSession(signal) {
  const response = await fetch("/api/admin/session", { signal });
  if (!response.ok) throw new Error(`Không kiểm tra được phiên đăng nhập (HTTP ${response.status}).`);
  return await response.json();
}

export async function loginAdmin(credentials, signal) {
  const payload = typeof credentials === "string" ? { key: credentials } : credentials;
  const response = await fetch("/api/admin/login", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
    signal
  });
  const data = await response.json().catch(() => null);
  if (!response.ok) {
    if (response.status === 429) throw new Error(data?.error ?? "Thử đăng nhập quá nhiều lần. Vui lòng đợi ít phút.");
    throw new Error(data?.error ?? "Thông tin đăng nhập không đúng.");
  }
  return data;
}

export async function bootstrapAdmin(payload, signal) {
  const response = await fetch("/api/admin/bootstrap", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
    signal
  });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error ?? `Không tạo được Super Admin (HTTP ${response.status}).`);
  return data;
}

export async function logoutAdmin(signal) {
  await fetch("/api/admin/logout", { method: "POST", signal });
}

export async function fetchAdminUsers(signal) {
  const response = await fetch("/api/admin/users", { signal });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error ?? `Không tải được danh sách Admin (HTTP ${response.status}).`);
  return Array.isArray(data?.users) ? data.users : [];
}

export async function createAdminUser(payload, signal) {
  const response = await fetch("/api/admin/users", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
    signal
  });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error ?? `Không tạo được tài khoản (HTTP ${response.status}).`);
  return data?.user;
}

export async function updateAdminUser(id, payload, signal) {
  const response = await fetch(`/api/admin/users/${encodeURIComponent(id)}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
    signal
  });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error ?? `Không cập nhật được tài khoản (HTTP ${response.status}).`);
  return data?.user;
}

export async function deleteAdminUser(id, signal) {
  const response = await fetch(`/api/admin/users/${encodeURIComponent(id)}`, {
    method: "DELETE",
    signal
  });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error ?? `Không xóa được tài khoản (HTTP ${response.status}).`);
}

export async function fetchCapabilities(signal) {
  const response = await fetch("/api/chat/capabilities", { signal });
  if (!response.ok) throw new Error(`Không tải được cấu hình backend (HTTP ${response.status}).`);
  return await response.json();
}

function normalizePersistedChat(chat) {
  return {
    id: chat.id ?? crypto.randomUUID(),
    name: typeof chat.name === "string" ? chat.name : "Chat chưa đặt tên",
    pinned: Boolean(chat.pinned),
    context: typeof chat.context === "string" ? chat.context : "",
    settings: normalizeSettings(chat.settings),
    memory: chat.memory?.summary ? { summary: chat.memory.summary, covered: chat.memory.covered ?? 0 } : null,
    updatedAt: chat.updatedAt ?? new Date().toISOString(),
    messages: Array.isArray(chat.messages) ? chat.messages : []
  };
}

function serializePersistedChat(chat) {
  return {
    id: chat.id,
    name: chat.name ?? "",
    pinned: Boolean(chat.pinned),
    context: chat.context ?? "",
    settings: normalizeSettings(chat.settings),
    memory: chat.memory ?? null,
    updatedAt: chat.updatedAt ?? new Date().toISOString(),
    messages: (chat.messages ?? []).map(message => ({
      role: message.role === "user" ? "user" : "assistant",
      text: message.text ?? "",
      reasoning: typeof message.reasoning === "string" && message.reasoning.trim() ? message.reasoning : null,
      thumbnail: message.thumbnail ?? null,
      imageOnly: Boolean(message.imageOnly),
      products: message.products ?? null,
      sources: message.sources ?? null,
      images: message.images ?? null,
      elapsedMs: Number.isFinite(message.elapsedMs) ? Math.trunc(message.elapsedMs) : null,
      sentAt: message.sentAt ?? null
    }))
  };
}

export const ADMIN_UNAUTHORIZED_EVENT = "aichat:admin-unauthorized";

function assertAdminResponse(response, fallbackMessage, { allowNotFound = false, data = null } = {}) {
  if (response.status === 401 && typeof window !== "undefined") {
    window.dispatchEvent(new CustomEvent(ADMIN_UNAUTHORIZED_EVENT));
  }
  if (!response.ok && !(allowNotFound && response.status === 404)) {
    throw new Error(data?.error ?? `${fallbackMessage} (HTTP ${response.status}).`);
  }
}

export async function fetchPersistedChats(query = "", signal) {
  const url = query.trim() ? `/api/chats?q=${encodeURIComponent(query.trim())}` : "/api/chats";
  const response = await fetch(url, { signal });
  assertAdminResponse(response, "Không tải được lịch sử chat");
  const data = await response.json();
  return Array.isArray(data?.chats) ? data.chats.map(normalizePersistedChat) : [];
}

export async function importPersistedChats(chats, signal) {
  const response = await fetch("/api/chats/import", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ chats: chats.map(serializePersistedChat) }),
    signal
  });
  assertAdminResponse(response, "Không đồng bộ được lịch sử chat");
  return await response.json();
}

export async function savePersistedChat(chat, signal) {
  const response = await fetch(`/api/chats/${encodeURIComponent(chat.id)}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(serializePersistedChat(chat)),
    signal
  });
  assertAdminResponse(response, "Không lưu được cuộc trò chuyện");
  const data = await response.json();
  return data?.chat ? normalizePersistedChat(data.chat) : chat;
}

export async function patchPersistedChat(id, patch, signal) {
  const body = { ...patch };
  if (body.settings) body.settings = normalizeSettings(body.settings);
  const response = await fetch(`/api/chats/${encodeURIComponent(id)}`, {
    method: "PATCH",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
    signal
  });
  assertAdminResponse(response, "Không cập nhật được cuộc trò chuyện", { allowNotFound: true });
}

export async function deletePersistedChat(id, signal) {
  const response = await fetch(`/api/chats/${encodeURIComponent(id)}`, {
    method: "DELETE",
    signal
  });
  assertAdminResponse(response, "Không xóa được cuộc trò chuyện", { allowNotFound: true });
}

export async function previewPrompt({ context, settings }, signal) {
  const normalized = normalizeSettings(settings);
  const response = await fetch("/api/chat/prompt-preview", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      context,
      channel: normalized.channel,
      domain: normalized.domain.trim() || null,
      siteKey: normalized.siteKey || null,
      addOns: activeAddOns(normalized.addOns),
      useCatalog: normalized.useCatalog,
      catalogKinds: normalized.useCatalog ? normalized.catalogKinds : null,
      useWebSearch: normalized.useWebSearch
    }),
    signal
  });
  const data = await response.json().catch(() => null);
  assertAdminResponse(response, "Không xem trước được prompt", { data });
  return data;
}

export async function fetchShops(signal) {
  const response = await fetch("/api/shops", { signal });
  const data = await response.json().catch(() => null);
  assertAdminResponse(response, "Không tải được danh sách shop", { data });
  return Array.isArray(data?.shops) ? data.shops : [];
}

export async function createShop(payload, signal) {
  const response = await fetch("/api/shops", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
    signal
  });
  const data = await response.json().catch(() => null);
  assertAdminResponse(response, "Không lưu được shop", { data });
  return data?.shop;
}

export async function deleteShop(siteKey, signal) {
  const response = await fetch(`/api/shops/${encodeURIComponent(siteKey)}`, {
    method: "DELETE",
    signal
  });
  const data = await response.json().catch(() => null);
  assertAdminResponse(response, "Không xóa được shop", { data });
}

export async function seedDemoShops(signal) {
  const response = await fetch("/api/shops/seed-demos", {
    method: "POST",
    signal
  });
  const data = await response.json().catch(() => null);
  assertAdminResponse(response, "Không nạp được shop mẫu", { data });
  return Array.isArray(data?.shops) ? data.shops : [];
}

export async function importShopCatalog(siteKey, file, { replaceAll = false, signal } = {}) {
  const form = new FormData();
  form.append("file", file, file.name);
  form.append("replaceAll", String(Boolean(replaceAll)));
  const response = await fetch(`/api/shops/${encodeURIComponent(siteKey)}/catalog/import`, {
    method: "POST",
    body: form,
    signal: signal ?? AbortSignal.timeout(60000)
  });
  const data = await response.json().catch(() => null);
  assertAdminResponse(response, "Không import được dataset", { data });
  return data;
}

export async function fetchShopCatalog(siteKey, { kind = "", q = "" } = {}, signal) {
  const params = new URLSearchParams();
  if (kind) params.set("kind", kind);
  if (q.trim()) params.set("q", q.trim());
  const qs = params.toString();
  const response = await fetch(`/api/shops/${encodeURIComponent(siteKey)}/catalog${qs ? `?${qs}` : ""}`, { signal });
  const data = await response.json().catch(() => null);
  assertAdminResponse(response, "Không tải được danh mục shop", { data });
  return data;
}

export async function fetchShopWidgetConfig(siteKey, signal) {
  const response = await fetch(`/api/shops/${encodeURIComponent(siteKey)}/widget`, { signal });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error ?? `Không tải được cấu hình widget (HTTP ${response.status}).`);
  return data;
}

export async function saveShopWidgetConfig(siteKey, widgetConfig, signal) {
  const response = await fetch(`/api/shops/${encodeURIComponent(siteKey)}/widget`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(widgetConfig),
    signal
  });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error ?? `Không lưu được cấu hình widget (HTTP ${response.status}).`);
  return data?.shop;
}

export async function streamRobotReply(messages, onDelta, signal, onStatus, options = {}) {
  const body = {
    messages: messages.map(({ role, text }) => ({ role, text })),
    thinkingEnabled: false,
    reasoningEffort: "none"
  };
  if (typeof options?.useWebSearch === "boolean") {
    body.useWebSearch = options.useWebSearch;
  }

  const response = await fetch("/api/robot/chat", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
    signal: signal ?? AbortSignal.timeout(90000)
  });
  if (!response.ok || !response.body) {
    throw new Error(`Không kết nối được Robot API (HTTP ${response.status}).`);
  }

  let buffer = "";
  let fullText = "";
  let completion;
  for await (const chunk of response.body.pipeThrough(new TextDecoderStream())) {
    const lines = (buffer + chunk).split("\n");
    buffer = lines.pop();
    for (const line of lines) {
      if (!line) continue;
      const event = JSON.parse(line);
      if (event.error) throw new Error(event.error);
      if (event.status) onStatus?.(event.status);
      if (event.delta) {
        fullText += event.delta;
        onDelta?.(event.delta);
      }
      if (event.done) completion = event;
    }
  }
  if (!completion) throw new Error("Phản hồi Robot bị gián đoạn.");
  return {
    text: visibleAssistantText(fullText) || fullText,
    actions: completion.actions ?? [],
    sources: completion.sources ?? [],
    images: completion.images ?? [],
    elapsedMs: completion.elapsedMs ?? null
  };
}

export async function queryCatalogPlayground(payload, signal) {
  const response = await fetch("/api/chat/playground/catalog", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
    signal
  });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error ?? `Không tra cứu được catalog (HTTP ${response.status}).`);
  return data;
}

export async function queryWebSearchPlayground(payload, signal) {
  const response = await fetch("/api/chat/playground/web-search", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
    signal
  });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error ?? `Không tìm kiếm được web (HTTP ${response.status}).`);
  return data;
}

export async function transcribeAudio(file, { language, prompt, signal } = {}) {
  const form = new FormData();
  form.append("file", file, file.name || "recording.webm");
  if (language) form.append("language", language);
  if (prompt) form.append("prompt", prompt);

  const response = await fetch("/api/chat/stt", {
    method: "POST",
    body: form,
    signal: signal ?? AbortSignal.timeout(50000)
  });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error ?? `Không nhận diện được giọng nói (HTTP ${response.status}).`);
  return data;
}

const VIET_EXTENDED_RE = /[\u1EA0-\u1EF9đĐăĂơƠưƯ]/u;
const ACCENTED_CHAR_RE = /[\u00C0-\u024F\u1E00-\u1EFF]/u;

export function inferSpeechLanguage(text, preferredLanguage) {
  const value = String(text ?? "").trim();
  if (!value) {
    return preferredLanguage && preferredLanguage !== "auto" ? preferredLanguage : undefined;
  }

  const words = value.match(/\p{L}+/gu) ?? [];
  let accentedWords = 0;
  let strongVn = false;
  for (const w of words) {
    if (VIET_EXTENDED_RE.test(w)) {
      strongVn = true;
      accentedWords += 1;
    } else if (ACCENTED_CHAR_RE.test(w)) {
      accentedWords += 1;
    }
  }

  if (accentedWords > 0 && words.length > 0) {
    const ratio = accentedWords / words.length;
    if ((words.length <= 4 && strongVn) || ratio >= 0.3) return "vi";
  }

  const asciiWords = words.filter(w => /^[A-Za-z]+$/.test(w));
  const asciiLetters = asciiWords.reduce((sum, w) => sum + w.length, 0);
  if (asciiWords.length >= 3 && asciiLetters >= 8) return "en";
  if (preferredLanguage && preferredLanguage !== "auto") return preferredLanguage;
  return undefined;
}

export async function synthesizeSpeech(input, { model, language, signal } = {}) {
  const effectiveLanguage = inferSpeechLanguage(input, language);
  const response = await fetch("/api/chat/tts", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      input,
      ...(model ? { model } : {}),
      ...(effectiveLanguage ? { language: effectiveLanguage } : {})
    }),
    signal: signal ?? AbortSignal.timeout(30000)
  });
  if (!response.ok) {
    const data = await response.json().catch(() => null);
    throw new Error(data?.error ?? `Không tạo được giọng nói (HTTP ${response.status}).`);
  }
  return await response.blob();
}

export async function fetchTtsVoices(signal, refresh = false) {
  const url = refresh ? "/api/chat/tts/voices?refresh=true" : "/api/chat/tts/voices";
  const response = await fetch(url, { signal: signal ?? AbortSignal.timeout(16000) });
  if (!response.ok) return [];
  const data = await response.json().catch(() => null);
  return Array.isArray(data?.voices) ? data.voices : [];
}

let lastVoiceWarmupAt = 0;

export function warmupVoiceEngine({ minIntervalMs = 45000, force = false } = {}) {
  const now = Date.now();
  if (!force && lastVoiceWarmupAt > 0 && now - lastVoiceWarmupAt < minIntervalMs) {
    return;
  }
  lastVoiceWarmupAt = now;
  // Temporarily disabled warmup ping to modal.com:
  // fetch("/api/chat/tts/warmup", { method: "POST" }).catch(() => {});
}

const prefetchedYouTubeIds = new Map();
const YOUTUBE_PREFETCH_TTL_MS = 15 * 60 * 1000;

export function prefetchYouTubeAudio(videoId) {
  const cleanId = typeof videoId === "string" ? videoId.trim() : "";
  if (!/^[A-Za-z0-9_-]{11}$/.test(cleanId)) return;
  const now = Date.now();
  const prevAt = prefetchedYouTubeIds.get(cleanId);
  if (prevAt && now - prevAt < YOUTUBE_PREFETCH_TTL_MS) return;
  if (prefetchedYouTubeIds.size >= 100) {
    for (const [id, at] of prefetchedYouTubeIds) {
      if (now - at >= YOUTUBE_PREFETCH_TTL_MS) prefetchedYouTubeIds.delete(id);
    }
  }
  prefetchedYouTubeIds.set(cleanId, now);
  fetch(`/api/robot/youtube-audio/${encodeURIComponent(cleanId)}/prefetch`, { method: "POST" }).catch(() => {});
}

export async function cloneTtsVoice({ name, file, refText, signal } = {}) {
  const form = new FormData();
  form.append("name", name);
  form.append("file", file, file.name || "voice.wav");
  if (refText) form.append("refText", refText);
  const response = await fetch("/api/chat/tts/clone", {
    method: "POST",
    body: form,
    signal: signal ?? AbortSignal.timeout(45000)
  });
  const data = await response.json().catch(() => null);
  assertAdminResponse(response, "Không clone được giọng", { data });
  return data;
}

export function stripMarkdownForSpeech(text) {
  return String(text ?? "")
    .replace(/```[\s\S]*?```/g, " ")
    .replace(/`([^`]+)`/g, "$1")
    .replace(/!\[[^\]]*\]\([^)]+\)/g, " ")
    .replace(/\[([^\]]+)\]\([^)]+\)/g, "$1")
    .replace(/https?:\/\/\S+/g, " ")
    .replace(/(^|\n)\s*(?:[-+*•]+|\d+[.)])\s+/g, "$1")
    .replace(/[\p{Extended_Pictographic}\uFE0F]/gu, " ")
    .replace(/[*_~>#|]/g, " ")
    .replace(/\s+/g, " ")
    .trim();
}

const SPEECH_ABBREV_RE = /(?:^|\s)(?:Mr|Mrs|Ms|Dr|Prof|Sr|Jr|St|vs|etc|e\.g|i\.e|Tp|TP|U\.S|No|\d{1,2})\.$/;

export function extractReadySpeechChunks(
  fullText,
  startOffset = 0,
  { flush = false, maxChunkChars = 1600, earlyFirstChunk = false, minEarlyChars = 36 } = {}
) {
  const source = String(fullText ?? "");
  const chunks = [];
  let cursor = startOffset;

  while (cursor < source.length) {
    const remaining = source.slice(cursor);
    if (!remaining.trim()) {
      cursor = source.length;
      break;
    }

    let cut = -1;
    let newlinePos = remaining.indexOf("\n");
    if (newlinePos >= 8) {
      let end = newlinePos + 1;
      while (end < remaining.length && (remaining[end] === "\n" || remaining[end] === " ")) end++;
      cut = end;
    } else {
      for (let i = 8; i < remaining.length; i++) {
        const ch = remaining[i];
        if (ch !== "." && ch !== "!" && ch !== "?") continue;
        const next = remaining[i + 1];
        if (ch === "." && next && /\d/.test(next) && /\d/.test(remaining[i - 1] ?? "")) continue;
        if (next && !/\s/.test(next)) continue;
        if (!next && !flush) continue;
        let end = i + 1;
        while (end < remaining.length && (remaining[end] === "." || remaining[end] === "!" || remaining[end] === "?")) {
          end++;
        }
        const candidate = remaining.slice(0, end).trimEnd();
        if (ch === "." && SPEECH_ABBREV_RE.test(candidate)) continue;
        while (end < remaining.length && /\s/.test(remaining[end])) end++;
        cut = end;
        break;
      }
    }

    if (cut === -1 && earlyFirstChunk && cursor === 0 && !flush && remaining.length >= minEarlyChars) {
      for (let i = Math.max(8, minEarlyChars - 1); i < remaining.length; i++) {
        const ch = remaining[i];
        if (ch !== "," && ch !== ";" && ch !== ":" && ch !== "—" && ch !== "–") continue;
        const next = remaining[i + 1];
        if (ch === "," && next && /\d/.test(next) && /\d/.test(remaining[i - 1] ?? "")) continue;
        if (!next || !/\s/.test(next)) continue;
        let end = i + 1;
        while (end < remaining.length && /\s/.test(remaining[end])) end++;
        cut = end;
        break;
      }
    }
    if (cut === -1 && flush) {
      cut = remaining.length;
    }
    if (cut === -1) break;

    let slice = remaining.slice(0, cut).trim();
    cursor += cut;
    if (!slice) continue;

    while (slice.length > maxChunkChars) {
      let splitAt = slice.lastIndexOf(" ", maxChunkChars);
      if (splitAt < maxChunkChars * 0.5) splitAt = maxChunkChars;
      chunks.push(slice.slice(0, splitAt).trim());
      slice = slice.slice(splitAt).trim();
    }
    if (slice) chunks.push(slice);
  }

  return { chunks, nextOffset: cursor };
}

export async function streamReply(chat, userMessage, onDelta, signal, imageData, onStatus, onReasoning) {
  const saved = chat.memory;
  const covered = typeof saved?.summary === "string" && saved.summary.trim()
    && Number.isInteger(saved.covered) && saved.covered > 0
    && saved.covered % 2 === 0 && saved.covered <= chat.messages.length ? saved.covered : 0;
  const messages = [...chat.messages.slice(covered), userMessage].map(({ role, text, images }) => {
    if (role !== "assistant") return { role, text };
    const gallery = images?.map(image => image.title).filter(Boolean).join(", ");
    return { role, text: (visibleAssistantText(text) || text) + (gallery ? `\n[Ảnh catalog đã hiển thị: ${gallery}]` : "") };
  });
  const imageReference = imageData ? undefined : previousImage(chat.messages, covered);
  const body = { context: chat.context, summary: covered ? saved.summary : null, messages, imageData, imageReference };
  if (!chat.embedOrigin) body.useMusic = true;
  if (chat.settings) {
    const settings = normalizeSettings(chat.settings);
    body.channel = settings.channel;
    body.domain = settings.domain.trim() || null;
    body.siteKey = settings.siteKey || null;
    body.useCatalog = settings.useCatalog;
    body.catalogKinds = settings.useCatalog ? settings.catalogKinds : undefined;
    body.useWebSearch = settings.useWebSearch;
    body.visionEnabled = settings.visionEnabled;
    const isRobot = settings.channel === "robot";
    body.thinkingEnabled = isRobot ? false : settings.thinkingEnabled;
    body.reasoningEffort = isRobot ? "none" : (settings.thinkingEnabled ? settings.reasoningEffort : "none");
    const addOns = activeAddOns(settings.addOns);
    if (addOns.length > 0) body.addOns = addOns;
  }

  const headers = { "Content-Type": "application/json" };
  if (chat.embedOrigin) headers["X-Embed-Origin"] = chat.embedOrigin;

  const response = await fetch("/api/chat", {
    method: "POST",
    headers,
    body: JSON.stringify(body),
    signal: AbortSignal.any([signal, AbortSignal.timeout(180000)])
  });
  if (!response.ok || !response.body) {
    const data = await response.json().catch(() => null);
    if (response.status === 400) {
      throw new Error(data?.error || (await response.text().catch(() => "")) || "Lịch sử hoặc ngữ cảnh gửi lên không hợp lệ.");
    }
    if (response.status === 403) {
      throw new Error(data?.error ?? "Tên miền hiện tại chưa được cấp phép nhúng widget cho shop này.");
    }
    if (response.status === 429) {
      throw new Error(data?.error ?? "Bạn gửi tin nhắn quá nhanh. Vui lòng chờ một lát rồi thử lại.");
    }
    throw new Error(data?.error ?? `Không thể kết nối API chat (HTTP ${response.status}). Kiểm tra ứng dụng .NET.`);
  }

  let buffer = "";
  let completion;
  for await (const chunk of response.body.pipeThrough(new TextDecoderStream())) {
    const lines = (buffer + chunk).split("\n");
    buffer = lines.pop();
    for (const line of lines) {
      if (!line) continue;
      const event = JSON.parse(line);
      if (event.error) throw new Error(event.error);
      if (event.status) onStatus?.(event.status);
      if (event.reasoning) onReasoning?.(event.reasoning);
      if (event.delta) onDelta(event.delta);
      if (event.done) completion = event;
    }
  }
  if (!completion) throw new Error("Phản hồi bị gián đoạn. Bạn có thể gửi lại tin nhắn.");
  const memory = completion.summarizedMessages > 0
    ? { summary: completion.summary, covered: covered + completion.summarizedMessages }
    : (covered ? saved : null);
  return {
    memory,
    images: completion.images ?? [],
    products: completion.products ?? [],
    sources: completion.sources ?? [],
    actions: completion.actions ?? [],
    elapsedMs: completion.elapsedMs ?? null
  };
}

function previousImage(messages, covered) {
  for (let i = messages.length - 1; i >= 0; i--) {
    const message = messages[i];
    if (message.thumbnail) return { thumbnail: message.thumbnail, messageIndex: i - covered };
    // When a pasted photo produced a gallery, retain the user's original for follow-up comparisons.
    if (message.images?.length && !messages[i - 1]?.thumbnail) {
      if (message.images.length === 1) return { catalogUrl: message.images[0].url, messageIndex: i - covered };
      return undefined;
    }
  }
}

export function visibleAssistantText(text) {
  return text
    .replace(/^(?:\s*Tool called successfully with no output\.\s*)+/i, "")
    .replace(/<\s*(?:[|｜]\s*)+DSML\s*(?:[|｜]\s*)+[\s\S]*?(?:<\/\s*(?:[|｜]\s*)+DSML\s*(?:[|｜]\s*)+calls\s*>|$)/gi, "")
    .replace(/<\s*function_calls\b[\s\S]*?(?:<\/\s*function_calls\s*>|$)/gi, "")
    .replace(/<\s*think(?:ing)?\b[^>]*>[\s\S]*?(?:<\/\s*think(?:ing)?\s*>|$)/gi, "")
    .replace(/^\s+/, "");
}
