import { useEffect, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import ChatMarkdown from "./ChatMarkdown";
import { fetchShopWidgetConfig, streamReply, visibleAssistantText } from "./chat-api";
import { BubbleIcon, DEFAULT_WIDGET_CONFIG, normalizeWidgetConfig, parseExplicitWidgetOverrides, parseWidgetConfig, widgetDimensions } from "./widget-presets";
import "./widget.css";

const DEFAULT_STARTER_PROMPTS = [
  "Có mẫu nào mới nổi bật không em?",
  "Tư vấn sản phẩm phù hợp giúp mình",
  "Gợi ý sản phẩm theo tầm giá giúp mình"
];

const FASHION_STARTER_PROMPTS = [
  "Có mẫu nào mới nổi bật không em?",
  "Tư vấn giúp mình chọn size phù hợp",
  "Gợi ý mẫu dưới 1 triệu giúp mình"
];

function resolveStarterPrompts(industry, customPrompts) {
  if (Array.isArray(customPrompts)) {
    const cleaned = customPrompts
      .filter(item => typeof item === "string" && item.trim().length > 0)
      .map(item => item.trim().slice(0, 80))
      .slice(0, 4);
    if (cleaned.length > 0) return cleaned;
  }
  const normalized = String(industry || "").toLowerCase();
  if (normalized.includes("thời trang") || normalized.includes("thoi trang")
    || normalized.includes("fashion") || normalized.includes("apparel")) {
    return FASHION_STARTER_PROMPTS;
  }
  return DEFAULT_STARTER_PROMPTS;
}

function parseVariantTitle(title) {
  const raw = String(title || "").trim();
  const match = raw.match(/^(.+?)\s+-\s+(.+?)\s*\((?:Size\s+)?([^()]+)\)\s*$/i);
  if (match) {
    return { baseTitle: match[1].trim(), color: match[2].trim(), size: match[3].trim() };
  }
  const dashIdx = raw.indexOf(" - ");
  if (dashIdx > 2) {
    return { baseTitle: raw.slice(0, dashIdx).trim(), color: raw.slice(dashIdx + 3).trim(), size: "" };
  }
  return { baseTitle: raw, color: "", size: "" };
}

function productGroupKey(product) {
  if (product?.productUrl) {
    try {
      const url = new URL(product.productUrl);
      return `url:${url.origin}${url.pathname}`.toLowerCase();
    } catch { /* fall back to title grouping */ }
  }
  const { baseTitle } = parseVariantTitle(product?.title);
  return `title:${baseTitle.toLowerCase()}`;
}

function groupDisplayProducts(products, maxCards = 3) {
  if (!Array.isArray(products) || products.length === 0) return [];
  const groups = [];
  const byKey = new Map();

  for (const product of products) {
    if (!product) continue;
    const key = productGroupKey(product);
    const parsed = parseVariantTitle(product.title);
    let group = byKey.get(key);
    if (!group) {
      group = {
        key,
        primary: product,
        baseTitle: parsed.baseTitle || product.title,
        variants: [],
        colors: [],
        sizes: [],
        prices: []
      };
      byKey.set(key, group);
      groups.push(group);
    }
    group.variants.push(product);
    if (parsed.color && !group.colors.includes(parsed.color)) group.colors.push(parsed.color);
    if (parsed.size && !group.sizes.includes(parsed.size)) group.sizes.push(parsed.size);
    const amount = Number.isFinite(product?.price?.amount) ? product.price.amount : product?.priceVnd;
    if (Number.isFinite(amount)) group.prices.push(amount);
  }

  return groups.slice(0, maxCards).map(group => {
    const isGrouped = group.variants.length > 1;
    const parts = [];
    if (group.colors.length > 0) parts.push(group.colors.join(", "));
    if (group.sizes.length > 0) parts.push(`Size ${group.sizes.join(", ")}`);
    const variantSummary = parts.join(" · ");

    let priceLabel = formatPrice(group.primary);
    if (group.prices.length > 1) {
      const min = Math.min(...group.prices);
      const max = Math.max(...group.prices);
      if (min !== max) {
        priceLabel = `${formatPrice({ ...group.primary, priceVnd: min, price: group.primary.price ? { ...group.primary.price, amount: min } : null })} – ${formatPrice({ ...group.primary, priceVnd: max, price: group.primary.price ? { ...group.primary.price, amount: max } : null })}`;
      }
    }

    return {
      key: group.primary.sku || group.key,
      title: isGrouped ? group.baseTitle : group.primary.title,
      variantSummary: isGrouped ? variantSummary : "",
      priceLabel,
      imageUrl: group.primary.imageUrl,
      productUrl: group.primary.productUrl,
      askPrompt: isGrouped
        ? `Tư vấn chi tiết và bảng size mẫu ${group.baseTitle}`
        : `Tư vấn chi tiết mẫu ${group.primary.title} (${group.primary.sku})`
    };
  });
}

const SALUTATIONS = ["Anh", "Chị", "Bạn"];

const DEFAULT_PROFILE = { salutation: "Bạn", name: "", done: false };

const moneyFormatter = new Intl.NumberFormat("vi-VN", { style: "currency", currency: "VND" });

function formatPrice(product) {
  if (Number.isFinite(product?.price?.amount) && /^[A-Z]{3}$/.test(product.price.currency)) {
    return new Intl.NumberFormat("vi-VN", { style: "currency", currency: product.price.currency }).format(product.price.amount);
  }
  return product?.priceVnd ? moneyFormatter.format(product.priceVnd) : "Liên hệ báo giá";
}

function storageKeyFor(siteKey) {
  return `nova.widget.v1:${siteKey || "default"}`;
}

function profileKeyFor(siteKey) {
  return `nova.widget.profile.v1:${siteKey || "default"}`;
}

function memoryKeyFor(siteKey) {
  return `nova.widget.memory.v1:${siteKey || "default"}`;
}

function loadMessages(siteKey) {
  try {
    const raw = JSON.parse(sessionStorage.getItem(storageKeyFor(siteKey)) ?? "[]");
    return Array.isArray(raw) ? raw : [];
  } catch {
    return [];
  }
}

function loadMemory(siteKey) {
  try {
    const raw = JSON.parse(sessionStorage.getItem(memoryKeyFor(siteKey)) ?? "null");
    if (raw && typeof raw === "object" && typeof raw.summary === "string" && Number.isInteger(raw.covered) && raw.covered > 0) {
      return { summary: raw.summary, covered: raw.covered };
    }
  } catch { /* Ignore storage read errors. */ }
  return null;
}

function loadProfile(siteKey, askName) {
  try {
    const raw = JSON.parse(sessionStorage.getItem(profileKeyFor(siteKey)) ?? "null");
    if (raw && typeof raw === "object") {
      return {
        salutation: SALUTATIONS.includes(raw.salutation) ? raw.salutation : "Bạn",
        name: typeof raw.name === "string" ? raw.name.slice(0, 32) : "",
        done: Boolean(raw.done) || !askName
      };
    }
  } catch { /* Ignore storage read errors. */ }
  return { ...DEFAULT_PROFILE, done: !askName };
}

function formatCustomerAddress(profile) {
  const name = profile?.name?.trim();
  const salutation = profile?.salutation || "Bạn";
  if (!name) return salutation.toLowerCase();
  if (salutation === "Bạn") return `bạn ${name}`;
  return `${salutation.toLowerCase()} ${name}`;
}

function getParentOrigin() {
  if (window.parent === window || !document.referrer) return "";
  try {
    return new URL(document.referrer).origin.toLowerCase();
  } catch {
    return "";
  }
}

function isOriginAllowedInWidget(parentOrigin, allowedOrigins) {
  if (!parentOrigin || !Array.isArray(allowedOrigins) || allowedOrigins.length === 0) return true;
  if (parentOrigin === window.location.origin.toLowerCase()) return true;
  return allowedOrigins.some(raw => {
    const pattern = String(raw || "").trim().toLowerCase();
    if (!pattern) return false;
    if (pattern.includes("://*.")) {
      const [scheme, rest] = pattern.split("://*.");
      try {
        const url = new URL(parentOrigin);
        const host = url.port ? `${url.hostname}:${url.port}` : url.hostname;
        const suffix = `.${rest}`;
        if (url.protocol.replace(":", "") !== scheme || !host.endsWith(suffix)) return false;
        const label = host.slice(0, host.length - suffix.length);
        return label.length > 0 && !label.includes(".");
      } catch {
        return false;
      }
    }
    return parentOrigin === pattern;
  });
}

function ChatWidget() {
  const initialConfig = parseWidgetConfig(window.location.search);
  const [config, setConfig] = useState(() => initialConfig);
  const [open, setOpen] = useState(() => initialConfig.open);
  const [messages, setMessages] = useState(() => loadMessages(initialConfig.siteKey));
  const [profile, setProfile] = useState(() => loadProfile(initialConfig.siteKey, initialConfig.askName));
  const [nameDraft, setNameDraft] = useState(() => loadProfile(initialConfig.siteKey, initialConfig.askName).name);
  const [salutationDraft, setSalutationDraft] = useState(() => loadProfile(initialConfig.siteKey, initialConfig.askName).salutation);
  const [nameHint, setNameHint] = useState("");
  const [memory, setMemory] = useState(() => loadMemory(initialConfig.siteKey));
  const [input, setInput] = useState("");
  const [pending, setPending] = useState(null);
  const [error, setError] = useState("");
  const [embedBlockedOrigin, setEmbedBlockedOrigin] = useState("");
  const [zoomImage, setZoomImage] = useState(null);
  const [starterPrompts, setStarterPrompts] = useState(() => DEFAULT_STARTER_PROMPTS);
  const abortRef = useRef(null);
  const listRef = useRef(null);
  const inputRef = useRef(null);
  const nameInputRef = useRef(null);
  const receivedLiveOverrideRef = useRef(false);
  const parentOrigin = getParentOrigin();

  // When embedded via ?siteKey=..., hydrate saved widgetConfig from Postgres (URL query params still override).
  useEffect(() => {
    const siteKey = initialConfig.siteKey;
    if (!siteKey) return;
    const controller = new AbortController();
    fetchShopWidgetConfig(siteKey, controller.signal)
      .then(data => {
        if (!data) return;
        if (!isOriginAllowedInWidget(parentOrigin, data.allowedOrigins)) {
          setEmbedBlockedOrigin(parentOrigin);
        }
        if (receivedLiveOverrideRef.current) return;
        const saved = data.widgetConfig && typeof data.widgetConfig === "object" ? data.widgetConfig : {};
        const overrides = parseExplicitWidgetOverrides(window.location.search);
        const merged = normalizeWidgetConfig({
          ...DEFAULT_WIDGET_CONFIG,
          ...(data.name && !saved.title ? { title: data.name } : {}),
          ...saved,
          ...overrides,
          siteKey
        });
        setConfig(merged);
        setStarterPrompts(resolveStarterPrompts(data.industry, saved.starterPrompts));
        if (overrides.open === undefined && typeof saved.open === "boolean") {
          setOpen(saved.open);
        }
        if (!merged.askName) {
          setProfile(p => ({ ...p, done: true }));
        }
      })
      .catch(() => { /* Standalone or Postgres-offline mode uses query params only. */ });
    return () => controller.abort();
  }, []);

  // Notify the parent page whenever open state, bubble label, or corner position changes.
  useEffect(() => {
    const dims = widgetDimensions(config);
    const width = open ? dims.expandedWidth : dims.collapsedWidth;
    const height = open ? dims.expandedHeight : dims.collapsedHeight;
    if (window.parent && window.parent !== window) {
      window.parent.postMessage({
        type: "nova-widget:resize",
        open,
        width,
        height,
        position: config.position
      }, "*");
    }
  }, [open, config.bubbleLabel, config.position]);

  // Listen for live config updates and open/collapse commands from the host customizer page.
  useEffect(() => {
    function onMessage(event) {
      const data = event.data;
      if (!data || typeof data !== "object") return;
      if (data.type === "nova-widget:config" && data.config) {
        receivedLiveOverrideRef.current = true;
        const next = normalizeWidgetConfig(data.config);
        setConfig(prev => {
          if (prev.siteKey !== next.siteKey) {
            const loadedProfile = loadProfile(next.siteKey, next.askName);
            setMessages(loadMessages(next.siteKey));
            setProfile(loadedProfile);
            setNameDraft(loadedProfile.name);
            setSalutationDraft(loadedProfile.salutation);
            setMemory(loadMemory(next.siteKey));
            setError("");
          } else if (prev.askName !== next.askName && !next.askName) {
            setProfile(p => ({ ...p, done: true }));
          }
          return next;
        });
        if (typeof data.config.open === "boolean") {
          setOpen(data.config.open);
        }
      } else if (data.type === "nova-widget:set-open" && typeof data.open === "boolean") {
        setOpen(data.open);
      }
    }

    window.addEventListener("message", onMessage);
    return () => window.removeEventListener("message", onMessage);
  }, []);

  useEffect(() => {
    try {
      sessionStorage.setItem(storageKeyFor(config.siteKey), JSON.stringify(messages));
    } catch { /* Ignore storage quota errors inside restricted iframes. */ }
  }, [messages, config.siteKey]);

  useEffect(() => {
    try {
      if (memory?.summary) {
        sessionStorage.setItem(memoryKeyFor(config.siteKey), JSON.stringify(memory));
      } else {
        sessionStorage.removeItem(memoryKeyFor(config.siteKey));
      }
    } catch { /* Ignore storage quota errors inside restricted iframes. */ }
  }, [memory, config.siteKey]);

  useEffect(() => {
    try {
      sessionStorage.setItem(profileKeyFor(config.siteKey), JSON.stringify(profile));
    } catch { /* Ignore storage quota errors inside restricted iframes. */ }
  }, [profile, config.siteKey]);

  useEffect(() => {
    if (open && listRef.current) {
      listRef.current.scrollTop = listRef.current.scrollHeight;
    }
  }, [messages, pending, open, profile.done]);

  useEffect(() => {
    if (!open) return;
    setTimeout(() => {
      if (config.askName && !profile.done && messages.length === 0) {
        nameInputRef.current?.focus();
      } else {
        inputRef.current?.focus();
      }
    }, 60);
  }, [open, profile.done]);

  function finishOnboarding(skip = false) {
    const cleanName = skip ? "" : nameDraft.trim().slice(0, 32);
    if (!skip && !cleanName) {
      setNameHint("Nhập tên của bạn hoặc bấm \"Bỏ qua, vào chat ngay\" nhé.");
      nameInputRef.current?.focus();
      return;
    }
    setNameHint("");
    const nextProfile = { salutation: salutationDraft, name: cleanName, done: true };
    setProfile(nextProfile);
    setTimeout(() => inputRef.current?.focus(), 40);
  }

  function reopenOnboarding() {
    setNameHint("");
    setSalutationDraft(profile.salutation || "Bạn");
    setNameDraft(profile.name || "");
    setProfile(prev => ({ ...prev, done: false }));
  }

  function resetChat() {
    abortRef.current?.abort();
    setPending(null);
    setMessages([]);
    setMemory(null);
    setError("");
    if (config.askName) {
      setProfile(prev => ({ ...prev, done: false }));
    }
    try {
      sessionStorage.removeItem(storageKeyFor(config.siteKey));
      sessionStorage.removeItem(memoryKeyFor(config.siteKey));
    } catch { /* Ignore. */ }
  }

  async function sendMessage(rawText) {
    const text = rawText.trim();
    if (!text || pending) return;

    setError("");
    const userMessage = { role: "user", text };
    const nextHistory = [...messages, userMessage];
    setMessages(nextHistory);
    setInput("");
    setPending({ text: "", status: "Đang xử lý…" });

    const controller = new AbortController();
    abortRef.current = controller;

    try {
      const addOns = [
        {
          name: "widget_sales_style",
          priority: 25,
          content: "Hãy nhắn tin tự nhiên, ấm áp như nhân viên tư vấn trên Zalo/Messenger (xưng 'em' / 'bên em'). Không kẻ bảng Markdown, không tiêu đề lớn (#), không viết dồn thành đoạn văn dày chữ và không tự báo chưa có ảnh khi khách không hỏi ảnh. Khi báo **giá**, tình trạng/bảo hành hoặc thông số kỹ thuật, hãy tách mỗi ý/thông số thành từng gạch đầu dòng ngắn có **in đậm** nhãn và giá, giải thích xong 1 ý thì xuống dòng rõ ràng cho dễ đọc. Cuối tin nhắn xuống dòng hỏi 1 câu ngắn để tư vấn tiếp."
        }
      ];
      if (profile.name.trim()) {
        const addressed = formatCustomerAddress(profile);
        addOns.push({
          name: "customer_profile",
          priority: 28,
          content: `Khách hàng tên là ${profile.name.trim()} (cách gọi ưu tiên: "${addressed}"). Hãy xưng 'em' và gọi khách là '${addressed}' một cách tự nhiên, thân thiện.`
        });
      }

      const chatPayload = {
        context: "",
        memory,
        messages,
        embedOrigin: parentOrigin || undefined,
        settings: {
          channel: "web",
          domain: "Bán hàng & Tư vấn khách hàng",
          siteKey: config.siteKey,
          useCatalog: config.useCatalog,
          catalogKinds: ["product", "service", "knowledge"],
          useWebSearch: config.useWebSearch,
          visionEnabled: false,
          addOns
        }
      };

      let replyText = "";
      const result = await streamReply(
        chatPayload,
        userMessage,
        delta => {
          replyText += delta;
          setPending({ text: visibleAssistantText(replyText), status: "" });
        },
        controller.signal,
        undefined,
        status => setPending(prev => ({ text: prev?.text ?? "", status }))
      );

      if (result.memory) setMemory(result.memory);
      const finalText = visibleAssistantText(replyText) || "Mình chưa có đủ thông tin để trả lời câu hỏi này.";
      setMessages([
        ...nextHistory,
        {
          role: "assistant",
          text: finalText,
          products: result.products ?? [],
          images: result.images ?? []
        }
      ]);
      setPending(null);
    } catch (err) {
      if (err?.name === "AbortError") {
        setPending(null);
        return;
      }
      setPending(null);
      setError(err?.message || "Không kết nối được với trợ lý AI.");
    } finally {
      if (abortRef.current === controller) abortRef.current = null;
    }
  }

  function handleSubmit(event) {
    event.preventDefault();
    sendMessage(input);
  }

  function handleKeyDown(event) {
    if (event.key === "Enter" && !event.shiftKey) {
      event.preventDefault();
      sendMessage(input);
    }
  }

  const rootStyle = config.accent ? { "--nw-accent": config.accent } : undefined;
  const showOnboarding = config.askName && !profile.done && messages.length === 0;

  return (
    <div
      className="nw-root"
      data-template={config.template}
      data-position={config.position}
      data-open={open ? "true" : "false"}
      style={rootStyle}
    >
      {open && (
        <section className="nw-panel" aria-label={config.title}>
          <header className="nw-header">
            <div className="nw-header-icon">
              <BubbleIcon name={config.bubble} size={20} />
            </div>
            <div className="nw-header-copy">
              <h1>{config.title}</h1>
              <p>{config.siteKey ? `${config.subtitle} · ${config.siteKey}` : config.subtitle}</p>
            </div>
            <div className="nw-header-actions">
              <button
                type="button"
                className="nw-head-btn"
                title="Làm mới hội thoại"
                aria-label="Làm mới hội thoại"
                onClick={resetChat}
              >
                ↺
              </button>
              <button
                type="button"
                className="nw-head-btn"
                title="Thu gọn khung chat"
                aria-label="Thu gọn khung chat"
                onClick={() => setOpen(false)}
              >
                −
              </button>
            </div>
          </header>

          {embedBlockedOrigin ? (
            <div className="nw-onboard-screen">
              <div className="nw-onboard-hero">
                <div className="nw-onboard-badge">
                  <BubbleIcon name={config.bubble} size={26} />
                </div>
                <h2>Chưa cấp phép tên miền</h2>
                <p>Tên miền <code>{embedBlockedOrigin}</code> chưa có trong danh sách được phép nhúng cho shop <strong>{config.siteKey}</strong>.</p>
              </div>
            </div>
          ) : showOnboarding ? (
            <form
              className="nw-onboard-screen"
              onSubmit={event => {
                event.preventDefault();
                finishOnboarding(false);
              }}
            >
              <div className="nw-onboard-hero">
                <div className="nw-onboard-badge">
                  <BubbleIcon name={config.bubble} size={26} />
                </div>
                <h2>Chào mừng bạn!</h2>
                <p>{config.greeting}</p>
              </div>

              <div className="nw-onboard-fields">
                <div className="nw-onboard-label">Để bên em tiện xưng hô, cho em xin cách gọi nhé:</div>
                <div className="nw-salutation-row" role="group" aria-label="Cách xưng hô">
                  {SALUTATIONS.map(item => (
                    <button
                      key={item}
                      type="button"
                      className="nw-salutation-btn"
                      aria-pressed={salutationDraft === item}
                      onClick={() => setSalutationDraft(item)}
                    >
                      {item}
                    </button>
                  ))}
                </div>
                <input
                  ref={nameInputRef}
                  type="text"
                  className="nw-name-input"
                  maxLength={32}
                  value={nameDraft}
                  placeholder="Tên của bạn (VD: Linh, Minh…)"
                  aria-label="Tên của bạn"
                  onChange={event => {
                    setNameDraft(event.target.value);
                    if (nameHint) setNameHint("");
                  }}
                />
                {nameHint && <p className="nw-onboard-hint" role="status">{nameHint}</p>}
              </div>

              <div className="nw-onboard-actions">
                <button type="submit" className="nw-start-btn">Bắt đầu trò chuyện</button>
                <button type="button" className="nw-skip-btn" onClick={() => finishOnboarding(true)}>
                  Bỏ qua, vào chat ngay
                </button>
              </div>
            </form>
          ) : (
            <>
              <div className="nw-messages" ref={listRef}>
                <div className="nw-welcome">
                  {profile.name && (
                    <div className="nw-name-tag">
                      <span>Đang trò chuyện với <strong>{formatCustomerAddress(profile)}</strong></span>
                      <button type="button" onClick={reopenOnboarding}>Đổi tên</button>
                    </div>
                  )}
                  <p>
                    {profile.name
                      ? `Dạ em chào ${formatCustomerAddress(profile)} ạ! Em có thể giúp ${salutationDraft.toLowerCase()} tìm mẫu hoặc tư vấn sản phẩm nào hôm nay ạ?`
                      : config.greeting}
                  </p>
                  {messages.length === 0 && (
                    <div className="nw-starters">
                      {starterPrompts.map(prompt => (
                        <button
                          key={prompt}
                          type="button"
                          className="nw-starter"
                          disabled={Boolean(pending)}
                          onClick={() => sendMessage(prompt)}
                        >
                          {prompt}
                        </button>
                      ))}
                    </div>
                  )}
                </div>

                {messages.map((msg, index) => {
                  const displayProducts = groupDisplayProducts(msg.products, 3);
                  const shownProductUrls = new Set(displayProducts.map(p => p.imageUrl).filter(Boolean));
                  const galleryImages = (msg.images ?? []).filter(img => img?.url && !shownProductUrls.has(img.url));
                  return (
                  <article key={index} className={`nw-msg ${msg.role}`}>
                    <div className="nw-bubble-text">
                      {msg.role === "assistant"
                        ? <ChatMarkdown text={visibleAssistantText(msg.text) || msg.text} />
                        : msg.text}
                    </div>
                    {galleryImages.length > 0 && (
                      <div className="nw-images">
                        {galleryImages.slice(0, 4).map(image => (
                          <figure className="nw-image-card" key={image.url}>
                            <button
                              type="button"
                              className="nw-image-btn"
                              onClick={() => setZoomImage(image)}
                              title="Bấm để phóng to ảnh"
                            >
                              <img
                                src={image.url}
                                alt={image.title || "Hình ảnh đính kèm"}
                                loading="lazy"
                                referrerPolicy="no-referrer"
                                onError={e => {
                                  const card = e.currentTarget.closest(".nw-image-card");
                                  if (card) card.style.display = "none";
                                }}
                              />
                              <span className="nw-image-zoom-hint">Phóng to</span>
                            </button>
                            {image.title && (
                              <figcaption className="nw-image-caption">
                                <span>{image.title}</span>
                                <a href={image.url} target="_blank" rel="noopener noreferrer">Mở gốc ↗</a>
                              </figcaption>
                            )}
                          </figure>
                        ))}
                      </div>
                    )}
                    {displayProducts.length > 0 && (
                      <div className="nw-products">
                        {displayProducts.map(product => (
                          <div className="nw-product-card" key={product.key}>
                            {product.imageUrl && (
                              <img
                                src={product.imageUrl}
                                alt={product.title}
                                loading="lazy"
                                referrerPolicy="no-referrer"
                                onClick={() => setZoomImage({ title: product.title, url: product.imageUrl })}
                                style={{ cursor: "zoom-in" }}
                                onError={e => { e.currentTarget.style.display = "none"; }}
                              />
                            )}
                            <div className="nw-product-meta">
                              <strong title={product.title}>{product.title}</strong>
                              {product.variantSummary && (
                                <span className="nw-product-variants">{product.variantSummary}</span>
                              )}
                              <div className="nw-product-footer">
                                <span className="nw-product-price">{product.priceLabel}</span>
                                <div className="nw-product-actions">
                                  {product.productUrl && (
                                    <a
                                      className="nw-product-link"
                                      href={product.productUrl}
                                      target="_blank"
                                      rel="noopener noreferrer"
                                    >
                                      Xem ↗
                                    </a>
                                  )}
                                  <button
                                    type="button"
                                    className="nw-product-ask"
                                    disabled={Boolean(pending)}
                                    onClick={() => sendMessage(product.askPrompt)}
                                  >
                                    Hỏi thêm
                                  </button>
                                </div>
                              </div>
                            </div>
                          </div>
                        ))}
                      </div>
                    )}
                  </article>
                  );
                })}

                {pending && (
                  <article className="nw-msg assistant">
                    <div className="nw-bubble-text">
                      {pending.text
                        ? <ChatMarkdown text={pending.text} />
                        : <span className="nw-status"><span className="nw-status-dot" />{pending.status || "Đang trả lời…"}</span>}
                    </div>
                  </article>
                )}

                {error && <p className="nw-error" role="alert">{error}</p>}
              </div>

              <form className="nw-composer" onSubmit={handleSubmit}>
                <textarea
                  ref={inputRef}
                  rows={1}
                  value={input}
                  maxLength={2000}
                  placeholder={config.placeholder}
                  onChange={event => setInput(event.target.value)}
                  onKeyDown={handleKeyDown}
                />
                {pending ? (
                  <button
                    type="button"
                    className="nw-send"
                    title="Dừng trả lời"
                    aria-label="Dừng trả lời"
                    onClick={() => abortRef.current?.abort()}
                  >
                    ■
                  </button>
                ) : (
                  <button
                    type="submit"
                    className="nw-send"
                    disabled={!input.trim()}
                    title="Gửi tin nhắn"
                    aria-label="Gửi tin nhắn"
                  >
                    <svg width="16" height="16" viewBox="0 0 24 24" fill="none" aria-hidden="true">
                      <path d="M5 12h14M13 6l6 6-6 6" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" />
                    </svg>
                  </button>
                )}
              </form>
            </>
          )}

          <div className="nw-powered">Powered by Nova AI</div>

          {zoomImage && (
            <div
              className="nw-lightbox"
              role="dialog"
              aria-modal="true"
              aria-label={zoomImage.title || "Xem ảnh phóng to"}
              onClick={() => setZoomImage(null)}
            >
              <div className="nw-lightbox-inner" onClick={e => e.stopPropagation()}>
                <div className="nw-lightbox-bar">
                  <strong>{zoomImage.title || "Hình ảnh"}</strong>
                  <div className="nw-lightbox-bar-actions">
                    <a href={zoomImage.url} target="_blank" rel="noopener noreferrer">Mở tab mới ↗</a>
                    <button type="button" onClick={() => setZoomImage(null)} aria-label="Đóng ảnh">✕</button>
                  </div>
                </div>
                <div className="nw-lightbox-body">
                  <img src={zoomImage.url} alt={zoomImage.title || "Hình ảnh phóng to"} referrerPolicy="no-referrer" />
                </div>
              </div>
            </div>
          )}
        </section>
      )}

      <div className="nw-launcher">
        <button
          type="button"
          className={`nw-bubble${!open && config.bubbleLabel ? " with-label" : ""}`}
          aria-expanded={open}
          aria-label={open ? "Thu gọn khung chat" : "Mở khung chat tư vấn"}
          title={open ? "Thu gọn khung chat" : "Mở khung chat tư vấn"}
          onClick={() => setOpen(prev => !prev)}
        >
          {open ? (
            <svg width="22" height="22" viewBox="0 0 24 24" fill="none" aria-hidden="true">
              <path d="M6 6l12 12M18 6L6 18" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" />
            </svg>
          ) : (
            <>
              <BubbleIcon name={config.bubble} size={25} />
              {config.bubbleLabel && <span className="nw-bubble-label">{config.bubbleLabel}</span>}
              <span className="nw-online-dot" aria-hidden="true" />
            </>
          )}
        </button>
      </div>
    </div>
  );
}

createRoot(document.getElementById("widget-root")).render(<ChatWidget />);
