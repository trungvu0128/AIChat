import { inferSpeechLanguage } from "./chat-api.js";

const REMINDERS_STORAGE_KEY = "aichat_reminders_v1";
const ROBOT_WEB_SEARCH_STORAGE_KEY = "aichat.robot.webSearch.v1";
const ROBOT_STT_LANGUAGE_STORAGE_KEY = "aichat.robot.sttLanguage.v1";
const ROBOT_TTS_MODEL_STORAGE_KEY = "aichat.robot.ttsModel.v1";
const VOICE_SKIP_PICKER_STORAGE_KEY = "aichat.voice.skipPicker.v1";

export function loadRobotWebSearch() {
  try {
    return localStorage.getItem(ROBOT_WEB_SEARCH_STORAGE_KEY) === "true";
  } catch {
    return false;
  }
}

export function saveRobotWebSearch(enabled) {
  try {
    localStorage.setItem(ROBOT_WEB_SEARCH_STORAGE_KEY, enabled ? "true" : "false");
  } catch { /* Ignore storage quota errors. */ }
}

export function loadRobotSttLanguage() {
  try {
    const val = localStorage.getItem(ROBOT_STT_LANGUAGE_STORAGE_KEY);
    return val === "vi" || val === "en" ? val : "auto";
  } catch {
    return "auto";
  }
}

export function saveRobotSttLanguage(language) {
  try {
    const val = language === "vi" || language === "en" ? language : "auto";
    localStorage.setItem(ROBOT_STT_LANGUAGE_STORAGE_KEY, val);
  } catch { /* Ignore storage quota errors. */ }
}

export function formatReminderSpeech(label, preferredLanguage = "auto") {
  const cleanLabel = String(label ?? "").trim() || "Reminder";
  const detected = inferSpeechLanguage(cleanLabel, preferredLanguage);
  if (detected === "en") return `Reminder: ${cleanLabel}`;
  if (detected === "vi") return `Đã đến giờ nhắc nhở: ${cleanLabel}`;
  return /[A-Za-z]{2,}/.test(cleanLabel)
    ? `Reminder: ${cleanLabel}`
    : `Đã đến giờ nhắc nhở: ${cleanLabel}`;
}

export function loadRobotTtsModel() {
  try {
    const val = localStorage.getItem(ROBOT_TTS_MODEL_STORAGE_KEY);
    return typeof val === "string" ? val.trim().slice(0, 120) : "";
  } catch {
    return "";
  }
}

export function saveRobotTtsModel(model) {
  try {
    localStorage.setItem(ROBOT_TTS_MODEL_STORAGE_KEY, typeof model === "string" ? model.trim().slice(0, 120) : "");
  } catch { /* Ignore storage quota errors. */ }
}

export function loadSkipVoicePicker() {
  try {
    return localStorage.getItem(VOICE_SKIP_PICKER_STORAGE_KEY) === "true";
  } catch {
    return false;
  }
}

export function saveSkipVoicePicker(skip) {
  try {
    localStorage.setItem(VOICE_SKIP_PICKER_STORAGE_KEY, skip ? "true" : "false");
  } catch { /* Ignore storage quota errors. */ }
}

export const MUSIC_DUCK_RECORDING = 0.10;
export const MUSIC_DUCK_SPEAKING = 0.10;
export const MUSIC_DUCK_LISTENING = 0.25;

export const VOICE_VAD_SILENCE_MS = 1250;
export const VOICE_VAD_MIN_SPEECH_MS = 320;
export const VOICE_CUE_ECHO_GRACE_MS = 320;

export function shouldFinishVoiceTurn(
  nowMs,
  lastVoiceAtMs,
  speechStartAtMs,
  silenceMs = VOICE_VAD_SILENCE_MS,
  minSpeechMs = VOICE_VAD_MIN_SPEECH_MS
) {
  return nowMs - lastVoiceAtMs >= silenceMs && nowMs - speechStartAtMs >= minSpeechMs;
}

const SILENT_WAV_DATA_URI = "data:audio/wav;base64,UklGRigAAABXQVZFZm10IBIAAAABAAEARKwAAIhYAQACABAAAABkYXRhAgAAAAEA";

export function unlockMediaElement(el) {
  if (!el || el.dataset?.musicActive === "1") return;
  try {
    const currentSrc = el.getAttribute?.("src") || "";
    if (currentSrc && !currentSrc.startsWith("data:audio/wav")) return;
    el.src = SILENT_WAV_DATA_URI;
    const p = el.play?.();
    if (p && typeof p.then === "function") {
      p.then(() => {
        if (el.dataset?.musicActive !== "1") {
          el.pause?.();
          el.currentTime = 0;
        }
      }).catch(() => {});
    }
  } catch { /* Ignore autoplay unlock probe errors. */ }
}

export const YOUTUBE_RETRY_COOLDOWN_MS = 2500;

export function buildYouTubeAudioUrl(videoId, { retry = false, now = Date.now() } = {}) {
  const cleanId = typeof videoId === "string" ? videoId.trim() : "";
  if (!cleanId) return "";
  const base = `/api/robot/youtube-audio/${encodeURIComponent(cleanId)}`;
  return retry ? `${base}?retry=${now}` : base;
}

/**
 * Assigns an audio element src only when changed (avoiding redundant el.load() aborts)
 * and starts ducked playback while surfacing browser autoplay blocks cleanly.
 */
export function playAudioElementSrc(el, nextSrc, { duckRatio = 1, baseVolume = 1, autoPlay = true, onAutoplayBlocked } = {}) {
  if (!el || !nextSrc) return false;
  const currentSrc = el.getAttribute?.("src") || "";
  if (currentSrc !== nextSrc) {
    el.src = nextSrc;
  }
  applyMusicDucking(el, duckRatio, baseVolume);
  if (autoPlay) {
    const p = el.play?.();
    if (p && typeof p.catch === "function") {
      p.catch(err => {
        if (err?.name === "NotAllowedError") onAutoplayBlocked?.(err);
      });
    }
  }
  return true;
}

export function resetYouTubeRetryState(retryState, videoId = "") {
  const cleanId = videoId || "";
  if (!retryState) return { videoId: cleanId, attempts: 0, lastRetryAt: 0 };
  if (retryState.videoId !== cleanId) {
    retryState.videoId = cleanId;
    retryState.lastRetryAt = 0;
  }
  retryState.attempts = 0;
  return retryState;
}

/**
 * Guards per-video audio retries so double-clicks or rapid error churn cannot hammer the server.
 */
export function canRetryYouTubeAudio(retryState, videoId, now = Date.now(), cooldownMs = YOUTUBE_RETRY_COOLDOWN_MS) {
  if (!retryState || !videoId) return false;
  if (retryState.videoId === videoId && retryState.lastRetryAt && now - retryState.lastRetryAt < cooldownMs) {
    return false;
  }
  retryState.videoId = videoId;
  retryState.lastRetryAt = now;
  return true;
}

export function computeMusicDuckRatio({
  recording = false,
  micStarting = false,
  transcribing = false,
  aiBusy = false,
  aiSpeaking = false,
  voiceOpen = false,
  voicePhase = "listening",
  voiceMuted = false,
  pttTempUnmute = false
} = {}) {
  if (recording || micStarting || pttTempUnmute) {
    return MUSIC_DUCK_RECORDING;
  }
  if (!voiceOpen || voiceMuted) {
    return 1;
  }
  if (voicePhase === "recording") {
    return MUSIC_DUCK_RECORDING;
  }
  if (transcribing || aiBusy || aiSpeaking || voicePhase === "thinking" || voicePhase === "speaking") {
    return MUSIC_DUCK_SPEAKING;
  }
  return MUSIC_DUCK_LISTENING;
}

let sharedMusicAudioCtx = null;
const musicAudioGraphMap = typeof WeakMap !== "undefined" ? new WeakMap() : null;
const musicDesiredStateMap = typeof WeakMap !== "undefined" ? new WeakMap() : null;
const musicProgrammaticVolMap = typeof WeakMap !== "undefined" ? new WeakMap() : null;

export function unlockMusicAudioContext() {
  if (typeof window === "undefined") return null;
  const AudioCtx = window.AudioContext || window.webkitAudioContext;
  if (!AudioCtx) return null;
  if (!sharedMusicAudioCtx || sharedMusicAudioCtx.state === "closed") {
    try {
      sharedMusicAudioCtx = new AudioCtx();
    } catch {
      return null;
    }
  }
  if (sharedMusicAudioCtx.state === "suspended") {
    sharedMusicAudioCtx.resume().catch(() => {});
  }
  return sharedMusicAudioCtx;
}

function setGainTarget(entry, ratio) {
  try {
    const now = entry.ctx.currentTime;
    if (typeof entry.gain.gain.cancelAndHoldAtTime === "function") {
      entry.gain.gain.cancelAndHoldAtTime(now);
    } else {
      entry.gain.gain.cancelScheduledValues(now);
      entry.gain.gain.setValueAtTime(entry.gain.gain.value, now);
    }
    entry.gain.gain.linearRampToValueAtTime(ratio, now + 0.025);
  } catch {
    entry.gain.gain.value = ratio;
  }
}

export function applyMusicDucking(el, ratioOrDuck, baseVolume = 1) {
  if (!el) return;
  const safeBase = Number.isFinite(baseVolume) ? Math.max(0, Math.min(1, baseVolume)) : 1;
  const rawRatio = typeof ratioOrDuck === "boolean"
    ? (ratioOrDuck ? MUSIC_DUCK_RECORDING : 1)
    : Number(ratioOrDuck);
  const targetRatio = Number.isFinite(rawRatio) ? Math.max(0, Math.min(1, rawRatio)) : 1;
  const targetVolume = Math.max(0, Math.min(1, safeBase * targetRatio));

  musicDesiredStateMap?.set(el, { targetRatio, baseVolume: safeBase });

  const existingEntry = musicAudioGraphMap?.get(el);
  if (existingEntry) {
    if (existingEntry.ctx.state === "suspended") {
      existingEntry.ctx.resume().then(() => {
        const latest = musicDesiredStateMap?.get(el);
        if (latest) setGainTarget(existingEntry, latest.targetRatio);
      }).catch(() => {});
    }
    setGainTarget(existingEntry, targetRatio);
    return;
  }

  // Prefer native HTMLMediaElement.volume so Chromium's WebRTC AEC keeps the music stream as reference.
  const nowMs = Date.now();
  const prevHistory = musicProgrammaticVolMap?.get(el);
  const recentEntries = (prevHistory?.entries ?? []).filter(entry => nowMs - entry.at <= 600).slice(-5);
  recentEntries.push({ vol: targetVolume, at: nowMs });
  musicProgrammaticVolMap?.set(el, { entries: recentEntries, lastAt: nowMs });
  try {
    el.volume = targetVolume;
  } catch { /* Ignore read-only volume on iOS/Safari. */ }

  // Fallback for iOS/iPadOS Safari where HTMLMediaElement.volume is read-only.
  if (targetRatio < 0.99 && safeBase > 0.05 && Math.abs(el.volume - targetVolume) > 0.02) {
    const ctx = unlockMusicAudioContext();
    if (ctx && typeof ctx.createMediaElementSource === "function") {
      try {
        const source = ctx.createMediaElementSource(el);
        const gain = ctx.createGain();
        const latestInit = musicDesiredStateMap?.get(el);
        gain.gain.value = latestInit ? latestInit.targetRatio : targetRatio;
        source.connect(gain);
        gain.connect(ctx.destination);
        const entry = { ctx, gain };
        musicAudioGraphMap?.set(el, entry);
        if (ctx.state === "suspended") {
          ctx.resume().then(() => {
            const latest = musicDesiredStateMap?.get(el);
            if (latest) setGainTarget(entry, latest.targetRatio);
          }).catch(() => {});
        }
      } catch { /* Ignore if Web Audio fallback cannot attach. */ }
    }
  }
}

export function recordUserMusicVolume(el, baseVolumeRef, currentRatio = 1) {
  if (!el || !baseVolumeRef) return;
  const vol = Number(el.volume);
  if (!Number.isFinite(vol)) return;
  const history = musicProgrammaticVolMap?.get(el);
  const nowMs = Date.now();
  if (history?.entries?.some(entry => nowMs - entry.at <= 600 && Math.abs(vol - entry.vol) <= 0.015)) {
    return;
  }
  const clamped = Math.max(0, Math.min(1, vol));
  if (clamped === 0 || currentRatio >= 0.99 || history !== undefined) {
    baseVolumeRef.current = clamped;
  }
}

export function loadSavedReminders() {
  try {
    const raw = localStorage.getItem(REMINDERS_STORAGE_KEY);
    if (!raw) return [];
    const parsed = JSON.parse(raw);
    if (!Array.isArray(parsed)) return [];
    const cutoff = Date.now() - 10 * 60 * 1000;
    return parsed.filter(item =>
      item && typeof item.id === "string" && typeof item.label === "string"
      && Number.isFinite(item.dueAt) && (!item.fired || item.dueAt > cutoff));
  } catch {
    return [];
  }
}

export function saveReminders(items) {
  try {
    localStorage.setItem(REMINDERS_STORAGE_KEY, JSON.stringify(items));
  } catch { /* Ignore storage quota errors. */ }
}

export function formatCountdown(totalSeconds) {
  const sec = Math.max(0, Math.floor(totalSeconds));
  const h = Math.floor(sec / 3600);
  const m = Math.floor((sec % 3600) / 60);
  const s = sec % 60;
  if (h > 0) return `${h}:${String(m).padStart(2, "0")}:${String(s).padStart(2, "0")}`;
  return `${String(m).padStart(2, "0")}:${String(s).padStart(2, "0")}`;
}

export function playChimeBell() {
  try {
    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    if (!AudioCtx) return;
    const ctx = new AudioCtx();
    const notes = [1046.5, 1318.5, 1567.98];
    notes.forEach((freq, idx) => {
      const osc = ctx.createOscillator();
      const gain = ctx.createGain();
      osc.type = "sine";
      osc.frequency.value = freq;
      const start = ctx.currentTime + idx * 0.14;
      gain.gain.setValueAtTime(0.001, start);
      gain.gain.exponentialRampToValueAtTime(0.18, start + 0.03);
      gain.gain.exponentialRampToValueAtTime(0.0001, start + 0.55);
      osc.connect(gain);
      gain.connect(ctx.destination);
      osc.start(start);
      osc.stop(start + 0.58);
    });
    setTimeout(() => ctx.close().catch(() => {}), 1400);
  } catch { /* Ignore audio chime errors. */ }
}

const RECORDING_CUE_NOTES = {
  start: [
    { freq: 523.25, offset: 0, duration: 0.075, gain: 0.11 },
    { freq: 783.99, offset: 0.055, duration: 0.11, gain: 0.12 }
  ],
  end: [
    { freq: 659.25, offset: 0, duration: 0.075, gain: 0.11 },
    { freq: 440.0, offset: 0.055, duration: 0.12, gain: 0.10 }
  ]
};

export function playRecordingCue(kind = "start") {
  try {
    const ctx = unlockMusicAudioContext();
    if (!ctx) return;
    const notes = RECORDING_CUE_NOTES[kind] ?? RECORDING_CUE_NOTES.start;
    const schedule = () => {
      const base = (ctx.currentTime || 0) + 0.005;
      notes.forEach(note => {
        const osc = ctx.createOscillator();
        const gain = ctx.createGain();
        osc.type = "sine";
        osc.frequency.value = note.freq;
        const start = base + note.offset;
        gain.gain.setValueAtTime(0.0001, start);
        gain.gain.exponentialRampToValueAtTime(note.gain, start + 0.012);
        gain.gain.exponentialRampToValueAtTime(0.0001, start + note.duration);
        osc.connect(gain);
        gain.connect(ctx.destination);
        osc.onended = () => {
          try { osc.disconnect(); } catch { /* Ignore disconnect errors. */ }
          try { gain.disconnect(); } catch { /* Ignore disconnect errors. */ }
        };
        osc.start(start);
        osc.stop(start + note.duration + 0.01);
      });
    };
    if (ctx.state === "suspended" && typeof ctx.resume === "function") {
      ctx.resume().then(schedule).catch(() => {});
    } else {
      schedule();
    }
  } catch { /* Ignore recording cue errors. */ }
}

export function parseMusicAction(parameters = {}) {
  const fallbackUrl = parameters.query
    ? `https://www.youtube.com/results?search_query=${encodeURIComponent(parameters.query)}`
    : "https://www.youtube.com";
  const primary = {
    videoId: parameters.videoId || "",
    title: parameters.title || parameters.query || "Nhạc YouTube",
    youtubeUrl: parameters.youtubeUrl || fallbackUrl
  };
  let queue = primary.videoId ? [primary] : [];
  if (typeof parameters.queue === "string" && parameters.queue.trim()) {
    try {
      const parsed = JSON.parse(parameters.queue);
      if (Array.isArray(parsed) && parsed.length > 0) {
        const clean = parsed
          .filter(x => x && x.videoId)
          .map(x => ({
            videoId: x.videoId,
            title: x.title || primary.title,
            youtubeUrl: x.youtubeUrl || `https://www.youtube.com/watch?v=${x.videoId}`
          }));
        if (clean.length > 0) queue = clean;
      }
    } catch { /* Keep primary track only. */ }
  }
  return { track: primary, queue };
}

export function syncMusicMediaSession({
  track = null,
  state = "none",
  hasPrev = false,
  hasNext = false,
  onPlay = null,
  onPause = null,
  onPrev = null,
  onNext = null,
  onStop = null
} = {}) {
  if (typeof navigator === "undefined" || !("mediaSession" in navigator)) return;
  const ms = navigator.mediaSession;
  if (!track) {
    try {
      ms.metadata = null;
      ms.playbackState = "none";
      for (const action of ["play", "pause", "previoustrack", "nexttrack", "stop"]) {
        try { ms.setActionHandler(action, null); } catch { /* Ignore unsupported actions. */ }
      }
    } catch { /* Ignore MediaSession cleanup errors. */ }
    return;
  }

  try {
    if (typeof window !== "undefined" && typeof window.MediaMetadata === "function") {
      const artwork = track.videoId
        ? [{ src: `https://i.ytimg.com/vi/${encodeURIComponent(track.videoId)}/hqdefault.jpg`, sizes: "480x360", type: "image/jpeg" }]
        : [];
      ms.metadata = new window.MediaMetadata({
        title: track.title || "Nhạc YouTube",
        artist: "Nova AI",
        artwork
      });
    }
    ms.playbackState = state === "playing" ? "playing" : state === "paused" ? "paused" : "none";
    const bind = (action, handler) => {
      try { ms.setActionHandler(action, handler ?? null); } catch { /* Ignore unsupported actions. */ }
    };
    bind("play", onPlay);
    bind("pause", onPause);
    bind("previoustrack", hasPrev ? onPrev : null);
    bind("nexttrack", hasNext ? onNext : null);
    bind("stop", onStop);
  } catch { /* Ignore MediaSession errors on restricted browsers. */ }
}

export function isTypingTarget(target) {
  if (!target || !(target instanceof Element)) return false;
  if (target.isContentEditable) return true;
  const tag = target.tagName;
  return tag === "INPUT" || tag === "TEXTAREA" || tag === "SELECT";
}

function encodeWav16k(chunks, totalSamples, inputRate, targetRate) {
  const merged = new Float32Array(totalSamples);
  let offset = 0;
  for (const chunk of chunks) {
    merged.set(chunk, offset);
    offset += chunk.length;
  }

  let pcmSource = merged;
  let outLen = totalSamples;
  if (inputRate !== targetRate && totalSamples > 0) {
    outLen = Math.max(1, Math.round(totalSamples * targetRate / inputRate));
    const resampled = new Float32Array(outLen);
    const ratio = inputRate / targetRate;
    for (let i = 0; i < outLen; i++) {
      const srcIdx = i * ratio;
      const i0 = Math.floor(srcIdx);
      const i1 = Math.min(totalSamples - 1, i0 + 1);
      const frac = srcIdx - i0;
      resampled[i] = merged[i0] + (merged[i1] - merged[i0]) * frac;
    }
    pcmSource = resampled;
  }

  const buffer = new ArrayBuffer(44 + outLen * 2);
  const view = new DataView(buffer);
  const writeStr = (pos, s) => {
    for (let i = 0; i < s.length; i++) view.setUint8(pos + i, s.charCodeAt(i));
  };
  writeStr(0, "RIFF");
  view.setUint32(4, 36 + outLen * 2, true);
  writeStr(8, "WAVE");
  writeStr(12, "fmt ");
  view.setUint32(16, 16, true);
  view.setUint16(20, 1, true);
  view.setUint16(22, 1, true);
  view.setUint32(24, targetRate, true);
  view.setUint32(28, targetRate * 2, true);
  view.setUint16(32, 2, true);
  view.setUint16(34, 16, true);
  writeStr(36, "data");
  view.setUint32(40, outLen * 2, true);

  let dataPos = 44;
  for (let i = 0; i < outLen; i++) {
    const sample = Math.max(-1, Math.min(1, pcmSource[i]));
    view.setInt16(dataPos, sample < 0 ? sample * 0x8000 : sample * 0x7fff, true);
    dataPos += 2;
  }
  return new Blob([buffer], { type: "audio/wav" });
}

/**
 * Encodes a mono Float32Array PCM buffer at `inputRate` Hz into a 16kHz 16-bit PCM WAV Blob.
 */
export function encodeFloat32Wav16k(samples, inputRate = 16000) {
  if (!samples || samples.length === 0) return null;
  const chunk = samples instanceof Float32Array ? samples : new Float32Array(samples);
  return encodeWav16k([chunk], chunk.length, inputRate, 16000);
}

/**
 * Continuously buffers recent microphone PCM audio so that speech captured right
 * before VAD onset (and MediaRecorder startup delay) is preserved at the start
 * of each voice utterance.
 */
export function createPreRollRecorder(audioCtx, sourceNode, options = {}) {
  const {
    preRollMs = 650,
    maxDurationMs = 30000,
    targetSampleRate = 16000,
    isMuted = null
  } = options;

  const sampleRate = audioCtx.sampleRate || 48000;
  const maxPreRollSamples = Math.ceil(sampleRate * preRollMs / 1000);
  const maxActiveSamples = Math.ceil(sampleRate * maxDurationMs / 1000);

  const processor = audioCtx.createScriptProcessor(2048, 1, 1);
  const silentGain = audioCtx.createGain();
  silentGain.gain.value = 0;
  let currentSource = sourceNode;
  currentSource?.connect(processor);
  processor.connect(silentGain);
  silentGain.connect(audioCtx.destination);

  let preRollChunks = [];
  let preRollSamples = 0;
  let activeChunks = [];
  let activeSamples = 0;
  let capturing = false;
  let disposed = false;

  processor.onaudioprocess = ev => {
    if (disposed) return;
    if (typeof isMuted === "function" && isMuted()) {
      if (!capturing) {
        preRollChunks.length = 0;
        preRollSamples = 0;
      }
      return;
    }
    const input = ev.inputBuffer.getChannelData(0);
    const chunk = new Float32Array(input);
    if (capturing) {
      if (activeSamples < maxActiveSamples) {
        activeChunks.push(chunk);
        activeSamples += chunk.length;
      }
    } else {
      preRollChunks.push(chunk);
      preRollSamples += chunk.length;
      while (preRollChunks.length > 0 && preRollSamples - preRollChunks[0].length >= maxPreRollSamples) {
        const shifted = preRollChunks.shift();
        preRollSamples -= shifted.length;
      }
    }
  };

  return {
    startCapture() {
      if (disposed || capturing) return;
      activeChunks = preRollChunks;
      activeSamples = preRollSamples;
      preRollChunks = [];
      preRollSamples = 0;
      capturing = true;
    },
    stopCapture() {
      if (!capturing) return null;
      capturing = false;
      const chunks = activeChunks;
      const samples = activeSamples;
      activeChunks = [];
      activeSamples = 0;
      if (samples === 0) return null;
      return encodeWav16k(chunks, samples, audioCtx.sampleRate || 48000, targetSampleRate);
    },
    cancelCapture() {
      capturing = false;
      activeChunks = [];
      activeSamples = 0;
    },
    isCapturing() {
      return capturing;
    },
    setSource(nextSource) {
      if (disposed) return;
      if (currentSource && currentSource !== nextSource) {
        try { currentSource.disconnect(processor); } catch { /* Ignore disconnect errors. */ }
      }
      currentSource = nextSource;
      if (currentSource) {
        try { currentSource.connect(processor); } catch { /* Ignore connect errors. */ }
      }
    },
    dispose() {
      disposed = true;
      capturing = false;
      processor.onaudioprocess = null;
      try { currentSource?.disconnect(processor); } catch { /* Ignore disconnect errors. */ }
      currentSource = null;
      try { processor.disconnect(); } catch { /* Ignore disconnect errors. */ }
      try { silentGain.disconnect(); } catch { /* Ignore disconnect errors. */ }
      preRollChunks = [];
      activeChunks = [];
    }
  };
}
