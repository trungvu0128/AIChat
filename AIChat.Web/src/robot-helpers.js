const REMINDERS_STORAGE_KEY = "aichat_reminders_v1";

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
