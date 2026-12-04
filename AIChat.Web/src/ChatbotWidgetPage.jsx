import { useEffect, useMemo, useRef, useState } from "react";
import { fetchShops, saveShopWidgetConfig } from "./chat-api";
import {
  ACCENT_SWATCHES,
  BUBBLE_ICONS,
  BubbleIcon,
  DEFAULT_WIDGET_CONFIG,
  WIDGET_TEMPLATES,
  buildEmbedSnippets,
  buildWidgetUrl,
  normalizeWidgetConfig,
  widgetDimensions
} from "./widget-presets";

function mergeShopWidgetConfig(shop) {
  const saved = shop?.widgetConfig && typeof shop.widgetConfig === "object" ? shop.widgetConfig : {};
  return normalizeWidgetConfig({
    ...DEFAULT_WIDGET_CONFIG,
    ...(shop?.name && !saved.title ? { title: shop.name } : {}),
    ...saved,
    siteKey: shop?.siteKey ?? ""
  });
}

export default function ChatbotWidgetPage({
  postgresConnected,
  selectedSiteKey,
  onSelectSiteKey,
  onGoToShops
}) {
  const [shops, setShops] = useState([]);
  const [config, setConfig] = useState(() => normalizeWidgetConfig({
    ...DEFAULT_WIDGET_CONFIG,
    siteKey: selectedSiteKey ?? ""
  }));
  const [saveBusy, setSaveBusy] = useState(false);
  const [saveNote, setSaveNote] = useState("");
  const [saveError, setSaveError] = useState("");
  const [codeTab, setCodeTab] = useState("siteKey");
  const [copied, setCopied] = useState(false);

  const initialFrameSrc = useMemo(() => buildWidgetUrl("", config), []);
  const initialDims = widgetDimensions(config);
  const [frameState, setFrameState] = useState({
    open: config.open,
    width: config.open ? initialDims.expandedWidth : initialDims.collapsedWidth,
    height: config.open ? initialDims.expandedHeight : initialDims.collapsedHeight
  });
  const iframeRef = useRef(null);

  useEffect(() => {
    if (!postgresConnected) return;
    const controller = new AbortController();
    fetchShops(controller.signal)
      .then(list => {
        setShops(list);
        const match = list.find(s => s.siteKey === selectedSiteKey) ?? list[0] ?? null;
        if (match) {
          if (match.siteKey !== selectedSiteKey) onSelectSiteKey?.(match.siteKey);
          setConfig(mergeShopWidgetConfig(match));
        }
      })
      .catch(() => { /* Ignore if shops cannot be fetched. */ });
    return () => controller.abort();
  }, [postgresConnected]);

  const activeShop = shops.find(s => s.siteKey === config.siteKey) ?? null;

  useEffect(() => {
    if (!selectedSiteKey || shops.length === 0) return;
    const match = shops.find(s => s.siteKey === selectedSiteKey);
    if (match && match.siteKey !== config.siteKey) {
      setConfig(mergeShopWidgetConfig(match));
      setSaveNote("");
      setSaveError("");
    }
  }, [selectedSiteKey, shops]);

  useEffect(() => {
    const target = iframeRef.current?.contentWindow;
    if (!target) return;
    target.postMessage({ type: "nova-widget:config", config }, "*");
  }, [config]);

  useEffect(() => {
    function onMessage(event) {
      if (event.data?.type !== "nova-widget:resize") return;
      if (event.source !== iframeRef.current?.contentWindow) return;
      setFrameState({
        open: Boolean(event.data.open),
        width: Number(event.data.width) || 410,
        height: Number(event.data.height) || 640
      });
    }

    window.addEventListener("message", onMessage);
    return () => window.removeEventListener("message", onMessage);
  }, []);

  function updateConfig(patch) {
    setSaveNote("");
    setConfig(prev => ({ ...prev, ...patch }));
  }

  function handleSelectShop(nextSiteKey) {
    onSelectSiteKey?.(nextSiteKey);
    const match = shops.find(s => s.siteKey === nextSiteKey);
    if (match) {
      setConfig(mergeShopWidgetConfig(match));
    } else {
      setConfig({ ...DEFAULT_WIDGET_CONFIG, siteKey: nextSiteKey });
    }
    setSaveNote("");
    setSaveError("");
  }

  async function handleSaveWidgetConfig() {
    if (!config.siteKey) return;
    setSaveBusy(true);
    setSaveNote("");
    setSaveError("");
    try {
      const updated = await saveShopWidgetConfig(config.siteKey, config);
      if (updated) {
        setShops(prev => prev.map(s => s.siteKey === updated.siteKey ? updated : s));
      }
      setSaveNote(`Đã lưu giao diện Widget cho "${config.siteKey}" vào PostgreSQL. Website nhúng chỉ cần dùng ?siteKey=${config.siteKey}.`);
      setCodeTab("siteKey");
    } catch (err) {
      setSaveError(err.message);
    } finally {
      setSaveBusy(false);
    }
  }

  function syncIframeOnLoad() {
    iframeRef.current?.contentWindow?.postMessage({ type: "nova-widget:config", config }, "*");
  }

  function toggleWidgetOpen(nextOpen) {
    iframeRef.current?.contentWindow?.postMessage({ type: "nova-widget:set-open", open: nextOpen }, "*");
  }

  const origin = window.location.origin;
  const snippets = useMemo(() => buildEmbedSnippets(origin, config), [origin, config]);
  const directWidgetUrl = useMemo(() => buildWidgetUrl(origin, { ...config, open: true }), [origin, config]);
  const activeCode = codeTab === "siteKey" && config.siteKey
    ? snippets.iframeSiteKeyOnly
    : codeTab === "only"
      ? snippets.iframeOnly
      : snippets.iframeAutoResize;

  async function copyCode() {
    try {
      await navigator.clipboard.writeText(activeCode);
      setCopied(true);
      setTimeout(() => setCopied(false), 1800);
    } catch { /* Ignore clipboard errors. */ }
  }

  const iframePositionStyle = {
    position: "fixed",
    bottom: "16px",
    ...(config.position === "left" ? { left: "16px", right: "auto" } : { right: "16px", left: "auto" }),
    width: frameState.open ? `min(calc(100vw - 24px), ${frameState.width}px)` : `${frameState.width}px`,
    height: frameState.open ? `min(calc(100vh - 24px), ${frameState.height}px)` : `${frameState.height}px`,
    maxWidth: "calc(100vw - 24px)",
    maxHeight: "calc(100vh - 24px)",
    border: 0,
    background: "transparent",
    zIndex: 2147483647,
    colorScheme: "normal",
    transition: "width .22s ease, height .22s ease"
  };

  return (
    <div className="manage-scroll manage-scroll-widget">
      <div className="manage-container">
      <div className="manage-header-row">
        <div>
          <h2>Chatbot &amp; Nhúng Widget</h2>
          <p className="panel-muted">Tùy biến giao diện khung chat, lưu cấu hình theo từng shop xuống PostgreSQL và lấy mã `iframe` gắn sang website ngoài.</p>
        </div>
        <div className="panel-actions">
          <button type="button" className="chip" onClick={() => toggleWidgetOpen(!frameState.open)}>
            {frameState.open ? "Thu gọn bong bóng" : "Mở thử khung chat"}
          </button>
          <a className="chip" href={directWidgetUrl} target="_blank" rel="noreferrer">Mở tab riêng ↗</a>
          {onGoToShops && (
            <button type="button" className="chip" onClick={() => onGoToShops(config.siteKey)}>
              Quản lý Shop
            </button>
          )}
        </div>
      </div>

      {saveError && <p className="panel-error" role="alert">{saveError}</p>}
      {saveNote && <p className="panel-note" role="status">{saveNote}</p>}

      <div className="manage-grid-2">
        <section className="manage-card">
          <h3>1. Chọn Shop &amp; Giao diện Widget</h3>

          <div className="ed-field">
            <label htmlFor="cw-shop">Shop áp dụng (`siteKey`)</label>
            {shops.length > 0 ? (
              <select id="cw-shop" value={config.siteKey} onChange={e => handleSelectShop(e.target.value)}>
                <option value="">Mặc định (Catalog hệ thống)</option>
                {shops.map(shop => (
                  <option key={shop.siteKey} value={shop.siteKey}>
                    {shop.name} — {shop.industry} ({shop.itemCount} mục)
                  </option>
                ))}
              </select>
            ) : (
              <input id="cw-shop" maxLength={63} value={config.siteKey}
                placeholder="VD: fashion-knott hoặc để trống" onChange={e => updateConfig({ siteKey: e.target.value })} />
            )}
          </div>

          <div className="ed-field">
            <label>Mẫu khung chat</label>
            <div className="ed-template-grid">
              {WIDGET_TEMPLATES.map(tpl => (
                <button
                  key={tpl.id}
                  type="button"
                  className="ed-template-card"
                  aria-pressed={config.template === tpl.id}
                  onClick={() => updateConfig({ template: tpl.id })}
                >
                  <div className="ed-mini-preview" style={{ background: tpl.preview.body }}>
                    <div className="ed-mini-header" style={{ background: tpl.preview.header }} />
                    <div className="ed-mini-body">
                      <span className="ed-mini-dot" style={{ background: config.accent || tpl.preview.accent }} />
                    </div>
                  </div>
                  <strong>{tpl.name}</strong>
                  <span>{tpl.tagline}</span>
                </button>
              ))}
            </div>
          </div>

          <div className="ed-field">
            <label>Biểu tượng bong bóng (khi thu gọn)</label>
            <div className="ed-bubble-grid">
              {BUBBLE_ICONS.map(item => (
                <button
                  key={item.id}
                  type="button"
                  className="ed-bubble-option"
                  aria-pressed={config.bubble === item.id}
                  onClick={() => updateConfig({ bubble: item.id })}
                >
                  <BubbleIcon name={item.id} size={22} />
                  <span>{item.label}</span>
                </button>
              ))}
            </div>
          </div>

          <div className="ed-field">
            <label>Màu nhấn tùy chỉnh</label>
            <div className="ed-swatch-row">
              {ACCENT_SWATCHES.map(swatch => (
                <button
                  key={swatch.label}
                  type="button"
                  className="ed-swatch"
                  aria-pressed={config.accent === swatch.value}
                  onClick={() => updateConfig({ accent: swatch.value })}
                >
                  {swatch.value && <span className="ed-swatch-circle" style={{ background: swatch.value }} />}
                  <span>{swatch.label}</span>
                </button>
              ))}
              <input
                type="color"
                className="ed-color-picker"
                title="Chọn màu tùy ý"
                aria-label="Chọn màu tùy ý"
                value={config.accent || "#2563eb"}
                onChange={e => updateConfig({ accent: e.target.value })}
              />
            </div>
          </div>

          <div className="ed-grid-2">
            <div className="ed-field">
              <label htmlFor="cw-pos">Vị trí bong bóng</label>
              <select id="cw-pos" value={config.position} onChange={e => updateConfig({ position: e.target.value })}>
                <option value="right">Góc dưới bên phải</option>
                <option value="left">Góc dưới bên trái</option>
              </select>
            </div>
            <div className="ed-field">
              <label htmlFor="cw-label">Chữ cạnh bong bóng</label>
              <input id="cw-label" maxLength={28} value={config.bubbleLabel}
                placeholder="VD: Tư vấn ngay" onChange={e => updateConfig({ bubbleLabel: e.target.value })} />
            </div>
          </div>

          <div className="ed-grid-2">
            <div className="ed-field">
              <label htmlFor="cw-title">Tiêu đề khung chat</label>
              <input id="cw-title" maxLength={60} value={config.title} onChange={e => updateConfig({ title: e.target.value })} />
            </div>
            <div className="ed-field">
              <label htmlFor="cw-sub">Phụ đề</label>
              <input id="cw-sub" maxLength={90} value={config.subtitle} onChange={e => updateConfig({ subtitle: e.target.value })} />
            </div>
          </div>

          <div className="ed-field">
            <label htmlFor="cw-greet">Lời chào mở đầu</label>
            <textarea id="cw-greet" rows={2} maxLength={240} value={config.greeting}
              onChange={e => updateConfig({ greeting: e.target.value })} />
          </div>

          <div className="ed-grid-2">
            <label className="ed-check">
              <input type="checkbox" checked={config.askName} onChange={e => updateConfig({ askName: e.target.checked })} />
              <span>Hỏi tên &amp; xưng hô trước khi chat</span>
            </label>
            <label className="ed-check">
              <input type="checkbox" checked={config.open} onChange={e => updateConfig({ open: e.target.checked })} />
              <span>Mở sẵn khi vào trang</span>
            </label>
            <label className="ed-check">
              <input type="checkbox" checked={config.useCatalog} onChange={e => updateConfig({ useCatalog: e.target.checked })} />
              <span>Bật tìm Catalog shop</span>
            </label>
            <label className="ed-check">
              <input type="checkbox" checked={config.useWebSearch} onChange={e => updateConfig({ useWebSearch: e.target.checked })} />
              <span>Bật WebSearch ngoài dataset</span>
            </label>
          </div>

          {postgresConnected && config.siteKey && (
            <div className="panel-actions">
              <button type="button" className="chip primary" disabled={saveBusy} onClick={handleSaveWidgetConfig}>
                {saveBusy ? "Đang lưu…" : `Lưu cấu hình Widget cho ${activeShop?.name ?? config.siteKey}`}
              </button>
            </div>
          )}
        </section>

        <section className="manage-card manage-sticky-col">
          <div className="ed-host-mock">
            <span className="ed-host-tag">Live Iframe Preview</span>
            <h3>Xem trước trực tiếp ở góc {config.position === "left" ? "trái" : "phải"}</h3>
            <p>
              Khi lưu cấu hình vào PostgreSQL, mã nhúng chỉ cần truyền đúng <code>?siteKey={config.siteKey || "..."}</code>.
              Sau này bạn đổi màu hoặc lời chào tại đây, website đối tác tự động cập nhật theo mà không cần sửa lại HTML!
            </p>
            <div className="ed-state-pill">
              <span>Trạng thái hiện tại:</span>
              <strong>{frameState.open ? "Đang mở rộng" : "Đang thu gọn bong bóng"}</strong>
            </div>
          </div>

          <div>
            <h3>2. Mã nhúng HTML cho Website khác</h3>
            <p className="panel-muted">Dán trước thẻ đóng <code>&lt;/body&gt;</code> trên website bán hàng.</p>
          </div>

          <div className="ed-code-tabs" role="tablist">
            {config.siteKey && (
              <button type="button" role="tab" aria-selected={codeTab === "siteKey"}
                className={`ed-code-tab${codeTab === "siteKey" ? " active" : ""}`}
                onClick={() => setCodeTab("siteKey")}>
                Gọn theo siteKey (Khuyên dùng)
              </button>
            )}
            <button type="button" role="tab" aria-selected={codeTab === "auto"}
              className={`ed-code-tab${codeTab === "auto" ? " active" : ""}`}
              onClick={() => setCodeTab("auto")}>
              Đầy đủ Query Params
            </button>
            <button type="button" role="tab" aria-selected={codeTab === "only"}
              className={`ed-code-tab${codeTab === "only" ? " active" : ""}`}
              onClick={() => setCodeTab("only")}>
              Chỉ &lt;iframe&gt; thuần
            </button>
          </div>

          <pre className="ed-code">{activeCode}</pre>

          <div className="panel-actions">
            <button type="button" className="chip primary" onClick={copyCode}>
              {copied ? "Đã sao chép mã ✓" : "Sao chép mã nhúng"}
            </button>
          </div>
        </section>
      </div>
      </div>

      <iframe
        ref={iframeRef}
        src={initialFrameSrc}
        title={config.title}
        allow="clipboard-write"
        style={iframePositionStyle}
        onLoad={syncIframeOnLoad}
      />
    </div>
  );
}
