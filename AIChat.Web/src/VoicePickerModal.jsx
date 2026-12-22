import { useEffect, useMemo, useRef, useState } from "react";
import { fetchTtsVoices, synthesizeSpeech } from "./chat-api";
import {
  FALLBACK_GEMINI_LIVE_MODELS,
  FALLBACK_GEMINI_LIVE_VOICES,
  GEMINI_LIVE_VAD_LEVELS,
  fetchGeminiLiveModels,
  loadGeminiLiveConfig,
  loadVoiceMode,
  normalizeGeminiLiveConfig,
  saveGeminiLiveConfig,
  saveVoiceMode
} from "./gemini-live-client";
import { loadSkipVoicePicker, saveSkipVoicePicker } from "./robot-helpers";
import { TTS_VOICE_GROUPS, getCachedColabVoices, setCachedColabVoices } from "./VoiceSettingsFields";

const PRESET_DESCRIPTIONS = {
  "edge-tts/vi-VN-HoaiMyNeural": { name: "Hoài My", subtitle: "Nhanh (~1s) · Nữ, tự nhiên (Tiếng Việt)", lang: "vi" },
  "edge-tts/vi-VN-NamMinhNeural": { name: "Nam Minh", subtitle: "Nhanh (~1s) · Nam, trầm ấm (Tiếng Việt)", lang: "vi" },
  "edge-tts/en-US-AriaNeural": { name: "Aria", subtitle: "Fast (~1s) · Clear & friendly (English)", lang: "en" },
  "google-tts/vi": { name: "Chị Google", subtitle: "Nhanh (~1s) · Nữ (Tiếng Việt)", lang: "vi" },
  "selfhosted-tts/vieneu-tts": { name: "VieNeu Mặc định", subtitle: "Tự nhiên · Giọng Việt (Modal GPU)", lang: "vi" }
};

function shortNameFromModel(model) {
  const tail = String(model ?? "").split("/").pop() || model || "AI Voice";
  return tail.replace(/Neural$/i, "").replace(/_/g, " ");
}

function isEnglishVoiceEntry(model, label) {
  const lower = `${model} ${label}`.toLowerCase();
  return lower.includes("kokoro") || lower.includes("/en-") || lower.includes("english");
}

function buildVoiceCatalog(capabilities, colabVoices, currentModel) {
  const items = [];
  const seen = new Set();

  const pushVoice = (value, name, subtitle, lang) => {
    if (seen.has(value)) return;
    seen.add(value);
    items.push({ value, name, subtitle, lang });
  };

  const defaultModel = capabilities?.ttsModel || "edge-tts/vi-VN-NamMinhNeural";
  const defaultPreset = PRESET_DESCRIPTIONS[defaultModel];
  pushVoice(
    "",
    defaultPreset?.name ?? shortNameFromModel(defaultModel),
    defaultPreset ? `${defaultPreset.subtitle} · Mặc định` : "Giọng mặc định hệ thống",
    defaultPreset?.lang ?? (isEnglishVoiceEntry(defaultModel, "") ? "en" : "vi")
  );

  for (const group of TTS_VOICE_GROUPS) {
    for (const opt of group.options) {
      if (opt.value === defaultModel) continue;
      const meta = PRESET_DESCRIPTIONS[opt.value];
      pushVoice(
        opt.value,
        meta?.name ?? shortNameFromModel(opt.value),
        meta?.subtitle ?? opt.label,
        meta?.lang ?? (isEnglishVoiceEntry(opt.value, opt.label) ? "en" : "vi")
      );
    }
  }

  for (const v of colabVoices) {
    if (!v?.model || v.model === defaultModel) continue;
    const isEn = isEnglishVoiceEntry(v.model, `${v.id ?? ""} ${v.description ?? ""}`);
    const name = v.id || shortNameFromModel(v.model);
    const desc = v.description && v.description !== v.id
      ? v.description
      : isEn ? "Natural English voice (Kokoro)" : "Giọng tiếng Việt (VieNeu GPU)";
    pushVoice(v.model, name, desc, isEn ? "en" : "vi");
  }

  if (currentModel && currentModel !== defaultModel && !seen.has(currentModel)) {
    const isEn = isEnglishVoiceEntry(currentModel, "");
    pushVoice(currentModel, shortNameFromModel(currentModel), "Giọng tùy chỉnh đang dùng", isEn ? "en" : "vi");
  }

  return items;
}

export default function VoicePickerModal({
  open,
  capabilities = null,
  currentModel = "",
  sttLanguage = "auto",
  onCancel,
  onConfirm
}) {
  const [mode, setMode] = useState(() => loadVoiceMode());
  const [colabVoices, setColabVoices] = useState(() => getCachedColabVoices() ?? []);
  const [filterLang, setFilterLang] = useState("all");
  const [skipNext, setSkipNext] = useState(() => loadSkipVoicePicker());
  const [index, setIndex] = useState(0);
  const [previewState, setPreviewState] = useState("idle"); // idle | loading | playing | error

  const [liveConfig, setLiveConfig] = useState(() => loadGeminiLiveConfig());
  const [liveCatalog, setLiveCatalog] = useState(() => ({
    available: Boolean(capabilities?.geminiLive?.available),
    defaultModel: capabilities?.geminiLive?.defaultModel || "gemini-live-1",
    defaultVoice: capabilities?.geminiLive?.defaultVoice || "Puck",
    maxSessionMinutes: capabilities?.geminiLive?.maxSessionMinutes || 15,
    models: FALLBACK_GEMINI_LIVE_MODELS,
    voices: FALLBACK_GEMINI_LIVE_VOICES
  }));
  const [liveLoading, setLiveLoading] = useState(false);
  const [liveError, setLiveError] = useState("");
  const [customModelMode, setCustomModelMode] = useState(false);

  const previewAbortRef = useRef(null);
  const previewAudioRef = useRef(null);

  const allVoices = useMemo(
    () => buildVoiceCatalog(capabilities, colabVoices, currentModel),
    [capabilities, colabVoices, currentModel]
  );

  const voices = useMemo(
    () => filterLang === "all" ? allVoices : allVoices.filter(v => v.lang === filterLang),
    [allVoices, filterLang]
  );

  const liveModelIds = useMemo(
    () => new Set(liveCatalog.models.map(m => m.id)),
    [liveCatalog.models]
  );

  const selectedLiveModelMeta = useMemo(
    () => liveCatalog.models.find(m => m.id === liveConfig.model) ?? null,
    [liveCatalog.models, liveConfig.model]
  );

  function stopPreview() {
    previewAbortRef.current?.abort();
    previewAbortRef.current = null;
    if (previewAudioRef.current) {
      try {
        previewAudioRef.current.onended = null;
        previewAudioRef.current.onerror = null;
        previewAudioRef.current.pause();
        if (previewAudioRef.current.src?.startsWith("blob:")) {
          URL.revokeObjectURL(previewAudioRef.current.src);
        }
      } catch { /* Ignore preview audio stop errors. */ }
    }
    setPreviewState("idle");
  }

  async function refreshLiveModels(forceRefresh = false, signal) {
    setLiveLoading(true);
    setLiveError("");
    try {
      const data = await fetchGeminiLiveModels({ refresh: forceRefresh, signal });
      if (signal?.aborted) return;
      setLiveCatalog(data);
      setLiveConfig(prev => {
        const nextModel = prev.model || data.defaultModel;
        const nextVoice = prev.voice || data.defaultVoice;
        return normalizeGeminiLiveConfig({ ...prev, model: nextModel, voice: nextVoice });
      });
    } catch (err) {
      if (err?.name !== "AbortError") {
        setLiveError(err?.message || "Không tải được danh sách model Gemini Live.");
      }
    } finally {
      if (!signal?.aborted) setLiveLoading(false);
    }
  }

  async function playPreviewFor(voice) {
    if (!voice) return;
    stopPreview();
    if (capabilities?.ttsAvailable === false) return;

    const ac = new AbortController();
    previewAbortRef.current = ac;
    setPreviewState("loading");
    const sample = voice.lang === "en"
      ? `Hi, I am ${voice.name}. Ready to talk with you.`
      : `Xin chào, mình là ${voice.name}, rất vui được trò chuyện cùng bạn.`;
    try {
      const blob = await synthesizeSpeech(sample, {
        model: voice.value || undefined,
        language: voice.lang,
        signal: ac.signal
      });
      if (ac.signal.aborted) return;
      const url = URL.createObjectURL(blob);
      const audio = previewAudioRef.current ?? new Audio();
      previewAudioRef.current = audio;
      audio.onended = () => {
        URL.revokeObjectURL(url);
        setPreviewState("idle");
      };
      audio.onerror = () => {
        URL.revokeObjectURL(url);
        setPreviewState("error");
      };
      audio.src = url;
      setPreviewState("playing");
      await audio.play();
    } catch (err) {
      if (err?.name !== "AbortError") {
        setPreviewState("error");
      }
    }
  }

  useEffect(() => {
    if (!open) {
      stopPreview();
      return undefined;
    }
    setMode(loadVoiceMode());
    const storedLive = loadGeminiLiveConfig();
    setLiveConfig(storedLive);
    setCustomModelMode(false);
    setFilterLang("all");
    setSkipNext(loadSkipVoicePicker());
    const found = allVoices.findIndex(v => v.value === (currentModel || ""));
    setIndex(found >= 0 ? found : 0);

    const ac = new AbortController();
    refreshLiveModels(false, ac.signal);

    if (getCachedColabVoices() === null && capabilities?.ttsAvailable !== false) {
      fetchTtsVoices(ac.signal).then(list => {
        if (list.length > 0) {
          setCachedColabVoices(list);
          setColabVoices(list);
        }
      }).catch(() => {});
    }
    return () => {
      ac.abort();
      stopPreview();
    };
  }, [open]);

  const safeIndex = Math.max(0, Math.min(Math.max(0, voices.length - 1), index));
  const activeVoice = voices[safeIndex] ?? allVoices[0];

  function selectOffset(delta) {
    if (voices.length === 0) return;
    const nextIdx = (safeIndex + delta + voices.length) % voices.length;
    setIndex(nextIdx);
    playPreviewFor(voices[nextIdx]);
  }

  useEffect(() => {
    if (!open) return undefined;
    const onKeyDown = event => {
      if (event.key === "Escape") {
        event.preventDefault();
        stopPreview();
        onCancel?.();
      } else if (mode === "standard" && event.key === "ArrowLeft") {
        event.preventDefault();
        selectOffset(-1);
      } else if (mode === "standard" && event.key === "ArrowRight") {
        event.preventDefault();
        selectOffset(1);
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [open, mode, safeIndex, voices]);

  if (!open || !activeVoice) return null;

  const isEn = sttLanguage === "en";
  const maxDots = 9;
  let dotStart = 0;
  let dotEnd = voices.length;
  if (voices.length > maxDots) {
    dotStart = Math.max(0, Math.min(voices.length - maxDots, safeIndex - Math.floor(maxDots / 2)));
    dotEnd = dotStart + maxDots;
  }
  const visibleDots = voices.slice(dotStart, dotEnd);
  const filterOptions = isEn
    ? [{ value: "all", label: "All" }, { value: "vi", label: "Vietnamese" }, { value: "en", label: "English" }]
    : [{ value: "all", label: "Tất cả" }, { value: "vi", label: "Tiếng Việt" }, { value: "en", label: "Tiếng Anh" }];

  const liveAvailable = Boolean(liveCatalog.available || capabilities?.geminiLive?.available);

  function updateLive(patch) {
    setLiveConfig(prev => ({ ...prev, ...patch }));
  }

  function handleConfirm() {
    stopPreview();
    saveSkipVoicePicker(skipNext);
    if (mode === "gemini-live") {
      const normalized = normalizeGeminiLiveConfig(liveConfig);
      saveVoiceMode("gemini-live");
      saveGeminiLiveConfig(normalized);
      onConfirm?.(currentModel || "", { mode: "gemini-live", geminiLiveConfig: normalized });
      return;
    }
    saveVoiceMode("standard");
    onConfirm?.(activeVoice.value, { mode: "standard" });
  }

  return (
    <div
      className="voice-picker-backdrop"
      role="dialog"
      aria-modal="true"
      aria-labelledby="voice-picker-title"
      onClick={event => {
        if (event.target === event.currentTarget) {
          stopPreview();
          onCancel?.();
        }
      }}
    >
      <div className={`voice-picker-card${mode === "gemini-live" ? " is-live-mode" : ""}`}>
        <button
          type="button"
          className="voice-picker-close"
          aria-label={isEn ? "Close" : "Đóng"}
          onClick={() => {
            stopPreview();
            onCancel?.();
          }}
        >
          ×
        </button>

        <h2 id="voice-picker-title" className="voice-picker-title">
          {mode === "gemini-live"
            ? (isEn ? "Google Gemini Live" : "Trò chuyện Gemini Live")
            : (isEn ? "Choose AI Voice" : "Chọn giọng nói AI")}
        </h2>
        <p className="voice-picker-sub">
          {mode === "gemini-live"
            ? (isEn
              ? "Low-latency real-time audio-to-audio via Google Gemini Live API."
              : "Chọn model và tùy chọn trước khi vào cuộc trò chuyện thời gian thực.")
            : (isEn
              ? "Pick a voice before talking · Tap ⚙ anytime to switch."
              : "Chọn giọng trước khi bắt đầu · Đổi lại bất cứ lúc nào.")}
        </p>

        <div className="voice-picker-modes" role="tablist" aria-label={isEn ? "Voice conversation mode" : "Chế độ trò chuyện"}>
          <button
            type="button"
            role="tab"
            aria-selected={mode === "standard"}
            className={`voice-picker-mode-btn${mode === "standard" ? " active" : ""}`}
            onClick={() => setMode("standard")}
          >
            {isEn ? "Standard (STT + TTS)" : "Tiêu chuẩn"}
          </button>
          <button
            type="button"
            role="tab"
            aria-selected={mode === "gemini-live"}
            className={`voice-picker-mode-btn${mode === "gemini-live" ? " active is-live" : ""}`}
            onClick={() => {
              stopPreview();
              setMode("gemini-live");
            }}
          >
            <span className="voice-picker-live-dot" aria-hidden="true" />
            Gemini Live
          </button>
        </div>

        {mode === "standard" ? (
          <>
            <div className="voice-picker-filters" role="group" aria-label={isEn ? "Filter voices by language" : "Lọc giọng theo ngôn ngữ"}>
              {filterOptions.map(opt => (
                <button
                  key={opt.value}
                  type="button"
                  className={`voice-picker-filter-btn${filterLang === opt.value ? " active" : ""}`}
                  aria-pressed={filterLang === opt.value}
                  onClick={() => {
                    setFilterLang(opt.value);
                    setIndex(0);
                  }}
                >
                  {opt.label}
                </button>
              ))}
            </div>

            <div className="voice-picker-stage">
              <button
                type="button"
                className="voice-picker-nav"
                aria-label={isEn ? "Previous voice" : "Giọng trước"}
                disabled={voices.length <= 1}
                onClick={() => selectOffset(-1)}
              >
                ‹
              </button>

              <button
                type="button"
                className={`voice-picker-orb${previewState === "playing" ? " is-playing" : previewState === "loading" ? " is-loading" : ""}`}
                aria-label={isEn ? `Preview ${activeVoice.name}` : `Nghe thử giọng ${activeVoice.name}`}
                title={isEn ? "Tap to preview voice" : "Chạm để nghe thử giọng"}
                onClick={() => playPreviewFor(activeVoice)}
              >
                <span className="voice-picker-orb-glow" aria-hidden="true" />
                <span className="voice-picker-orb-core" aria-hidden="true" />
              </button>

              <button
                type="button"
                className="voice-picker-nav"
                aria-label={isEn ? "Next voice" : "Giọng tiếp theo"}
                disabled={voices.length <= 1}
                onClick={() => selectOffset(1)}
              >
                ›
              </button>
            </div>

            <div className="voice-picker-meta">
              <strong className="voice-picker-name">{activeVoice.name}</strong>
              <span className="voice-picker-desc">
                {previewState === "loading"
                  ? (isEn ? "Generating voice preview…" : "Đang tải giọng mẫu…")
                  : previewState === "playing"
                    ? (isEn ? "Playing preview…" : "Đang phát giọng mẫu…")
                    : previewState === "error"
                      ? (isEn ? "Preview unavailable · ready to try" : "Chưa nghe thử được · vẫn dùng bình thường")
                      : activeVoice.subtitle}
              </span>
            </div>

            <div className="voice-picker-dots" role="tablist" aria-label={isEn ? "Available voices" : "Danh sách giọng"}>
              {visibleDots.map((v, offset) => {
                const actualIndex = dotStart + offset;
                return (
                  <button
                    key={v.value || "__default__"}
                    type="button"
                    role="tab"
                    aria-selected={actualIndex === safeIndex}
                    aria-label={v.name}
                    className={`voice-picker-dot${actualIndex === safeIndex ? " active" : ""}`}
                    onClick={() => {
                      setIndex(actualIndex);
                      playPreviewFor(v);
                    }}
                  />
                );
              })}
              {voices.length > maxDots && (
                <span className="voice-picker-count">{safeIndex + 1}/{voices.length}</span>
              )}
            </div>
          </>
        ) : (
          <div className="gemini-live-form">
            {!liveAvailable && (
              <div className="gemini-live-banner warn" role="alert">
                {isEn
                  ? <>Server has not configured <code>AICHAT_GEMINI_API_KEY</code> yet. Add it to backend environment to enable Gemini Live.</>
                  : <>Server chưa cấu hình <code>AICHAT_GEMINI_API_KEY</code>. Hãy thêm biến môi trường này ở backend để bật Gemini Live.</>}
              </div>
            )}
            {liveError && <div className="gemini-live-banner err" role="alert">{liveError}</div>}

            <div className="gemini-live-field">
              <div className="gemini-live-label-row">
                <label htmlFor="gl-model">{isEn ? "Google Live Model" : "Model Google Live"}</label>
                <button
                  type="button"
                  className="gemini-live-refresh"
                  disabled={liveLoading}
                  onClick={() => refreshLiveModels(true)}
                >
                  {liveLoading ? "…" : (isEn ? "↻ Refresh" : "↻ Làm mới")}
                </button>
              </div>
              <select
                id="gl-model"
                value={customModelMode || !liveModelIds.has(liveConfig.model) ? "__custom__" : liveConfig.model}
                onChange={event => {
                  const val = event.target.value;
                  if (val === "__custom__") {
                    setCustomModelMode(true);
                  } else {
                    setCustomModelMode(false);
                    updateLive({ model: val });
                  }
                }}
              >
                {liveCatalog.models.map(m => (
                  <option key={m.id} value={m.id}>
                    {m.displayName}{m.displayName !== m.id ? ` (${m.id})` : ""}
                  </option>
                ))}
                <option value="__custom__">{isEn ? "Custom model ID…" : "Tự nhập mã model…"}</option>
              </select>
              {(customModelMode || !liveModelIds.has(liveConfig.model)) && (
                <input
                  type="text"
                  value={liveConfig.model}
                  maxLength={120}
                  placeholder="VD: gemini-live-1 hoặc gemini-4-live"
                  onChange={event => updateLive({ model: event.target.value })}
                />
              )}
              {selectedLiveModelMeta?.description && !customModelMode && (
                <small className="gemini-live-hint">{selectedLiveModelMeta.description}</small>
              )}
            </div>

            <div className="gemini-live-row">
              <div className="gemini-live-field">
                <label htmlFor="gl-voice">{isEn ? "Voice" : "Giọng nói"}</label>
                <select
                  id="gl-voice"
                  value={liveConfig.voice}
                  onChange={event => updateLive({ voice: event.target.value })}
                >
                  {liveCatalog.voices.map(v => (
                    <option key={v.name} value={v.name}>
                      {v.label}{v.description ? ` — ${v.description}` : ""}
                    </option>
                  ))}
                </select>
              </div>
              <div className="gemini-live-field">
                <label htmlFor="gl-lang">{isEn ? "Language" : "Ngôn ngữ ưu tiên"}</label>
                <select
                  id="gl-lang"
                  value={liveConfig.language}
                  onChange={event => updateLive({ language: event.target.value })}
                >
                  <option value="auto">{isEn ? "Auto (VI/EN)" : "Tự động (VI/EN)"}</option>
                  <option value="vi">{isEn ? "Vietnamese" : "Tiếng Việt"}</option>
                  <option value="en">{isEn ? "English" : "Tiếng Anh"}</option>
                </select>
              </div>
            </div>

            <div className="gemini-live-row">
              <div className="gemini-live-field">
                <div className="gemini-live-label-row">
                  <label htmlFor="gl-temp">Temperature</label>
                  <span className="gemini-live-val">{Number(liveConfig.temperature).toFixed(2)}</span>
                </div>
                <input
                  id="gl-temp"
                  type="range"
                  min="0"
                  max="1.5"
                  step="0.05"
                  value={liveConfig.temperature}
                  onChange={event => updateLive({ temperature: Number(event.target.value) })}
                />
              </div>
              <div className="gemini-live-field">
                <label htmlFor="gl-vad">{isEn ? "VAD Sensitivity" : "Độ nhạy VAD"}</label>
                <select
                  id="gl-vad"
                  value={liveConfig.vadSensitivity}
                  onChange={event => updateLive({ vadSensitivity: event.target.value })}
                >
                  {GEMINI_LIVE_VAD_LEVELS.map(opt => (
                    <option key={opt.value} value={opt.value}>{opt.label}</option>
                  ))}
                </select>
              </div>
            </div>

            <div className="gemini-live-checks">
              <label>
                <input
                  type="checkbox"
                  checked={liveConfig.inputTranscription}
                  onChange={event => updateLive({ inputTranscription: event.target.checked })}
                />
                <span>{isEn ? "My transcript" : "Phụ đề giọng bạn"}</span>
              </label>
              <label>
                <input
                  type="checkbox"
                  checked={liveConfig.outputTranscription}
                  onChange={event => updateLive({ outputTranscription: event.target.checked })}
                />
                <span>{isEn ? "AI transcript" : "Phụ đề AI"}</span>
              </label>
              <label>
                <input
                  type="checkbox"
                  checked={liveConfig.useShopPrompt}
                  onChange={event => updateLive({ useShopPrompt: event.target.checked })}
                />
                <span>{isEn ? "Use current shop/chat prompt" : "Dùng ngữ cảnh shop/chat hiện tại"}</span>
              </label>
            </div>

            <div className="gemini-live-field">
              <label htmlFor="gl-sys">{isEn ? "Extra instruction (optional)" : "Hướng dẫn bổ sung (tùy chọn)"}</label>
              <textarea
                id="gl-sys"
                rows={2}
                maxLength={2000}
                value={liveConfig.systemInstruction}
                placeholder={isEn
                  ? "e.g., Speak warmly like a friendly tutor, keep replies under 2 sentences."
                  : "VD: Trả lời ngắn gọn, thân thiện như gia sư tiếng Anh…"}
                onChange={event => updateLive({ systemInstruction: event.target.value })}
              />
            </div>

            <p className="gemini-live-hint center">
              {isEn
                ? `Max session duration: ${liveCatalog.maxSessionMinutes} min · Full-duplex 16kHz/24kHz PCM`
                : `Tối đa ${liveCatalog.maxSessionMinutes} phút/phiên · Âm thanh hai chiều 16kHz/24kHz PCM`}
            </p>
          </div>
        )}

        <label className="voice-picker-remember">
          <input
            type="checkbox"
            checked={skipNext}
            onChange={event => {
              const checked = event.target.checked;
              setSkipNext(checked);
              saveSkipVoicePicker(checked);
            }}
          />
          <span>{isEn ? "Don't ask again next time" : "Không hỏi lại lần sau"}</span>
        </label>

        <button
          type="button"
          className={`voice-picker-cta${mode === "gemini-live" ? " is-live" : ""}`}
          disabled={mode === "gemini-live" && (!liveAvailable || !liveConfig.model.trim())}
          onClick={handleConfirm}
        >
          {mode === "gemini-live"
            ? (isEn ? `Start Gemini Live (${liveConfig.voice})` : `Bắt đầu Gemini Live · ${liveConfig.voice}`)
            : (isEn ? `Use ${activeVoice.name}` : `Dùng giọng ${activeVoice.name}`)}
        </button>
      </div>
    </div>
  );
}
