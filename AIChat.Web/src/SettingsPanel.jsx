import { useEffect, useRef, useState } from "react";
import BrandMark from "./BrandMark";
import { downloadSampleCsv } from "./csv-sample";
import {
  buildChatQuery,
  cloneTtsVoice,
  createShop,
  defaultChatSettings,
  deleteShop,
  fetchShops,
  fetchTtsVoices,
  importShopCatalog,
  previewPrompt,
  queryCatalogPlayground,
  queryWebSearchPlayground,
  seedDemoShops,
  synthesizeSpeech,
  transcribeAudio
} from "./chat-api";

const TTS_VOICE_GROUPS = [
  {
    label: "Edge TTS (Free, không cần key)",
    options: [
      { value: "edge-tts/vi-VN-HoaiMyNeural", label: "Hoài My — Nữ (Tiếng Việt)" },
      { value: "edge-tts/vi-VN-NamMinhNeural", label: "Nam Minh — Nam (Tiếng Việt)" },
      { value: "edge-tts/en-US-AriaNeural", label: "Aria — Nữ (Tiếng Anh)" }
    ]
  },
  {
    label: "Gemini TTS (30 giọng · tự fallback về Edge TTS)",
    options: [
      { value: "gemini/Kore", label: "Gemini Kore — Nữ (Tự nhiên)" },
      { value: "gemini/Zephyr", label: "Gemini Zephyr — Nữ (Trẻ trung)" },
      { value: "gemini/Aoede", label: "Gemini Aoede — Nữ (Nhẹ nhàng)" },
      { value: "gemini/Puck", label: "Gemini Puck — Nam (Hoạt bát)" },
      { value: "gemini/Charon", label: "Gemini Charon — Nam (Trầm ấm)" },
      { value: "gemini/Fenrir", label: "Gemini Fenrir — Nam (Rõ ràng)" }
    ]
  },
  {
    label: "Google Translate TTS (Free)",
    options: [
      { value: "google-tts/vi", label: "Chị Google — Tiếng Việt" }
    ]
  }
];
const TTS_PRESET_VALUES = new Set(TTS_VOICE_GROUPS.flatMap(g => g.options.map(o => o.value)));

const contextPresets = {
  "Bán hàng tư vấn": "Đóng vai tư vấn viên bán hàng thân thiện, xưng 'em' và gọi khách theo tên/xưng hô nếu đã biết (chưa biết tên có thể chào thân thiện rồi hỏi nhẹ tên hoặc cách xưng hô). Nhắn tự nhiên như Messenger/Zalo; KHÔNG kẻ bảng Markdown, KHÔNG tiêu đề lớn (#), KHÔNG viết dồn 1 đoạn dài hay tự báo thiếu ảnh khi khách không hỏi ảnh. Hãy tách **giá**, tình trạng/bảo hành và từng thông số hoặc chi tiết quan trọng thành các gạch đầu dòng ngắn có in đậm — giải thích xong 1 ý thì xuống dòng sang ý tiếp theo cho dễ đọc. Cuối câu hỏi nhẹ 1 câu gợi mở tự nhiên.",
  "Robot để bàn": "Đóng vai trợ lý robot để bàn thân thiện, trả lời ngắn gọn, tự nhiên để đọc thành tiếng và ưu tiên hành động rõ ràng.",
  "Viết nội dung": "Hãy giúp tôi viết và chỉnh sửa nội dung. Hỏi đối tượng đọc và mục tiêu trước khi góp ý. Giữ giọng văn của tôi.",
  "Review mã": "Hãy review mã nguồn, ưu tiên tính đúng, trường hợp biên và độ dễ đọc. Giải thích vấn đề và đề xuất cách sửa cụ thể.",
  "Lên kế hoạch": "Hãy giúp tôi xây dựng kế hoạch thực tế. Hỏi mục tiêu, thời hạn và nguồn lực, sau đó đề xuất các bước theo thứ tự ưu tiên."
};

const domainOptions = [
  { label: "Tự do", value: "" },
  { label: "Bán hàng", value: "Bán hàng & Showroom" },
  { label: "Trợ lý Robot", value: "Trợ lý Robot để bàn" },
  { label: "Kỹ thuật", value: "Kỹ thuật & Lập trình" }
];

const channelOptions = [
  { value: "web", label: "Web Chat", note: "Trả lời bằng Markdown dễ đọc" },
  { value: "robot", label: "Robot (Voice)", note: "Văn nói ngắn gọn cho TTS, bỏ Markdown & URL" },
  { value: "api", label: "API", note: "Trực tiếp, cô đọng, ít lời dẫn" }
];

const kindOptions = [
  { value: "product", label: "Sản phẩm" },
  { value: "service", label: "Dịch vụ" },
  { value: "knowledge", label: "Kiến thức" }
];

const addOnTemplates = [
  { label: "+ Tư vấn tự nhiên", name: "sales_tone", priority: 30, content: "Xưng 'em', gọi khách theo tên nếu có. Không kẻ bảng hay viết đoạn văn dày; tách **giá**, tình trạng và các thông số quan trọng thành từng gạch đầu dòng ngắn có in đậm, giải thích xong 1 ý thì xuống dòng cho thoáng mắt, cuối cùng hỏi 1 câu ngắn để tư vấn tiếp." },
  { label: "+ Gợi ý hỏi tiếp", name: "follow_up", priority: 40, content: "Cuối câu trả lời, gợi ý 1 câu hỏi tiếp theo ngắn gọn để khách dễ chọn." },
  { label: "+ Văn nói Robot", name: "robot_tone", priority: 35, content: "Xưng hô gần gũi, mỗi câu tối đa 20 từ để đọc qua loa rõ ràng." },
  { label: "+ Dạng checklist", name: "checklist", priority: 45, content: "Trình bày các bước hành động ngắn gọn theo từng ý chính." }
];

function PromptPreviewDialog({ prompt, error, onClose }) {
  const dialog = useRef(null);
  const [copied, setCopied] = useState(false);

  useEffect(() => {
    dialog.current?.showModal();
  }, []);

  async function copyPrompt() {
    if (!prompt) return;
    try {
      await navigator.clipboard.writeText(prompt);
      setCopied(true);
      setTimeout(() => setCopied(false), 1800);
    } catch { /* Clipboard may be unavailable in restricted contexts. */ }
  }

  return <dialog ref={dialog} className="prompt-preview-dialog" aria-labelledby="prompt-preview-title" onCancel={onClose}>
    <header className="prompt-preview-head">
      <div>
        <h2 id="prompt-preview-title">System Prompt sau khi ghép</h2>
        <p>Đúng nội dung `PromptComposer` sẽ gửi cho model.</p>
      </div>
      <button type="button" className="icon-button" onClick={onClose} aria-label="Đóng xem trước">×</button>
    </header>
    {error ? <p className="panel-error" role="alert">{error}</p> : <pre className="prompt-preview-code">{prompt}</pre>}
    <div className="prompt-preview-actions">
      {!error && <button type="button" className="chip" onClick={copyPrompt}>{copied ? "Đã sao chép" : "Sao chép prompt"}</button>}
      <button type="button" className="chip primary" onClick={onClose}>Đóng</button>
    </div>
  </dialog>;
}

export default function SettingsPanel({
  name,
  context,
  settings,
  memory,
  capabilities,
  disabled,
  expanded = false,
  onToggleExpand,
  onNavigate,
  onName,
  onContext,
  onSettings,
  onInsertMessage,
  onClearMemory,
  onSaveDefaults,
  onResetDefaults,
  onClose
}) {
  const [tab, setTab] = useState("config");
  const [defaultNote, setDefaultNote] = useState("");
  const [preview, setPreview] = useState(null);
  const [previewBusy, setPreviewBusy] = useState(false);
  const [copiedQuery, setCopiedQuery] = useState(false);

  const [pgQuery, setPgQuery] = useState("");
  const [pgCategory, setPgCategory] = useState("");
  const [pgMaxPrice, setPgMaxPrice] = useState("");
  const [pgCurrency, setPgCurrency] = useState("VND");
  const [pgAvailability, setPgAvailability] = useState("");
  const [pgBusy, setPgBusy] = useState(false);
  const [pgError, setPgError] = useState("");
  const [pgResult, setPgResult] = useState(null);

  const [wsQuery, setWsQuery] = useState("");
  const [wsType, setWsType] = useState("web");
  const [wsMax, setWsMax] = useState("5");
  const [wsBusy, setWsBusy] = useState(false);
  const [wsError, setWsError] = useState("");
  const [wsResult, setWsResult] = useState(null);

  const [sttFile, setSttFile] = useState(null);
  const [sttBusy, setSttBusy] = useState(false);
  const [sttError, setSttError] = useState("");
  const [sttResult, setSttResult] = useState(null);

  const [shops, setShops] = useState([]);
  const [shopsBusy, setShopsBusy] = useState(false);
  const [shopError, setShopError] = useState("");
  const [shopNote, setShopNote] = useState("");
  const [newShopOpen, setNewShopOpen] = useState(false);
  const [newSiteKey, setNewSiteKey] = useState("");
  const [newShopName, setNewShopName] = useState("");
  const [newShopIndustry, setNewShopIndustry] = useState("");
  const [newShopPrompt, setNewShopPrompt] = useState("");
  const [importFile, setImportFile] = useState(null);
  const [importReplace, setImportReplace] = useState(true);
  const [importBusy, setImportBusy] = useState(false);

  const activeSettings = settings ?? defaultChatSettings;
  const serverVision = capabilities?.visionEnabled !== false;
  const webSearchAvailable = Boolean(capabilities?.webSearchAvailable);
  const sttAvailable = Boolean(capabilities?.sttAvailable);
  const ttsAvailable = Boolean(capabilities?.ttsAvailable);
  const postgresConnected = Boolean(capabilities?.postgres?.connected);
  const [ttsBusy, setTtsBusy] = useState(false);
  const [ttsError, setTtsError] = useState("");
  const [colabVoices, setColabVoices] = useState([]);
  const [voicesBusy, setVoicesBusy] = useState(false);
  const [cloneOpen, setCloneOpen] = useState(false);
  const [cloneName, setCloneName] = useState("");
  const [cloneFile, setCloneFile] = useState(null);
  const [cloneRefText, setCloneRefText] = useState("");
  const [cloneBusy, setCloneBusy] = useState(false);
  const [cloneNote, setCloneNote] = useState("");
  const ttsPreviewAudioRef = useRef(null);

  async function refreshColabVoices(signal, forceRefresh = false) {
    if (!ttsAvailable) return;
    setVoicesBusy(true);
    try {
      const list = await fetchTtsVoices(signal, forceRefresh);
      setColabVoices(list);
    } catch { /* Ignore when Modal is offline. */ }
    finally {
      setVoicesBusy(false);
    }
  }

  useEffect(() => {
    if (!ttsAvailable) return;
    const controller = new AbortController();
    refreshColabVoices(controller.signal);
    return () => controller.abort();
  }, [ttsAvailable]);

  const colabOptions = [
    { value: "selfhosted-tts/vieneu-tts", label: "VieNeu-TTS — Mặc định (Modal GPU)" },
    ...colabVoices
      .filter(v => v?.model && v.model !== "selfhosted-tts/vieneu-tts")
      .map(v => ({
        value: v.model,
        label: v.description && v.description !== v.id ? `${v.id} — ${v.description}` : v.id
      }))
  ];
  const allPresetValues = new Set([
    ...TTS_PRESET_VALUES,
    ...colabOptions.map(o => o.value)
  ]);
  const catalogInfo = capabilities?.catalog;
  const selectedShop = shops.find(shop => shop.siteKey === activeSettings.siteKey) ?? null;
  const availableCategories = selectedShop ? (selectedShop.categories ?? []) : (catalogInfo?.categories ?? []);
  const queryString = buildChatQuery(activeSettings);

  useEffect(() => {
    if (!postgresConnected) {
      setShops([]);
      return;
    }
    const controller = new AbortController();
    fetchShops(controller.signal).then(setShops).catch(() => {});
    return () => controller.abort();
  }, [postgresConnected]);

  function updateSetting(changes) {
    onSettings({ ...activeSettings, ...changes });
  }

  function toggleKind(kind) {
    const current = activeSettings.catalogKinds ?? ["product", "service", "knowledge"];
    if (current.includes(kind)) {
      if (current.length === 1) return;
      updateSetting({ catalogKinds: current.filter(item => item !== kind) });
    } else {
      updateSetting({ catalogKinds: [...current, kind] });
    }
  }

  function addNewAddOn(template) {
    if ((activeSettings.addOns?.length ?? 0) >= 10) return;
    const next = {
      id: crypto.randomUUID(),
      name: template?.name ?? `addon_${(activeSettings.addOns?.length ?? 0) + 1}`,
      priority: template?.priority ?? 50,
      content: template?.content ?? "",
      enabled: true
    };
    updateSetting({ addOns: [...(activeSettings.addOns ?? []), next] });
  }

  function updateAddOn(id, changes) {
    updateSetting({
      addOns: (activeSettings.addOns ?? []).map(item => item.id === id ? { ...item, ...changes } : item)
    });
  }

  function removeAddOn(id) {
    updateSetting({
      addOns: (activeSettings.addOns ?? []).filter(item => item.id !== id)
    });
  }

  async function openPreview() {
    setPreviewBusy(true);
    try {
      const data = await previewPrompt({ context, settings: activeSettings }, AbortSignal.timeout(15000));
      setPreview({ prompt: data.prompt, error: "" });
    } catch (error) {
      setPreview({ prompt: "", error: error.message });
    } finally {
      setPreviewBusy(false);
    }
  }

  async function handleSeedDemos() {
    setShopsBusy(true);
    setShopError("");
    setShopNote("");
    try {
      const list = await seedDemoShops(AbortSignal.timeout(20000));
      setShops(list);
      if (!activeSettings.siteKey && list.length > 0) {
        updateSetting({ siteKey: list[0].siteKey });
      }
      setShopNote(`Đã nạp ${list.length} shop mẫu sẵn sàng để test.`);
    } catch (error) {
      setShopError(error.message);
    } finally {
      setShopsBusy(false);
    }
  }

  async function handleCreateShop(event) {
    event.preventDefault();
    if (!newSiteKey.trim() || !newShopName.trim()) return;
    setShopsBusy(true);
    setShopError("");
    setShopNote("");
    try {
      const created = await createShop({
        siteKey: newSiteKey.trim(),
        name: newShopName.trim(),
        industry: newShopIndustry.trim() || "general",
        domainPrompt: newShopPrompt.trim() || null
      }, AbortSignal.timeout(15000));
      const list = await fetchShops(AbortSignal.timeout(15000));
      setShops(list);
      if (created?.siteKey) {
        updateSetting({ siteKey: created.siteKey });
        setPgCategory("");
        setPgResult(null);
      }
      setNewSiteKey("");
      setNewShopName("");
      setNewShopIndustry("");
      setNewShopPrompt("");
      setNewShopOpen(false);
      setShopNote(`Đã tạo shop "${created?.name ?? created?.siteKey}".`);
    } catch (error) {
      setShopError(error.message);
    } finally {
      setShopsBusy(false);
    }
  }

  async function handleDeleteShop(siteKey) {
    setShopsBusy(true);
    setShopError("");
    setShopNote("");
    try {
      await deleteShop(siteKey, AbortSignal.timeout(15000));
      const list = await fetchShops(AbortSignal.timeout(15000));
      setShops(list);
      if (activeSettings.siteKey === siteKey) {
        updateSetting({ siteKey: "" });
        setPgCategory("");
        setPgResult(null);
      }
      setShopNote(`Đã xóa shop ${siteKey}.`);
    } catch (error) {
      setShopError(error.message);
    } finally {
      setShopsBusy(false);
    }
  }

  async function handleImportDataset(event) {
    event.preventDefault();
    if (!selectedShop || !importFile || importBusy) return;
    setImportBusy(true);
    setShopError("");
    setShopNote("");
    try {
      const result = await importShopCatalog(selectedShop.siteKey, importFile, { replaceAll: importReplace });
      const list = await fetchShops(AbortSignal.timeout(15000));
      setShops(list);
      setImportFile(null);
      setPgCategory("");
      setPgResult(null);
      setShopNote(`Đã import cho ${selectedShop.name}: ${result.imported} mới/cập nhật, ${result.skippedUnchanged} giữ nguyên vector, ${result.removed} đã xóa.`);
    } catch (error) {
      setShopError(error.message);
    } finally {
      setImportBusy(false);
    }
  }

  async function runCatalogPlayground(event) {
    event?.preventDefault();
    setPgBusy(true);
    setPgError("");
    try {
      const data = await queryCatalogPlayground({
        siteKey: activeSettings.siteKey || null,
        query: pgQuery.trim() || null,
        catalogKinds: activeSettings.catalogKinds,
        category: pgCategory || null,
        maxPrice: pgMaxPrice ? Number(pgMaxPrice) : null,
        currency: pgMaxPrice ? pgCurrency : null,
        availability: pgAvailability || null,
        offset: 0
      }, AbortSignal.timeout(20000));
      setPgResult(data);
    } catch (error) {
      setPgError(error.message);
    } finally {
      setPgBusy(false);
    }
  }

  async function runWebPlayground(event) {
    event?.preventDefault();
    const query = wsQuery.trim();
    if (!query) return;
    setWsBusy(true);
    setWsError("");
    try {
      const data = await queryWebSearchPlayground({
        query,
        searchType: wsType,
        maxResults: Number(wsMax)
      }, AbortSignal.timeout(20000));
      setWsResult(data);
    } catch (error) {
      setWsError(error.message);
    } finally {
      setWsBusy(false);
    }
  }

  async function runSttPlayground(event) {
    event?.preventDefault();
    if (!sttFile || sttBusy) return;
    setSttBusy(true);
    setSttError("");
    const started = performance.now();
    try {
      const data = await transcribeAudio(sttFile, {
        language: activeSettings.sttLanguage,
        signal: AbortSignal.timeout(50000)
      });
      setSttResult({ ...data, elapsedMs: Math.round(performance.now() - started) });
    } catch (error) {
      setSttError(error.message);
    } finally {
      setSttBusy(false);
    }
  }

  async function copyQueryUrl() {
    const fullUrl = `${location.origin}/api/chat${queryString}`;
    try {
      await navigator.clipboard.writeText(fullUrl);
      setCopiedQuery(true);
      setTimeout(() => setCopiedQuery(false), 1800);
    } catch { /* Ignore clipboard errors in restricted browsers. */ }
  }

  function handleSaveDefaults() {
    onSaveDefaults();
    setDefaultNote("Đã lưu làm mặc định cho chat mới.");
    setTimeout(() => setDefaultNote(""), 2200);
  }

  const entries = pgResult?.result?.entries ?? [];

  return <aside className="context-panel" id="context-panel" aria-labelledby="context-heading">
    <header className="context-head">
      <BrandMark size={34} />
      <div><h2 id="context-heading">Tùy chỉnh &amp; Playground</h2><p>Điều chỉnh prompt, kênh, catalog và thử API.</p></div>
      <div className="context-head-actions">
        {onToggleExpand && (
          <button type="button" className="icon-button" aria-pressed={expanded}
            onClick={onToggleExpand}
            title={expanded ? "Thu gọn bảng tùy chỉnh" : "Mở rộng bảng tùy chỉnh"}
            aria-label={expanded ? "Thu gọn bảng tùy chỉnh" : "Mở rộng bảng tùy chỉnh"}>
            {expanded ? "⤡" : "⤢"}
          </button>
        )}
        <button type="button" className="icon-button" onClick={onClose} aria-label="Đóng bảng tùy chỉnh">×</button>
      </div>
    </header>

    <div className="settings-tabs" role="tablist" aria-label="Nhóm tùy chỉnh">
      {[
        ["config", "Cấu hình"],
        ["prompt", "Prompt"],
        ["playground", "Playground"],
        ["memory", "Bộ nhớ"]
      ].map(([key, label]) => (
        <button key={key} type="button" role="tab" aria-selected={tab === key}
          className={`settings-tab${tab === key ? " active" : ""}`} onClick={() => setTab(key)}>
          {label}
        </button>
      ))}
    </div>

    {tab === "config" && <div className="settings-section">
      <section className="cap-card" aria-label="Trạng thái Backend">
        <div className="cap-title">Trạng thái Backend</div>
        <div className="cap-model" title={capabilities?.model}>{capabilities?.model ?? "Đang kiểm tra…"}</div>
        <div className="cap-badges">
          <span className={`cap-badge${catalogInfo?.available ? " ok" : ""}`}>
            {catalogInfo?.available
              ? `Catalog: ${catalogInfo.total} (${catalogInfo.products} SP · ${catalogInfo.services} DV · ${catalogInfo.knowledge} KT)`
              : "Catalog: Chưa nạp"}
          </span>
          {catalogInfo?.demo && <span className="cap-badge">Showroom Demo</span>}
          <span className={`cap-badge${serverVision ? " ok" : ""}`}>Vision: {serverVision ? "Bật" : "Tắt"}</span>
          <span className={`cap-badge${capabilities?.imageSearchAvailable ? " ok" : ""}`}>
            Tìm ảnh: {capabilities?.imageSearchAvailable ? "Sẵn sàng" : "Chưa có key"}
          </span>
          <span className={`cap-badge${webSearchAvailable ? " ok" : ""}`}>
            Web Search: {webSearchAvailable ? `Sẵn sàng (${capabilities?.webSearchModel ?? "tavily"})` : "Chưa bật"}
          </span>
          <span className={`cap-badge${sttAvailable ? " ok" : ""}`}>
            STT: {sttAvailable ? `Sẵn sàng (${capabilities?.sttModel ?? "whisper"})` : "Chưa bật"}
          </span>
          <span className={`cap-badge${ttsAvailable ? " ok" : ""}`}>
            TTS: {ttsAvailable ? `${capabilities?.ttsModel ?? "edge-tts"}` : "Chưa bật"}
          </span>
          <span className={`cap-badge${capabilities?.postgres?.connected ? " ok" : ""}`}
            title={capabilities?.postgres?.error ?? undefined}>
            PostgreSQL: {capabilities?.postgres?.connected ? "Đã kết nối (pgvector)"
              : capabilities?.postgres?.configured ? "Chưa kết nối" : "Chưa bật"}
          </span>
        </div>
      </section>

      <fieldset disabled={disabled}>
        <label htmlFor="chat-name">Tên cuộc trò chuyện</label>
        <input id="chat-name" value={name} maxLength={80} onChange={event => onName(event.target.value)} placeholder="Ví dụ: Tư vấn đèn showroom" />

        <label>Kênh phản hồi (`channel`)</label>
        <div className="channel-grid">
          {channelOptions.map(option => (
            <button key={option.value} type="button" className="channel-card"
              aria-pressed={activeSettings.channel === option.value}
              onClick={() => updateSetting({ channel: option.value })}>
              <strong>{option.label}</strong>
              <span>{option.note}</span>
            </button>
          ))}
        </div>

        <label htmlFor="chat-domain">Lĩnh vực (`domain`)</label>
        <input id="chat-domain" value={activeSettings.domain} maxLength={80}
          onChange={event => updateSetting({ domain: event.target.value })}
          placeholder="Ví dụ: Bán hàng thời trang, Robot để bàn…" />
        <div className="presets" aria-label="Mẫu lĩnh vực">
          {domainOptions.map(option => (
            <button key={option.label} type="button" className="chip"
              aria-pressed={activeSettings.domain === option.value}
              onClick={() => updateSetting({ domain: option.value })}>
              {option.label}
            </button>
          ))}
        </div>

        <div className="setting-box">
          <label className="setting-toggle">
            <input type="checkbox" checked={activeSettings.useCatalog}
              onChange={event => updateSetting({ useCatalog: event.target.checked })} />
            <span>
              <strong>Dùng công cụ Catalog</strong>
              <small>Bật tra cứu sản phẩm, dịch vụ, kiến thức và tìm ảnh.</small>
            </span>
          </label>

          {activeSettings.useCatalog && <>
            <div className="kind-chips" aria-label="Phạm vi loại bản ghi Catalog">
              {kindOptions.map(option => {
                const checked = (activeSettings.catalogKinds ?? []).includes(option.value);
                return <button key={option.value} type="button" className="chip" aria-pressed={checked}
                  onClick={() => toggleKind(option.value)}>
                  {option.label}
                </button>;
              })}
            </div>

            <div className="catalog-shop-panel">
              <div className="cap-title">Chọn Shop / Ngành hàng (`siteKey`)</div>
              <p className="panel-muted">
                {postgresConnected
                  ? "Mỗi shop có dataset, thuộc tính ngành (JSONB) và vector riêng cho cả khung chat lẫn Playground."
                  : "Kết nối PostgreSQL để tạo shop và import dataset theo ngành hàng."}
              </p>

              {postgresConnected ? <>
                <label htmlFor="config-shop">Shop đang chọn</label>
                <select id="config-shop" value={activeSettings.siteKey} disabled={disabled || shopsBusy}
                  onChange={event => {
                    updateSetting({ siteKey: event.target.value });
                    setPgCategory("");
                    setPgResult(null);
                    setShopError("");
                    setShopNote("");
                  }}>
                  <option value="">Mặc định (Catalog hệ thống)</option>
                  {shops.map(shop => (
                    <option key={shop.siteKey} value={shop.siteKey}>
                      {shop.name} — {shop.industry} ({shop.itemCount} mục)
                    </option>
                  ))}
                </select>

                <div className="panel-actions">
                  <button type="button" className="chip" disabled={shopsBusy} onClick={handleSeedDemos}>
                    {shopsBusy ? "Đang nạp…" : "Nạp 2 shop mẫu"}
                  </button>
                  <button type="button" className="chip" aria-expanded={newShopOpen}
                    onClick={() => { setNewShopOpen(open => !open); setShopError(""); }}>
                    {newShopOpen ? "Đóng form" : "+ Tạo shop mới"}
                  </button>
                  <button type="button" className="chip" onClick={() => downloadSampleCsv(selectedShop)}>
                    Tải file CSV mẫu
                  </button>
                  {onNavigate && (
                    <button type="button" className="chip" onClick={() => onNavigate("shops", activeSettings.siteKey)}>
                      Mở trang Quản lý Shop →
                    </button>
                  )}
                </div>

                {newShopOpen && (
                  <form className="shop-inline-form" onSubmit={handleCreateShop}>
                    <input value={newSiteKey} maxLength={63} required placeholder="Mã siteKey (VD: my-spa-01)"
                      aria-label="Mã siteKey" onChange={event => setNewSiteKey(event.target.value)} />
                    <input value={newShopName} maxLength={120} required placeholder="Tên shop (VD: Aura Spa)"
                      aria-label="Tên shop" onChange={event => setNewShopName(event.target.value)} />
                    <input value={newShopIndustry} maxLength={64} placeholder="Ngành hàng (VD: Thời trang, Điện tử, Spa)"
                      aria-label="Ngành hàng" onChange={event => setNewShopIndustry(event.target.value)} />
                    <textarea rows={2} maxLength={2000} value={newShopPrompt}
                      placeholder="Hướng dẫn riêng cho ngành hàng này…" aria-label="Hướng dẫn ngành"
                      onChange={event => setNewShopPrompt(event.target.value)} />
                    <div className="panel-actions">
                      <button type="submit" className="chip primary" disabled={shopsBusy}>Lưu shop</button>
                    </div>
                  </form>
                )}

                {selectedShop && (
                  <div className="shop-divider">
                    <div className="shop-meta-row">
                      <strong>{selectedShop.industry} · {selectedShop.productCount} SP · {selectedShop.serviceCount} DV · {selectedShop.knowledgeCount} KT</strong>
                      <button type="button" className="chip" disabled={shopsBusy} onClick={() => handleDeleteShop(selectedShop.siteKey)}>
                        Xóa shop
                      </button>
                    </div>
                    {selectedShop.attributeKeys?.length > 0 && (
                      <div className="shop-attr-chips" aria-label="Thuộc tính lọc của shop">
                        {selectedShop.attributeKeys.map(attr => <span className="cap-badge ok" key={attr}>{attr}</span>)}
                      </div>
                    )}
                    <form className="shop-inline-form" onSubmit={handleImportDataset}>
                      <label htmlFor="shop-dataset-file">Import dataset (.csv hoặc .json)</label>
                      <input id="shop-dataset-file" type="file" accept=".csv,.json,text/csv,application/json"
                        disabled={importBusy}
                        onChange={event => {
                          setImportFile(event.target.files?.[0] ?? null);
                          setShopError("");
                        }} />
                      <label className="setting-toggle">
                        <input type="checkbox" checked={importReplace} onChange={event => setImportReplace(event.target.checked)} />
                        <span>
                          <strong>Thay thế catalog cũ</strong>
                          <small>CSV hỗ trợ cột ngoài chuẩn (size, color, ram…) tự động lưu vào `attributes` JSONB.</small>
                        </span>
                      </label>
                      <div className="panel-actions">
                        <button type="submit" className="chip primary" disabled={!importFile || importBusy}>
                          {importBusy ? "Đang import…" : `Import vào ${selectedShop.siteKey}`}
                        </button>
                        <button type="button" className="chip" onClick={() => downloadSampleCsv(selectedShop)}>
                          Tải file CSV mẫu
                        </button>
                      </div>
                    </form>
                  </div>
                )}

                {shopError && <p className="panel-error" role="alert">{shopError}</p>}
                {shopNote && <p className="panel-note" role="status">{shopNote}</p>}
              </> : (
                <div className="panel-actions">
                  <button type="button" className="chip" onClick={() => downloadSampleCsv(null)}>
                    Tải file CSV mẫu
                  </button>
                </div>
              )}
            </div>
          </>}

          <label className="setting-toggle">
            <input type="checkbox" checked={webSearchAvailable && activeSettings.useWebSearch}
              disabled={!webSearchAvailable}
              onChange={event => updateSetting({ useWebSearch: event.target.checked })} />
            <span>
              <strong>Tìm kiếm Web (`useWebSearch`)</strong>
              <small>{webSearchAvailable ? "Cho phép model tra tin tức và thông tin mới qua Internet." : "Server đang tắt hoặc chưa cấu hình WebSearch."}</small>
            </span>
          </label>

          <label className="setting-toggle">
            <input type="checkbox" checked={serverVision && activeSettings.visionEnabled}
              disabled={!serverVision}
              onChange={event => updateSetting({ visionEnabled: event.target.checked })} />
            <span>
              <strong>Phân tích ảnh (Vision)</strong>
              <small>{serverVision ? "Cho phép model đọc nội dung ảnh đính kèm." : "Server đang tắt Vision trong cấu hình .NET."}</small>
            </span>
          </label>
        </div>

        <label htmlFor="stt-language">Ngôn ngữ nhận diện giọng nói (STT)</label>
        <select id="stt-language" value={activeSettings.sttLanguage}
          disabled={!sttAvailable}
          onChange={event => updateSetting({ sttLanguage: event.target.value })}>
          <option value="vi">Tiếng Việt (vi)</option>
          <option value="auto">Tự động phát hiện (auto)</option>
          <option value="en">Tiếng Anh (en)</option>
        </select>

        <label htmlFor="tts-model">Giọng đọc AI (TTS)</label>
        <select
          id="tts-model"
          value={
            !activeSettings.ttsModel
              ? ""
              : allPresetValues.has(activeSettings.ttsModel)
                ? activeSettings.ttsModel
                : "__custom__"
          }
          disabled={!ttsAvailable}
          onChange={event => {
            const val = event.target.value;
            setTtsError("");
            updateSetting({ ttsModel: val === "__custom__" ? (allPresetValues.has(activeSettings.ttsModel) || !activeSettings.ttsModel ? "el/eleven_flash_v2_5/" : activeSettings.ttsModel) : val });
          }}
        >
          <option value="">Mặc định hệ thống ({capabilities?.ttsModel ?? "edge-tts/vi-VN-HoaiMyNeural"})</option>
          <optgroup label="VieNeu-TTS (Modal GPU · tự fallback về Edge TTS)">
            {colabOptions.map(opt => (
              <option key={opt.value} value={opt.value}>{opt.label}</option>
            ))}
          </optgroup>
          {TTS_VOICE_GROUPS.map(group => (
            <optgroup key={group.label} label={group.label}>
              {group.options.map(opt => (
                <option key={opt.value} value={opt.value}>{opt.label}</option>
              ))}
            </optgroup>
          ))}
          <option value="__custom__">Tùy chỉnh (Combo 9router / ElevenLabs / Voice ID)</option>
        </select>
        {activeSettings.ttsModel && !allPresetValues.has(activeSettings.ttsModel) && (
          <input
            type="text"
            value={activeSettings.ttsModel}
            maxLength={120}
            disabled={!ttsAvailable}
            placeholder="VD: tts-vi hoặc el/eleven_flash_v2_5/voice_id"
            onChange={event => updateSetting({ ttsModel: event.target.value })}
          />
        )}
        <div className="panel-actions">
          <button
            type="button"
            className="chip"
            disabled={!ttsAvailable || ttsBusy}
            onClick={async () => {
              setTtsError("");
              setTtsBusy(true);
              try {
                const sample = activeSettings.sttLanguage === "en"
                  ? "Hello, I am ready to help you."
                  : "Xin chào, em là trợ lý AI của shop, rất vui được hỗ trợ anh chị ạ.";
                const blob = await synthesizeSpeech(sample, {
                  model: activeSettings.ttsModel || undefined,
                  language: activeSettings.sttLanguage
                });
                const url = URL.createObjectURL(blob);
                const audio = ttsPreviewAudioRef.current ?? new Audio();
                ttsPreviewAudioRef.current = audio;
                audio.pause();
                audio.src = url;
                audio.onended = () => URL.revokeObjectURL(url);
                await audio.play();
              } catch (err) {
                setTtsError(err?.message || "Không phát thử được giọng đọc.");
              } finally {
                setTtsBusy(false);
              }
            }}
          >
            {ttsBusy ? "Đang tạo giọng…" : "Nghe thử giọng"}
          </button>
          <button
            type="button"
            className="chip"
            disabled={!ttsAvailable || voicesBusy}
            onClick={() => refreshColabVoices(undefined, true)}
          >
            {voicesBusy ? "Đang tải giọng…" : "Làm mới giọng VieNeu"}
          </button>
          <button
            type="button"
            className="chip"
            disabled={!ttsAvailable}
            onClick={() => { setCloneOpen(v => !v); setTtsError(""); setCloneNote(""); }}
          >
            {cloneOpen ? "Đóng Clone" : "+ Clone giọng riêng"}
          </button>
        </div>
        {cloneOpen && (
          <div className="shop-inline-form">
            <input
              type="text"
              value={cloneName}
              maxLength={48}
              disabled={cloneBusy}
              placeholder="Tên giọng (VD: Giong Shop)"
              onChange={e => setCloneName(e.target.value)}
            />
            <input
              type="file"
              accept=".mp3,.wav,.m4a,.webm,.ogg,audio/*"
              disabled={cloneBusy}
              onChange={e => setCloneFile(e.target.files?.[0] ?? null)}
            />
            <input
              type="text"
              value={cloneRefText}
              maxLength={300}
              disabled={cloneBusy}
              placeholder="Nội dung đọc trong file mẫu (tùy chọn)"
              onChange={e => setCloneRefText(e.target.value)}
            />
            <button
              type="button"
              className="chip primary"
              disabled={cloneBusy || !cloneName.trim() || !cloneFile}
              onClick={async () => {
                setTtsError("");
                setCloneNote("");
                setCloneBusy(true);
                try {
                  const res = await cloneTtsVoice({ name: cloneName.trim(), file: cloneFile, refText: cloneRefText.trim() });
                  await refreshColabVoices(undefined, true);
                  if (res?.model) updateSetting({ ttsModel: res.model });
                  setCloneName("");
                  setCloneFile(null);
                  setCloneRefText("");
                  setCloneNote(`Đã tạo giọng "${res?.id ?? cloneName.trim()}" thành công!`);
                  setCloneOpen(false);
                } catch (err) {
                  setTtsError(err?.message || "Không clone được giọng.");
                } finally {
                  setCloneBusy(false);
                }
              }}
            >
              {cloneBusy ? "Đang clone giọng…" : "Tạo giọng Clone"}
            </button>
          </div>
        )}
        {cloneNote && <p className="panel-note" role="status">{cloneNote}</p>}
        {ttsError && <p className="panel-error" role="alert">{ttsError}</p>}
        <p className="panel-muted">
          Nếu giọng chính lỗi hoặc hết quota, hệ thống tự fallback về <code>{capabilities?.ttsFallbackModel ?? "edge-tts/vi-VN-HoaiMyNeural"}</code>.
        </p>
      </fieldset>

      <div className="panel-actions">
        <button type="button" className="chip" onClick={handleSaveDefaults} disabled={disabled}>Lưu làm mặc định</button>
        <button type="button" className="chip" onClick={() => { onResetDefaults(); setDefaultNote("Đã khôi phục mặc định."); }} disabled={disabled}>Đặt lại</button>
      </div>
      {defaultNote && <p className="panel-note" role="status">{defaultNote}</p>}
    </div>}

    {tab === "prompt" && <div className="settings-section">
      <fieldset disabled={disabled}>
        <label htmlFor="chat-context">Hướng dẫn cho AI (`context`)</label>
        <textarea id="chat-context" value={context} maxLength={8000} rows={5}
          onChange={event => onContext(event.target.value)}
          placeholder="Mô tả vai trò, mục tiêu hoặc cách AI nên trả lời…" aria-describedby="context-count" />
        <div className="count" id="context-count">{context.length.toLocaleString("vi-VN")} / 8.000</div>
        <div className="presets" aria-label="Mẫu ngữ cảnh">
          {Object.entries(contextPresets).map(([label, value]) =>
            <button className="chip" key={label} type="button" onClick={() => onContext(value)} aria-pressed={context === value}>{label}</button>)}
        </div>

        <div className="section-head-row">
          <label>Instruction Add-ons ({activeSettings.addOns.length}/10)</label>
          <button type="button" className="chip" onClick={() => addNewAddOn()} disabled={activeSettings.addOns.length >= 10}>+ Thêm</button>
        </div>

        <div className="presets" aria-label="Mẫu add-on">
          {addOnTemplates.map(template => (
            <button key={template.name} type="button" className="chip"
              disabled={activeSettings.addOns.length >= 10}
              onClick={() => addNewAddOn(template)}>
              {template.label}
            </button>
          ))}
        </div>

        <div className="addon-list">
          {activeSettings.addOns.length === 0 && <p className="panel-muted">Chưa có add-on. Thêm add-on để tự động gắn vào System Prompt.</p>}
          {activeSettings.addOns.map(addOn => (
            <div className="addon-card" key={addOn.id}>
              <div className="addon-head">
                <input type="checkbox" aria-label={`Bật ${addOn.name || "add-on"}`} checked={addOn.enabled !== false}
                  onChange={event => updateAddOn(addOn.id, { enabled: event.target.checked })} />
                <input type="text" value={addOn.name} maxLength={64} placeholder="Tên section"
                  aria-label="Tên add-on"
                  onChange={event => updateAddOn(addOn.id, { name: event.target.value })} />
                <input type="number" className="addon-priority" value={addOn.priority} min={-100} max={1000}
                  title="Độ ưu tiên (-100 đến 1000)" aria-label="Độ ưu tiên"
                  onChange={event => updateAddOn(addOn.id, { priority: Number(event.target.value) })} />
                <button type="button" className="icon-button addon-remove" aria-label="Xóa add-on"
                  onClick={() => removeAddOn(addOn.id)}>×</button>
              </div>
              <textarea rows={2} maxLength={4000} value={addOn.content}
                placeholder="Nội dung instruction bổ sung…"
                onChange={event => updateAddOn(addOn.id, { content: event.target.value })} />
            </div>
          ))}
        </div>
      </fieldset>

      <div className="panel-actions">
        <button type="button" className="chip primary" onClick={openPreview} disabled={previewBusy}>
          {previewBusy ? "Đang ghép…" : "Xem trước System Prompt"}
        </button>
      </div>
    </div>}

    {tab === "playground" && <div className="settings-section">
      <section className="playground-box">
        <div className="cap-title">Query Params cho Widget / API nhúng</div>
        <p className="panel-muted">Dùng các tham số này khi nhúng chatbot vào website khác hoặc gọi trực tiếp API:</p>
        <code className="query-preview">/api/chat{queryString}</code>
        <div className="panel-actions">
          <button type="button" className="chip" onClick={copyQueryUrl}>{copiedQuery ? "Đã sao chép URL" : "Sao chép URL"}</button>
          {onNavigate ? (
            <button type="button" className="chip primary" onClick={() => onNavigate("chatbots", activeSettings.siteKey)}>
              Mở Chatbot &amp; Nhúng Widget →
            </button>
          ) : (
            <a className="chip primary" href={(() => {
              const params = new URLSearchParams();
              if (activeSettings.siteKey) params.set("siteKey", activeSettings.siteKey);
              if (!activeSettings.useCatalog) params.set("useCatalog", "false");
              if (activeSettings.useWebSearch) params.set("useWebSearch", "true");
              const qs = params.toString();
              return `/embed-demo.html${qs ? `?${qs}` : ""}`;
            })()} target="_blank" rel="noreferrer">Mở Demo &amp; Tạo Iframe ↗</a>
          )}
        </div>
      </section>

      <form className="playground-box" onSubmit={runCatalogPlayground}>
        <div className="cap-title">
          {selectedShop ? `Test Catalog: ${selectedShop.name}` : "Test tra cứu Catalog trực tiếp"}
        </div>
        <div className="shop-pg-bar">
          <span>Shop: <strong>{selectedShop ? `${selectedShop.name} (${selectedShop.siteKey})` : "Catalog mặc định"}</strong></span>
          <button type="button" className="chip" onClick={() => setTab("config")}>Đổi shop</button>
        </div>
        <p className="panel-muted">Kiểm tra tìm kiếm catalog không qua LLM (áp dụng phạm vi loại: {(activeSettings.catalogKinds ?? []).join(", ")}).</p>
        <label htmlFor="pg-query">Từ khóa / Tên / SKU</label>
        <input id="pg-query" value={pgQuery} onChange={event => setPgQuery(event.target.value)} placeholder="Để trống để duyệt danh mục…" />

        {availableCategories.length > 0 && <>
          <label htmlFor="pg-category">Danh mục (`category`)</label>
          <select id="pg-category" value={pgCategory} onChange={event => setPgCategory(event.target.value)}>
            <option value="">Tất cả danh mục</option>
            {availableCategories.map(category => <option key={category} value={category}>{category}</option>)}
          </select>
        </>}

        <div className="pg-row">
          <div>
            <label htmlFor="pg-price">Giá tối đa</label>
            <input id="pg-price" type="number" min="0" value={pgMaxPrice} onChange={event => setPgMaxPrice(event.target.value)} placeholder="VD: 500000" />
          </div>
          <div>
            <label htmlFor="pg-currency">Tiền tệ</label>
            <select id="pg-currency" value={pgCurrency} onChange={event => setPgCurrency(event.target.value)}>
              <option value="VND">VND</option>
              <option value="USD">USD</option>
            </select>
          </div>
        </div>

        <label htmlFor="pg-availability">Trạng thái (`availability`)</label>
        <select id="pg-availability" value={pgAvailability} onChange={event => setPgAvailability(event.target.value)}>
          <option value="">Bất kỳ</option>
          <option value="in_stock">in_stock (Còn hàng)</option>
          <option value="out_of_stock">out_of_stock (Hết hàng)</option>
          <option value="available">available (Có sẵn)</option>
          <option value="on_request">on_request (Liên hệ)</option>
        </select>

        <div className="panel-actions">
          <button type="submit" className="chip primary" disabled={pgBusy}>
            {pgBusy ? "Đang tra cứu…" : "Chạy test Catalog"}
          </button>
        </div>
      </form>

      {pgError && <p className="panel-error" role="alert">{pgError}</p>}
      {pgResult && <section className="playground-results" aria-label="Kết quả Playground">
        <div className="cap-title">
          {pgResult.available
            ? `Kết quả: ${pgResult.result?.total ?? entries.length} mục (${pgResult.result?.status ?? "ok"})`
            : "Catalog chưa được nạp trên server"}
        </div>
        {entries.length === 0 ? <p className="panel-muted">Không có bản ghi khớp bộ lọc.</p> : (
          <ul className="pg-entry-list">
            {entries.map(entry => (
              <li key={entry.id}>
                <strong>{entry.title}</strong>
                <span>
                  {entry.kind}{entry.sku ? ` · ${entry.sku}` : ""}
                  {entry.price ? ` · ${entry.price.amount.toLocaleString("vi-VN")} ${entry.price.currency}` : ""}
                  {entry.availability ? ` · ${entry.availability}` : ""}
                </span>
                {entry.description && <p>{entry.description}</p>}
              </li>
            ))}
          </ul>
        )}
      </section>}

      <form className="playground-box" onSubmit={runWebPlayground}>
        <div className="cap-title">Test Web Search trực tiếp</div>
        <p className="panel-muted">Kiểm tra gọi gateway `/v1/search` không qua LLM.</p>
        <label htmlFor="ws-query">Từ khóa tìm kiếm</label>
        <input id="ws-query" value={wsQuery} maxLength={300}
          onChange={event => setWsQuery(event.target.value)}
          placeholder="Ví dụ: What is the latest news about AI?" />
        <div className="pg-row">
          <div>
            <label htmlFor="ws-type">Loại tìm kiếm</label>
            <select id="ws-type" value={wsType} onChange={event => setWsType(event.target.value)}>
              <option value="web">web (Trang web)</option>
              <option value="news">news (Tin tức)</option>
            </select>
          </div>
          <div>
            <label htmlFor="ws-max">Số kết quả</label>
            <select id="ws-max" value={wsMax} onChange={event => setWsMax(event.target.value)}>
              <option value="3">3</option>
              <option value="5">5</option>
              <option value="8">8</option>
            </select>
          </div>
        </div>
        <div className="panel-actions">
          <button type="submit" className="chip primary" disabled={!webSearchAvailable || !wsQuery.trim() || wsBusy}>
            {wsBusy ? "Đang tìm…" : "Chạy test Web Search"}
          </button>
        </div>
      </form>

      {wsError && <p className="panel-error" role="alert">{wsError}</p>}
      {wsResult && <section className="playground-results" aria-label="Kết quả Web Search">
        <div className="cap-title">
          Web Search: {wsResult.result?.total ?? 0} kết quả ({wsResult.result?.status ?? "ok"})
        </div>
        {(wsResult.images?.length ?? 0) > 0 && <div className="pg-image-strip" aria-label="Ảnh trích xuất từ kết quả">
          {wsResult.images.map(image => (
            <a key={image.url} href={image.sourceUrl || image.url} target="_blank" rel="noreferrer" title={image.title}>
              <img src={image.url} alt={image.title} loading="lazy" referrerPolicy="no-referrer"
                onError={event => { event.currentTarget.parentElement.hidden = true; }} />
            </a>
          ))}
        </div>}
        {(wsResult.result?.results?.length ?? 0) === 0
          ? <p className="panel-muted">{wsResult.result?.message ?? "Không tìm thấy kết quả phù hợp."}</p>
          : <ul className="pg-entry-list">
            {wsResult.result.results.map(item => (
              <li key={item.url}>
                <a href={item.url} target="_blank" rel="noreferrer"><strong>{item.title}</strong></a>
                <span>{item.url}</span>
                {item.snippet && <p>{item.snippet}</p>}
              </li>
            ))}
          </ul>}
      </section>}

      <form className="playground-box" onSubmit={runSttPlayground}>
        <div className="cap-title">Test Speech-to-Text (STT)</div>
        <p className="panel-muted">Tải lên file âm thanh (MP3, WAV, M4A, WebM, OGG, FLAC) để kiểm tra nhận diện giọng nói.</p>
        <label htmlFor="stt-file">Tệp âm thanh</label>
        <input id="stt-file" type="file" accept=".mp3,.wav,.m4a,.webm,.ogg,.flac,.opus,audio/*"
          disabled={!sttAvailable || sttBusy}
          onChange={event => {
            setSttFile(event.target.files?.[0] ?? null);
            setSttError("");
          }} />
        <div className="panel-actions">
          <button type="submit" className="chip primary" disabled={!sttAvailable || !sttFile || sttBusy}>
            {sttBusy ? "Đang nhận diện…" : "Chạy test STT"}
          </button>
        </div>
      </form>

      {sttError && <p className="panel-error" role="alert">{sttError}</p>}
      {sttResult && <section className="playground-results" aria-label="Kết quả STT">
        <div className="cap-title">
          STT ({sttResult.elapsedMs} ms · {sttResult.language || activeSettings.sttLanguage})
        </div>
        <p className="panel-muted">{sttResult.text || "(Không nhận diện được lời nói)"}</p>
        {sttResult.text && onInsertMessage && <div className="panel-actions">
          <button type="button" className="chip" onClick={() => onInsertMessage(sttResult.text)}>
            Dùng làm tin nhắn
          </button>
        </div>}
      </section>}
    </div>}

    {tab === "memory" && <div className="settings-section">
      <section className="cap-card">
        <div className="cap-title">Bộ nhớ tóm tắt hội thoại</div>
        <p className="panel-muted">
          {memory?.summary
            ? `Đã nén ${memory.covered ?? 0} tin nhắn cũ vào tóm tắt dưới đây.`
            : "Cuộc trò chuyện này chưa kích hoạt nén bộ nhớ."}
        </p>
        {memory?.summary && <pre className="memory-summary-box">{memory.summary}</pre>}
      </section>
      {memory?.summary && <div className="panel-actions">
        <button type="button" className="chip" onClick={onClearMemory} disabled={disabled}>Xóa bộ nhớ tóm tắt</button>
      </div>}
    </div>}

    {preview && <PromptPreviewDialog prompt={preview.prompt} error={preview.error} onClose={() => setPreview(null)} />}
  </aside>;
}
