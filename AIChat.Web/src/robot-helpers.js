const REMINDERS_STORAGE_KEY = "aichat_reminders_v1";
const ROBOT_WEB_SEARCH_STORAGE_KEY = "aichat.robot.webSearch.v1";
const ROBOT_STT_LANGUAGE_STORAGE_KEY = "aichat.robot.sttLanguage.v1";
const ROBOT_TTS_MODEL_STORAGE_KEY = "aichat.robot.ttsModel.v1";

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
    return val === "auto" || val === "en" ? val : "vi";
  } catch {
    return "vi";
  }
}

export function saveRobotSttLanguage(language) {
  try {
    const val = language === "auto" || language === "en" ? language : "vi";
    localStorage.setItem(ROBOT_STT_LANGUAGE_STORAGE_KEY, val);
  } catch { /* Ignore storage quota errors. */ }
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

let sharedMusicAudioCtx = null;
const musicAudioGraphMap = typeof WeakMap !== "undefined" ? new WeakMap() : null;

export function unlockMusicAudioContext(onUnlocked) {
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
    sharedMusicAudioCtx.resume().then(() => {
      if (sharedMusicAudioCtx?.state === "running") onUnlocked?.();
    }).catch(() => {});
  }
  return sharedMusicAudioCtx;
}

export function applyMusicDucking(el, shouldDuck, baseVolume, duckedFlagRef) {
  if (!el) return;
  const safeBase = Number.isFinite(baseVolume) ? Math.max(0, Math.min(1, baseVolume)) : 1;
  const targetRatio = shouldDuck ? 0.1 : 1;

  if (musicAudioGraphMap) {
    let entry = musicAudioGraphMap.get(el);
    if (!entry) {
      const ctx = unlockMusicAudioContext(() => applyMusicDucking(el, shouldDuck, safeBase, duckedFlagRef));
      if (ctx && ctx.state === "running") {
        try {
          const source = ctx.createMediaElementSource(el);
          const gain = ctx.createGain();
          gain.gain.value = targetRatio;
          source.connect(gain);
          gain.connect(ctx.destination);
          entry = { ctx, gain };
          musicAudioGraphMap.set(el, entry);
        } catch {
          entry = null;
        }
      }
    }
    if (entry) {
      if (entry.ctx.state === "suspended") entry.ctx.resume().catch(() => {});
      if (duckedFlagRef) duckedFlagRef.current = false;
      try {
        entry.gain.gain.cancelScheduledValues(entry.ctx.currentTime);
        entry.gain.gain.setTargetAtTime(targetRatio, entry.ctx.currentTime, 0.04);
      } catch {
        entry.gain.gain.value = targetRatio;
      }
      if (Math.abs(el.volume - safeBase) > 0.01) {
        try { el.volume = safeBase; } catch { /* Ignore read-only volume on iOS/Safari. */ }
      }
      return;
    }
  }

  if (duckedFlagRef) duckedFlagRef.current = Boolean(shouldDuck);
  try {
    el.volume = shouldDuck ? Math.max(0, Math.min(1, safeBase * 0.1)) : safeBase;
  } catch { /* Ignore read-only volume on iOS/Safari. */ }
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

export function isTypingTarget(target) {
  if (!target || !(target instanceof Element)) return false;
  if (target.isContentEditable) return true;
  const tag = target.tagName;
  return tag === "INPUT" || tag === "TEXTAREA" || tag === "SELECT";
}
