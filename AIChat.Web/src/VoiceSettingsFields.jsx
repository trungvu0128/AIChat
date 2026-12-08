import { useEffect, useRef, useState } from "react";
import { cloneTtsVoice, fetchTtsVoices, synthesizeSpeech } from "./chat-api";

export const TTS_VOICE_GROUPS = [
  {
    label: "Edge TTS (Free, không cần key)",
    options: [
      { value: "edge-tts/vi-VN-NamMinhNeural", label: "Nam Minh — Nam (Tiếng Việt)" },
      { value: "edge-tts/vi-VN-HoaiMyNeural", label: "Hoài My — Nữ (Tiếng Việt)" },
      { value: "edge-tts/en-US-AriaNeural", label: "Aria — Nữ (Tiếng Anh)" }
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
let cachedClientColabVoices = null;

export function getCachedColabVoices() {
  return cachedClientColabVoices;
}

export function setCachedColabVoices(list) {
  if (Array.isArray(list)) cachedClientColabVoices = list;
}

export default function VoiceSettingsFields({
  capabilities,
  sttLanguage = "auto",
  ttsModel = "",
  onChangeSttLanguage,
  onChangeTtsModel,
  disabled = false,
  idPrefix = "voice"
}) {
  const sttAvailable = Boolean(capabilities?.sttAvailable);
  const ttsAvailable = Boolean(capabilities?.ttsAvailable);

  const [ttsBusy, setTtsBusy] = useState(false);
  const [ttsError, setTtsError] = useState("");
  const [colabVoices, setColabVoices] = useState(() => cachedClientColabVoices ?? []);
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
      if (list.length > 0 || forceRefresh) {
        cachedClientColabVoices = list;
        setColabVoices(list);
      }
    } catch { /* Ignore when Modal is offline. */ }
    finally {
      setVoicesBusy(false);
    }
  }

  useEffect(() => {
    if (!ttsAvailable || cachedClientColabVoices !== null) return undefined;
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

  const sttId = `${idPrefix}-stt-language`;
  const ttsId = `${idPrefix}-tts-model`;

  return <>
    <label htmlFor={sttId}>Ngôn ngữ nhận diện giọng nói (STT)</label>
    <select id={sttId} value={sttLanguage}
      disabled={disabled || !sttAvailable}
      onChange={event => onChangeSttLanguage(event.target.value)}>
      <option value="auto">Tự động phát hiện VI/EN (auto)</option>
      <option value="vi">Tiếng Việt (vi)</option>
      <option value="en">Tiếng Anh (en)</option>
    </select>

    <label htmlFor={ttsId}>Giọng đọc AI (TTS)</label>
    <select
      id={ttsId}
      value={
        !ttsModel
          ? ""
          : allPresetValues.has(ttsModel)
            ? ttsModel
            : "__custom__"
      }
      disabled={disabled || !ttsAvailable}
      onChange={event => {
        const val = event.target.value;
        setTtsError("");
        onChangeTtsModel(val === "__custom__" ? (allPresetValues.has(ttsModel) || !ttsModel ? "el/eleven_flash_v2_5/" : ttsModel) : val);
      }}
    >
      <option value="">Mặc định hệ thống ({capabilities?.ttsModel ?? "edge-tts/vi-VN-NamMinhNeural"})</option>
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
    {ttsModel && !allPresetValues.has(ttsModel) && (
      <input
        type="text"
        value={ttsModel}
        maxLength={120}
        disabled={disabled || !ttsAvailable}
        placeholder="VD: tts-vi hoặc el/eleven_flash_v2_5/voice_id"
        onChange={event => onChangeTtsModel(event.target.value)}
      />
    )}
    <div className="panel-actions">
      <button
        type="button"
        className="chip"
        disabled={disabled || !ttsAvailable || ttsBusy}
        onClick={async () => {
          setTtsError("");
          setTtsBusy(true);
          try {
            const sample = sttLanguage === "en"
              ? "Hello, I am ready to help you."
              : "Xin chào, em là trợ lý AI của shop, rất vui được hỗ trợ anh chị ạ.";
            const blob = await synthesizeSpeech(sample, {
              model: ttsModel || undefined,
              language: sttLanguage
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
        disabled={disabled || !ttsAvailable || voicesBusy}
        onClick={() => refreshColabVoices(undefined, true)}
      >
        {voicesBusy ? "Đang tải giọng…" : "Làm mới giọng VieNeu"}
      </button>
      <button
        type="button"
        className="chip"
        disabled={disabled || !ttsAvailable}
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
          disabled={disabled || cloneBusy}
          placeholder="Tên giọng (VD: Giong Shop)"
          onChange={e => setCloneName(e.target.value)}
        />
        <input
          type="file"
          accept=".mp3,.wav,.m4a,.webm,.ogg,audio/*"
          disabled={disabled || cloneBusy}
          onChange={e => setCloneFile(e.target.files?.[0] ?? null)}
        />
        <input
          type="text"
          value={cloneRefText}
          maxLength={300}
          disabled={disabled || cloneBusy}
          placeholder="Nội dung đọc trong file mẫu (tùy chọn)"
          onChange={e => setCloneRefText(e.target.value)}
        />
        <button
          type="button"
          className="chip primary"
          disabled={disabled || cloneBusy || !cloneName.trim() || !cloneFile}
          onClick={async () => {
            setTtsError("");
            setCloneNote("");
            setCloneBusy(true);
            try {
              const res = await cloneTtsVoice({ name: cloneName.trim(), file: cloneFile, refText: cloneRefText.trim() });
              await refreshColabVoices(undefined, true);
              if (res?.model) onChangeTtsModel(res.model);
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
      Nếu giọng chính lỗi hoặc hết quota, hệ thống tự fallback về <code>{capabilities?.ttsFallbackModel ?? "edge-tts/vi-VN-NamMinhNeural"}</code>.
    </p>
  </>;
}
