import { FULL_DUPLEX_MIC_CONSTRAINTS } from "./voice-vad.js";

const VOICE_MODE_STORAGE_KEY = "aichat.voiceMode";
const GEMINI_LIVE_CONFIG_STORAGE_KEY = "aichat.geminiLiveConfig";
const TARGET_INPUT_RATE = 16000;
const OUTPUT_SAMPLE_RATE = 24000;

export const GEMINI_LIVE_VAD_LEVELS = [
  { value: "low", label: "Thấp (ít nhạy ồn)" },
  { value: "medium", label: "Vừa (mặc định)" },
  { value: "high", label: "Cao (nhạy giọng nhỏ)" }
];

export const FALLBACK_GEMINI_LIVE_MODELS = [
  {
    id: "gemini-live-1",
    displayName: "Gemini Live 1",
    description: "Khuyên dùng · Hội thoại giọng nói thời gian thực, hỗ trợ 70+ ngôn ngữ (gồm VI/EN)",
    isPreset: true
  },
  {
    id: "gemini-4-live",
    displayName: "Gemini 4 Live",
    description: "Model audio thời gian thực hợp nhất mới nhất, phản hồi nhanh & thông minh",
    isPreset: true
  },
  {
    id: "gemini-2.5-flash-native-audio-preview-12-2025",
    displayName: "Gemini 2.5 Flash Native Audio",
    description: "Native audio độ trễ thấp, phù hợp giọng nói tự nhiên",
    isPreset: true
  }
];

export const FALLBACK_GEMINI_LIVE_VOICES = [
  { name: "Puck", label: "Puck", description: "Tự nhiên, năng động (mặc định)" },
  { name: "Aoede", label: "Aoede", description: "Nữ, nhẹ nhàng, dễ nghe" },
  { name: "Kore", label: "Kore", description: "Nữ, rõ ràng, chuyên nghiệp" },
  { name: "Charon", label: "Charon", description: "Nam, trầm ấm, điềm tĩnh" },
  { name: "Fenrir", label: "Fenrir", description: "Nam, khỏe khoắn, dứt khoát" },
  { name: "Fola", label: "Fola", description: "Cân bằng, tự nhiên (Gemini Live)" },
  { name: "Orus", label: "Orus", description: "Nam, ấm, chững chạc" },
  { name: "Zephyr", label: "Zephyr", description: "Tươi sáng, thân thiện" }
];

export const DEFAULT_GEMINI_LIVE_CONFIG = Object.freeze({
  model: "gemini-live-1",
  voice: "Puck",
  language: "auto",
  temperature: 0.7,
  vadSensitivity: "medium",
  inputTranscription: true,
  outputTranscription: true,
  useShopPrompt: true,
  systemInstruction: ""
});

export function normalizeGeminiLiveConfig(raw) {
  const src = raw && typeof raw === "object" ? raw : {};
  const modelRaw = typeof src.model === "string" ? src.model.trim().replace(/^models\//i, "") : "";
  const model = /^[a-zA-Z0-9][a-zA-Z0-9._-]{0,119}$/.test(modelRaw) ? modelRaw : DEFAULT_GEMINI_LIVE_CONFIG.model;
  const voiceRaw = typeof src.voice === "string" ? src.voice.trim() : "";
  const voice = /^[a-zA-Z][a-zA-Z0-9_-]{0,63}$/.test(voiceRaw) ? voiceRaw : DEFAULT_GEMINI_LIVE_CONFIG.voice;
  const language = src.language === "vi" || src.language === "en" ? src.language : "auto";
  const tempNum = Number(src.temperature);
  const temperature = Number.isFinite(tempNum)
    ? Math.round(Math.max(0, Math.min(2, tempNum)) * 100) / 100
    : DEFAULT_GEMINI_LIVE_CONFIG.temperature;
  const vadSensitivity = src.vadSensitivity === "low" || src.vadSensitivity === "high" ? src.vadSensitivity : "medium";
  const inputTranscription = src.inputTranscription !== false;
  const outputTranscription = src.outputTranscription !== false;
  const useShopPrompt = typeof src.useShopPrompt === "boolean" ? src.useShopPrompt : DEFAULT_GEMINI_LIVE_CONFIG.useShopPrompt;
  const systemInstruction = typeof src.systemInstruction === "string" ? src.systemInstruction.slice(0, 2000) : "";

  return {
    model,
    voice,
    language,
    temperature,
    vadSensitivity,
    inputTranscription,
    outputTranscription,
    useShopPrompt,
    systemInstruction
  };
}

export function loadVoiceMode() {
  try {
    const val = localStorage.getItem(VOICE_MODE_STORAGE_KEY);
    return val === "gemini-live" ? "gemini-live" : "standard";
  } catch {
    return "standard";
  }
}

export function saveVoiceMode(mode) {
  try {
    localStorage.setItem(VOICE_MODE_STORAGE_KEY, mode === "gemini-live" ? "gemini-live" : "standard");
  } catch { /* Ignore storage errors. */ }
}

export function loadGeminiLiveConfig() {
  try {
    const raw = localStorage.getItem(GEMINI_LIVE_CONFIG_STORAGE_KEY);
    return normalizeGeminiLiveConfig(raw ? JSON.parse(raw) : null);
  } catch {
    return { ...DEFAULT_GEMINI_LIVE_CONFIG };
  }
}

export function saveGeminiLiveConfig(config) {
  try {
    localStorage.setItem(GEMINI_LIVE_CONFIG_STORAGE_KEY, JSON.stringify(normalizeGeminiLiveConfig(config)));
  } catch { /* Ignore storage errors. */ }
}

let cachedLiveCatalog = null;

export async function fetchGeminiLiveModels({ refresh = false, signal } = {}) {
  if (!refresh && cachedLiveCatalog && Date.now() - cachedLiveCatalog.at < 5 * 60 * 1000) {
    return cachedLiveCatalog.data;
  }
  const url = refresh ? "/api/gemini-live/models?refresh=true" : "/api/gemini-live/models";
  const response = await fetch(url, { signal: signal ?? AbortSignal.timeout(12000) });
  if (!response.ok) {
    throw new Error(`Không tải được danh sách model Gemini Live (HTTP ${response.status}).`);
  }
  const data = await response.json();
  const normalized = {
    available: Boolean(data?.available),
    defaultModel: data?.defaultModel || DEFAULT_GEMINI_LIVE_CONFIG.model,
    defaultVoice: data?.defaultVoice || DEFAULT_GEMINI_LIVE_CONFIG.voice,
    maxSessionMinutes: Number(data?.maxSessionMinutes) || 15,
    models: Array.isArray(data?.models) && data.models.length > 0 ? data.models : FALLBACK_GEMINI_LIVE_MODELS,
    voices: Array.isArray(data?.voices) && data.voices.length > 0 ? data.voices : FALLBACK_GEMINI_LIVE_VOICES
  };
  cachedLiveCatalog = { at: Date.now(), data: normalized };
  return normalized;
}

function buildLiveWebSocketUrl() {
  const proto = window.location.protocol === "https:" ? "wss:" : "ws:";
  return `${proto}//${window.location.host}/api/gemini-live/ws`;
}

function downsampleToInt16(input, inputRate, targetRate = TARGET_INPUT_RATE) {
  const ratio = inputRate / targetRate;
  const outLength = Math.floor(input.length / ratio);
  const out = new Int16Array(Math.max(0, outLength));
  let rmsSum = 0;
  for (let i = 0; i < out.length; i += 1) {
    const pos = i * ratio;
    const idx = Math.floor(pos);
    const frac = pos - idx;
    const s0 = input[idx] || 0;
    const s1 = idx + 1 < input.length ? input[idx + 1] : s0;
    const sample = Math.max(-1, Math.min(1, s0 + (s1 - s0) * frac));
    out[i] = sample < 0 ? Math.round(sample * 0x8000) : Math.round(sample * 0x7fff);
    rmsSum += sample * sample;
  }
  return { pcm: out, rms: out.length > 0 ? Math.sqrt(rmsSum / out.length) : 0 };
}

function pcm16BytesToFloat32(arrayBuffer) {
  const view = new DataView(arrayBuffer);
  const count = Math.floor(arrayBuffer.byteLength / 2);
  const out = new Float32Array(count);
  for (let i = 0; i < count; i += 1) {
    out[i] = view.getInt16(i * 2, true) / 0x8000;
  }
  return out;
}

/**
 * Starts a full-duplex real-time audio session backed by /api/gemini-live/ws.
 */
export async function createGeminiLiveSession(config, callbacks = {}) {
  const normalized = normalizeGeminiLiveConfig(config);
  const {
    channel = "web",
    siteKey = "",
    audioContext: suppliedCtx = null,
    isMuted: getInitialMuted = () => false,
    onReady,
    onPhase,
    onLevel,
    onStatus,
    onTranscript,
    onTurnComplete,
    onInterrupted,
    onError,
    onClose
  } = callbacks;

  let disposed = false;
  let muted = Boolean(getInitialMuted());
  let ready = false;
  let activeSources = new Set();
  let nextPlayTime = 0;
  let userTurnText = "";
  let userInterimText = "";
  let assistantTurnText = "";
  let workletNode = null;
  let scriptNode = null;
  let micSource = null;
  let mediaStream = null;

  const AudioCtx = window.AudioContext || window.webkitAudioContext;
  if (!AudioCtx) throw new Error("Trình duyệt không hỗ trợ Web Audio API.");
  const audioCtx = suppliedCtx ?? new AudioCtx();
  const ownsCtx = !suppliedCtx;
  if (audioCtx.state === "suspended") {
    audioCtx.resume().catch(() => {});
  }

  function clearPlaybackQueue() {
    for (const node of activeSources) {
      try {
        node.onended = null;
        node.stop();
        node.disconnect();
      } catch { /* Ignore already-stopped nodes. */ }
    }
    activeSources.clear();
    nextPlayTime = 0;
  }

  function schedulePcm24k(arrayBuffer) {
    if (disposed || arrayBuffer.byteLength < 2) return;
    const samples = pcm16BytesToFloat32(arrayBuffer);
    if (samples.length === 0) return;

    if (audioCtx.state === "suspended") {
      audioCtx.resume().catch(() => {});
    }
    const audioBuffer = audioCtx.createBuffer(1, samples.length, OUTPUT_SAMPLE_RATE);
    audioBuffer.copyToChannel(samples, 0);

    const src = audioCtx.createBufferSource();
    src.buffer = audioBuffer;
    src.connect(audioCtx.destination);

    const now = audioCtx.currentTime;
    const startAt = Math.max(now + 0.02, nextPlayTime);
    nextPlayTime = startAt + audioBuffer.duration;
    activeSources.add(src);
    onPhase?.("speaking");

    src.onended = () => {
      activeSources.delete(src);
      if (!disposed && activeSources.size === 0) {
        onPhase?.("listening");
      }
    };
    src.start(startAt);
  }

  function flushTurnIfAny() {
    const finalUser = (userTurnText || userInterimText).trim();
    const finalAssistant = assistantTurnText.trim();
    if (finalUser || finalAssistant) {
      onTurnComplete?.({ user: finalUser, assistant: finalAssistant });
    }
    userTurnText = "";
    userInterimText = "";
    assistantTurnText = "";
  }

  onPhase?.("connecting");
  onStatus?.(`Đang kết nối Gemini Live (${normalized.model})…`);

  mediaStream = await navigator.mediaDevices.getUserMedia(FULL_DUPLEX_MIC_CONSTRAINTS);
  const ws = new WebSocket(buildLiveWebSocketUrl());
  ws.binaryType = "arraybuffer";

  function sendJson(payload) {
    if (ws.readyState === WebSocket.OPEN) {
      ws.send(JSON.stringify(payload));
    }
  }

  function sendPcmBuffer(arrayBuffer, rms) {
    if (disposed || !ready || muted) return;
    const scaled = Math.max(0, Math.min(1, rms * 5.2));
    onLevel?.(scaled);
    if (ws.readyState === WebSocket.OPEN && ws.bufferedAmount < 512 * 1024) {
      ws.send(arrayBuffer);
    }
  }

  async function startMicCapture() {
    micSource = audioCtx.createMediaStreamSource(mediaStream);
    if (audioCtx.audioWorklet) {
      try {
        await audioCtx.audioWorklet.addModule("/gemini-pcm-worklet.js");
        if (disposed) return;
        workletNode = new AudioWorkletNode(audioCtx, "gemini-pcm-processor");
        workletNode.port.onmessage = event => {
          const { pcm, rms } = event.data ?? {};
          if (pcm) sendPcmBuffer(pcm, rms || 0);
        };
        micSource.connect(workletNode);
        return;
      } catch {
        /* Fallback to ScriptProcessorNode below. */
      }
    }

    scriptNode = audioCtx.createScriptProcessor(2048, 1, 1);
    scriptNode.onaudioprocess = event => {
      if (disposed || !ready || muted) return;
      const input = event.inputBuffer.getChannelData(0);
      const { pcm, rms } = downsampleToInt16(input, audioCtx.sampleRate, TARGET_INPUT_RATE);
      if (pcm.length > 0) sendPcmBuffer(pcm.buffer, rms);
    };
    const silentGain = audioCtx.createGain();
    silentGain.gain.value = 0;
    micSource.connect(scriptNode);
    scriptNode.connect(silentGain);
    silentGain.connect(audioCtx.destination);
  }

  function cleanup() {
    if (disposed) return;
    disposed = true;
    ready = false;
    clearPlaybackQueue();
    try {
      if (workletNode) {
        workletNode.port.onmessage = null;
        workletNode.disconnect();
        workletNode = null;
      }
    } catch { /* Ignore */ }
    try {
      if (scriptNode) {
        scriptNode.onaudioprocess = null;
        scriptNode.disconnect();
        scriptNode = null;
      }
    } catch { /* Ignore */ }
    try {
      micSource?.disconnect();
      micSource = null;
    } catch { /* Ignore */ }
    try {
      mediaStream?.getTracks().forEach(track => track.stop());
      mediaStream = null;
    } catch { /* Ignore */ }
    try {
      if (ws.readyState === WebSocket.OPEN) {
        ws.send(JSON.stringify({ type: "stop" }));
        ws.close(1000, "Client closed");
      } else if (ws.readyState === WebSocket.CONNECTING) {
        ws.close();
      }
    } catch { /* Ignore */ }
    if (ownsCtx && audioCtx.state !== "closed") {
      audioCtx.close().catch(() => {});
    }
    onLevel?.(0);
  }

  ws.onopen = () => {
    if (disposed) return;
    sendJson({
      type: "start",
      model: normalized.model,
      voice: normalized.voice,
      language: normalized.language,
      temperature: normalized.temperature,
      vadSensitivity: normalized.vadSensitivity,
      inputTranscription: normalized.inputTranscription,
      outputTranscription: normalized.outputTranscription,
      useShopPrompt: normalized.useShopPrompt,
      systemInstruction: normalized.systemInstruction,
      channel,
      siteKey
    });
  };

  ws.onmessage = async event => {
    if (disposed) return;
    if (event.data instanceof ArrayBuffer) {
      schedulePcm24k(event.data);
      return;
    }

    let msg;
    try {
      msg = JSON.parse(String(event.data));
    } catch {
      return;
    }

    switch (msg?.type) {
      case "ready":
        ready = true;
        await startMicCapture();
        if (disposed) return;
        onPhase?.("listening");
        onStatus?.(`Gemini Live sẵn sàng · ${msg.model || normalized.model}`);
        onReady?.(msg);
        break;
      case "input_transcript_interim":
        userInterimText = msg.text || "";
        onTranscript?.({ user: (userTurnText + userInterimText).trim(), assistant: assistantTurnText.trim() });
        break;
      case "input_transcript":
        userInterimText = "";
        userTurnText += msg.text || "";
        onTranscript?.({ user: userTurnText.trim(), assistant: assistantTurnText.trim() });
        break;
      case "output_transcript":
        assistantTurnText += msg.text || "";
        onTranscript?.({ user: (userTurnText || userInterimText).trim(), assistant: assistantTurnText.trim() });
        break;
      case "interrupted":
        clearPlaybackQueue();
        onPhase?.("listening");
        onStatus?.("Đã ngắt lời — đang lắng nghe…");
        onInterrupted?.();
        break;
      case "turn_complete":
        flushTurnIfAny();
        if (activeSources.size === 0) {
          onPhase?.("listening");
        }
        onStatus?.("Đang lắng nghe… Nói để trò chuyện");
        break;
      case "go_away":
        onStatus?.("Phiên Gemini Live sắp hết thời gian — hãy kết nối lại khi cần.");
        break;
      case "error":
        onError?.(msg.error || "Lỗi kết nối Google Gemini Live.");
        break;
    }
  };

  ws.onerror = () => {
    if (!disposed) {
      onError?.("Không kết nối được tới máy chủ Gemini Live WebSocket.");
    }
  };

  ws.onclose = event => {
    const wasDisposed = disposed;
    flushTurnIfAny();
    cleanup();
    if (!wasDisposed) {
      onClose?.(event);
    }
  };

  return {
    setMuted(next) {
      muted = Boolean(next);
      if (muted) {
        onLevel?.(0);
        sendJson({ type: "audio_stream_end" });
      }
    },
    interrupt() {
      clearPlaybackQueue();
      onPhase?.("listening");
      onStatus?.("Đang lắng nghe… Nói để trò chuyện");
    },
    sendText(text) {
      const clean = String(text ?? "").trim();
      if (!clean || !ready) return;
      userTurnText = clean;
      sendJson({ type: "text", text: clean });
      onTranscript?.({ user: clean, assistant: assistantTurnText.trim() });
    },
    dispose() {
      cleanup();
    }
  };
}
