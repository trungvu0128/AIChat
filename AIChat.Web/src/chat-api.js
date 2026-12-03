const allCatalogKinds = ["product", "service", "knowledge"];

export const defaultChatSettings = {
  channel: "web",
  domain: "",
  useCatalog: true,
  catalogKinds: [...allCatalogKinds],
  useWebSearch: false,
  sttLanguage: "vi",
  visionEnabled: true,
  addOns: []
};

export function normalizeSettings(raw) {
  const source = raw && typeof raw === "object" ? raw : {};
  const channel = source.channel === "robot" || source.channel === "api" ? source.channel : "web";
  const domain = typeof source.domain === "string" ? source.domain.slice(0, 80) : "";
  const useCatalog = typeof source.useCatalog === "boolean" ? source.useCatalog : true;
  const useWebSearch = typeof source.useWebSearch === "boolean" ? source.useWebSearch : false;
  const sttLanguage = source.sttLanguage === "auto" || source.sttLanguage === "en" ? source.sttLanguage : "vi";
  const visionEnabled = typeof source.visionEnabled === "boolean" ? source.visionEnabled : true;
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
  return { channel, domain, useCatalog, catalogKinds, useWebSearch, sttLanguage, visionEnabled, addOns };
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
  if (!normalized.useCatalog) params.set("useCatalog", "false");
  if (normalized.useCatalog && normalized.catalogKinds.length < allCatalogKinds.length) {
    params.set("catalogKinds", normalized.catalogKinds.join(","));
  }
  if (normalized.useWebSearch) params.set("useWebSearch", "true");
  if (!normalized.visionEnabled) params.set("vision", "false");
  const query = params.toString();
  return query ? `?${query}` : "";
}

export async function fetchCapabilities(signal) {
  const response = await fetch("/api/chat/capabilities", { signal });
  if (!response.ok) throw new Error(`Không tải được cấu hình backend (HTTP ${response.status}).`);
  return await response.json();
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
      addOns: activeAddOns(normalized.addOns),
      useCatalog: normalized.useCatalog,
      catalogKinds: normalized.useCatalog ? normalized.catalogKinds : null,
      useWebSearch: normalized.useWebSearch
    }),
    signal
  });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error ?? `Không xem trước được prompt (HTTP ${response.status}).`);
  return data;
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

export async function streamReply(chat, userMessage, onDelta, signal, imageData, onStatus) {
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
  if (chat.settings) {
    const settings = normalizeSettings(chat.settings);
    body.channel = settings.channel;
    body.domain = settings.domain.trim() || null;
    body.useCatalog = settings.useCatalog;
    body.catalogKinds = settings.useCatalog ? settings.catalogKinds : undefined;
    body.useWebSearch = settings.useWebSearch;
    body.visionEnabled = settings.visionEnabled;
    const addOns = activeAddOns(settings.addOns);
    if (addOns.length > 0) body.addOns = addOns;
  }

  const response = await fetch("/api/chat", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(body),
    signal: AbortSignal.any([signal, AbortSignal.timeout(180000)])
  });
  if (!response.ok || !response.body) {
    const message = response.status === 400
      ? ((await response.text().catch(() => "")) || "Lịch sử hoặc ngữ cảnh gửi lên không hợp lệ.")
      : `Không thể kết nối API chat (HTTP ${response.status}). Kiểm tra ứng dụng .NET.`;
    throw new Error(message);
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
    .replace(/<\s*function_calls\b[\s\S]*?(?:<\/\s*function_calls\s*>|$)/gi, "");
}
