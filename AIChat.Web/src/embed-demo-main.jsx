import { useEffect, useMemo, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import BrandMark from "./BrandMark";
import { fetchShops } from "./chat-api";
import {
  ACCENT_SWATCHES,
  BUBBLE_ICONS,
  BubbleIcon,
  DEFAULT_WIDGET_CONFIG,
  WIDGET_TEMPLATES,
  buildEmbedSnippets,
  buildWidgetUrl,
  parseWidgetConfig,
  widgetDimensions
} from "./widget-presets";
import "./embed-demo.css";

function EmbedDemoApp() {
  const [config, setConfig] = useState(() => ({
    ...DEFAULT_WIDGET_CONFIG,
    ...parseWidgetConfig(window.location.search)
  }));
  const [shops, setShops] = useState([]);
  const [codeTab, setCodeTab] = useState("auto");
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
    const controller = new AbortController();
    fetchShops(controller.signal)
      .then(list => setShops(list))
      .catch(() => { /* Backend may not have Postgres configured yet. */ });
    return () => controller.abort();
  }, []);

  // Push config edits to the live iframe cleanly via postMessage without reloading it.
  useEffect(() => {
    const target = iframeRef.current?.contentWindow;
    if (!target) return;
    target.postMessage({ type: "nova-widget:config", config }, "*");
  }, [config]);

  // Listen to expand/collapse resize messages emitted by the embedded widget iframe.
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
    setConfig(prev => ({ ...prev, ...patch }));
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
  const activeCode = codeTab === "auto" ? snippets.iframeAutoResize : snippets.iframeOnly;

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
    <>
      <header className="ed-topbar">
        <div className="ed-brand">
          <BrandMark size={36} />
          <div>
            <h1>Trình tạo Iframe &amp; Tùy chỉnh Chat Widget</h1>
            <p>Thử trực tiếp ở góc {config.position === "left" ? "trái" : "phải"} màn hình rồi copy mã nhúng sang website khác.</p>
          </div>
        </div>
        <div className="ed-top-actions">
          <button type="button" className="ed-btn" onClick={() => toggleWidgetOpen(!frameState.open)}>
            {frameState.open ? "Thu gọn bong bóng" : "Mở rộng khung chat"}
          </button>
          <a className="ed-btn" href={directWidgetUrl} target="_blank" rel="noreferrer">Mở link iframe ↗</a>
          <a className="ed-btn primary" href="/">← Quay lại Studio</a>
        </div>
      </header>

      <main className="ed-shell">
        <section className="ed-card">
          <div>
            <h2>1. Giao diện &amp; Bong bóng chat</h2>
            <p className="ed-sub">Chọn mẫu khung chat, biểu tượng bong bóng thu gọn và màu nhấn phù hợp thương hiệu của bạn.</p>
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
                onChange={event => updateConfig({ accent: event.target.value })}
              />
            </div>
          </div>

          <div className="ed-grid-2">
            <div className="ed-field">
              <label htmlFor="ed-position">Vị trí bong bóng</label>
              <select id="ed-position" value={config.position} onChange={e => updateConfig({ position: e.target.value })}>
                <option value="right">Góc dưới bên phải (right)</option>
                <option value="left">Góc dưới bên trái (left)</option>
              </select>
            </div>
            <div className="ed-field">
              <label htmlFor="ed-bubble-label">Chữ trên bong bóng (tùy chọn)</label>
              <input
                id="ed-bubble-label"
                maxLength={28}
                value={config.bubbleLabel}
                placeholder="Để trống nếu chỉ hiện icon"
                onChange={e => updateConfig({ bubbleLabel: e.target.value })}
              />
            </div>
          </div>

          <div className="ed-grid-2">
            <div className="ed-field">
              <label htmlFor="ed-title">Tiêu đề khung chat</label>
              <input id="ed-title" maxLength={60} value={config.title} onChange={e => updateConfig({ title: e.target.value })} />
            </div>
            <div className="ed-field">
              <label htmlFor="ed-subtitle">Phụ đề</label>
              <input id="ed-subtitle" maxLength={90} value={config.subtitle} onChange={e => updateConfig({ subtitle: e.target.value })} />
            </div>
          </div>

          <div className="ed-field">
            <label htmlFor="ed-greeting">Lời chào mở đầu</label>
            <textarea id="ed-greeting" rows={2} maxLength={240} value={config.greeting}
              onChange={e => updateConfig({ greeting: e.target.value })} />
          </div>

          <div className="ed-field">
            <label htmlFor="ed-shop">Shop / Dataset sử dụng (`siteKey`)</label>
            {shops.length > 0 ? (
              <select id="ed-shop" value={config.siteKey} onChange={e => updateConfig({ siteKey: e.target.value })}>
                <option value="">Catalog hệ thống mặc định</option>
                {shops.map(shop => (
                  <option key={shop.siteKey} value={shop.siteKey}>
                    {shop.name} — {shop.industry} ({shop.itemCount} mục)
                  </option>
                ))}
              </select>
            ) : (
              <input
                id="ed-shop"
                maxLength={63}
                value={config.siteKey}
                placeholder="VD: fashion-knott hoặc để trống"
                onChange={e => updateConfig({ siteKey: e.target.value })}
              />
            )}
          </div>

          <div className="ed-grid-2">
            <label className="ed-check">
              <input type="checkbox" checked={config.useCatalog} onChange={e => updateConfig({ useCatalog: e.target.checked })} />
              <span>Bật tìm Catalog shop</span>
            </label>
            <label className="ed-check">
              <input type="checkbox" checked={config.useWebSearch} onChange={e => updateConfig({ useWebSearch: e.target.checked })} />
              <span>Bật WebSearch ngoài dataset</span>
            </label>
            <label className="ed-check">
              <input type="checkbox" checked={config.open} onChange={e => updateConfig({ open: e.target.checked })} />
              <span>Mở sẵn khi khách vào trang</span>
            </label>
            <label className="ed-check">
              <input type="checkbox" checked={config.askName} onChange={e => updateConfig({ askName: e.target.checked })} />
              <span>Hỏi tên &amp; cách xưng hô trước khi chat</span>
            </label>
          </div>
        </section>

        <section className="ed-card">
          <div className="ed-host-mock">
            <span className="ed-host-tag">Website giả lập bên ngoài</span>
            <h3>Cửa hàng đối tác đang nhúng Nova AI Widget</h3>
            <p>
              Hãy nhìn xuống <strong>góc dưới bên {config.position === "left" ? "trái" : "phải"}</strong>: khi thu gọn,
              iframe tự co lại đúng bằng kích thước bong bóng ({frameState.width}×{frameState.height}px) để không che nút bấm của website.
              Bấm vào bong bóng để mở rộng ({widgetDimensions(config).expandedWidth}×{widgetDimensions(config).expandedHeight}px) và chat thử!
            </p>
            <div className="ed-state-pill">
              <span>Trạng thái iframe hiện tại:</span>
              <strong>{frameState.open ? "Đang mở rộng (Expanded)" : "Đang thu gọn (Collapsed Bubble)"}</strong>
            </div>
          </div>

          <div>
            <h2>2. Mã nhúng HTML để dán vào website khác</h2>
            <p className="ed-sub">Dán đoạn code dưới đây trước thẻ đóng <code>&lt;/body&gt;</code> của website bán hàng, landing page hoặc WordPress/Shopify.</p>
          </div>

          <div className="ed-code-tabs" role="tablist">
            <button
              type="button"
              role="tab"
              aria-selected={codeTab === "auto"}
              className={`ed-code-tab${codeTab === "auto" ? " active" : ""}`}
              onClick={() => setCodeTab("auto")}
            >
              Iframe + Auto-resize (Khuyên dùng)
            </button>
            <button
              type="button"
              role="tab"
              aria-selected={codeTab === "only"}
              className={`ed-code-tab${codeTab === "only" ? " active" : ""}`}
              onClick={() => setCodeTab("only")}
            >
              Chỉ thẻ &lt;iframe&gt; thuần
            </button>
          </div>

          <pre className="ed-code">{activeCode}</pre>

          <div className="ed-top-actions">
            <button type="button" className="ed-btn primary" onClick={copyCode}>
              {copied ? "Đã sao chép mã nhúng ✓" : "Sao chép mã nhúng"}
            </button>
          </div>

          <div className="ed-field">
            <label>URL iframe trực tiếp</label>
            <pre className="ed-code">{snippets.iframeUrl}</pre>
          </div>
        </section>
      </main>

      <iframe
        ref={iframeRef}
        src={initialFrameSrc}
        title={config.title}
        allow="clipboard-write"
        style={iframePositionStyle}
        onLoad={syncIframeOnLoad}
      />
    </>
  );
}

createRoot(document.getElementById("embed-demo-root")).render(<EmbedDemoApp />);
