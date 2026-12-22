import { useEffect, useRef, useState } from "react";
import { formatCountdown } from "./robot-helpers";

const MUSIC_STATE_LABELS = {
  vi: {
    playing: "Đang phát",
    paused: "Tạm dừng",
    loading: "Đang tải…",
    queued: "Sắp phát",
    error: "Lỗi phát"
  },
  en: {
    playing: "Playing",
    paused: "Paused",
    loading: "Loading…",
    queued: "Queued",
    error: "Playback error"
  }
};

const STT_LANG_OPTIONS = [
  { value: "auto", label: "Auto" },
  { value: "vi", label: "VI" },
  { value: "en", label: "EN" }
];

function sourceHost(url) {
  try {
    return new URL(url).hostname.replace(/^www\./i, "");
  } catch {
    return "";
  }
}

function formatMiniPrice(product) {
  if (Number.isFinite(product?.price?.amount) && /^[A-Z]{3}$/.test(product.price.currency)) {
    return new Intl.NumberFormat("vi-VN", { style: "currency", currency: product.price.currency }).format(product.price.amount);
  }
  if (product?.priceVnd) {
    return new Intl.NumberFormat("vi-VN", { style: "currency", currency: "VND" }).format(product.priceVnd);
  }
  return "";
}

export default function VoiceOrbOverlay({
  open,
  phase = "listening",
  level = 0,
  levelRef = null,
  muted = false,
  title = "Trò chuyện với AI",
  badgeText = "",
  statusText = "",
  userText = "",
  assistantText = "",
  music = null,
  sources = [],
  products = [],
  onSelectProduct = null,
  sttLanguage = "auto",
  onChangeSttLanguage = null,
  onOpenVoicePicker = null,
  reminderAlert = null,
  onDismissReminder = null,
  onToggleMute,
  onInterrupt,
  onClose
}) {
  const wrapRef = useRef(null);
  const replyRef = useRef(null);
  const userRef = useRef(null);
  const replyAutoScrollRef = useRef(true);
  const replyScrollTimerRef = useRef(null);
  const userScrollTimerRef = useRef(null);
  const [replyScrolling, setReplyScrolling] = useState(false);
  const [userScrolling, setUserScrolling] = useState(false);

  useEffect(() => {
    if (!assistantText) {
      replyAutoScrollRef.current = true;
      return;
    }
    const el = replyRef.current;
    if (el && replyAutoScrollRef.current) {
      el.scrollTop = el.scrollHeight;
    }
  }, [assistantText]);

  useEffect(() => () => {
    clearTimeout(replyScrollTimerRef.current);
    clearTimeout(userScrollTimerRef.current);
  }, []);

  function handleReplyScroll(event) {
    const el = event.currentTarget;
    const distanceFromBottom = el.scrollHeight - el.scrollTop - el.clientHeight;
    replyAutoScrollRef.current = distanceFromBottom <= 36;
    setReplyScrolling(true);
    clearTimeout(replyScrollTimerRef.current);
    replyScrollTimerRef.current = setTimeout(() => setReplyScrolling(false), 900);
  }

  function handleUserScroll() {
    setUserScrolling(true);
    clearTimeout(userScrollTimerRef.current);
    userScrollTimerRef.current = setTimeout(() => setUserScrolling(false), 900);
  }

  useEffect(() => {
    if (!open) return undefined;
    let rafId = 0;
    let smoothed = 0;
    let lastTs = performance.now();

    const tick = now => {
      const dt = Math.min(0.05, Math.max(0.001, (now - lastTs) / 1000));
      lastTs = now;

      let target = 0;
      if (!muted) {
        if (phase === "speaking") {
          const t = now / 1000;
          target = 0.44 + 0.24 * Math.sin(t * 6.8) + 0.14 * Math.sin(t * 11.3) + 0.1 * Math.cos(t * 4.1);
        } else {
          target = levelRef ? Number(levelRef.current) || 0 : Number(level) || 0;
        }
      }
      target = Math.max(0, Math.min(1, target));
      const alpha = 1 - Math.exp(-16 * dt);
      smoothed += (target - smoothed) * alpha;

      if (wrapRef.current) {
        wrapRef.current.style.setProperty("--orb-level", smoothed.toFixed(4));
      }
      rafId = requestAnimationFrame(tick);
    };

    rafId = requestAnimationFrame(tick);
    return () => cancelAnimationFrame(rafId);
  }, [open, phase, muted, level, levelRef]);

  if (!open) return null;

  const isEn = sttLanguage === "en";
  const phaseLabel = isEn
    ? (muted ? "Mic muted"
      : phase === "speaking" ? "AI is speaking · speak or tap orb to interrupt"
      : phase === "connecting" ? "Connecting to Gemini Live…"
      : phase === "thinking" ? "Thinking…"
      : phase === "recording" ? "Listening to you…"
      : statusText || "Listening… Speak to chat")
    : (muted ? "Mic đang tắt"
      : phase === "speaking" ? "AI đang nói · nói chen hoặc chạm quả cầu để ngắt"
      : phase === "connecting" ? "Đang kết nối Gemini Live…"
      : phase === "thinking" ? "Đang xử lý…"
      : phase === "recording" ? "Đang nghe bạn nói…"
      : statusText || "Đang lắng nghe… Nói để trò chuyện");

  const musicLabels = isEn ? MUSIC_STATE_LABELS.en : MUSIC_STATE_LABELS.vi;
  const musicStatusLabel = music ? (musicLabels[music.state] ?? musicLabels.playing) : "";
  const volPct = music
    ? Math.round(Math.max(0, Math.min(1, (music.baseVolume ?? 1) * (music.duckRatio ?? 1))) * 100)
    : 100;
  const isDucked = Boolean(music) && (music.duckRatio ?? 1) < 0.99;
  const musicPct = music && music.duration > 0
    ? Math.max(0, Math.min(100, (music.currentTime / music.duration) * 100))
    : 0;

  return (
    <div className="voice-orb-overlay" role="dialog" aria-modal="true" aria-label={title}>
      <header className="voice-orb-top">
        <span className="voice-orb-pill">{title}</span>
        {badgeText && <span className="voice-orb-badge">{badgeText}</span>}
        {onChangeSttLanguage && (
          <div className="voice-orb-lang" role="group" aria-label={isEn ? "Speech recognition language" : "Ngôn ngữ nhận diện giọng nói"}>
            {STT_LANG_OPTIONS.map(opt => (
              <button
                key={opt.value}
                type="button"
                className={`voice-orb-lang-btn${sttLanguage === opt.value ? " active" : ""}`}
                aria-pressed={sttLanguage === opt.value}
                onClick={() => onChangeSttLanguage(opt.value)}
              >
                {opt.label}
              </button>
            ))}
          </div>
        )}
        {onOpenVoicePicker && (
          <button
            type="button"
            className="voice-orb-top-btn voice-orb-gear"
            aria-label={isEn ? "Switch AI voice" : "Đổi giọng AI"}
            title={isEn ? "Switch AI voice" : "Đổi giọng AI"}
            onClick={onOpenVoicePicker}
          >
            ⚙
          </button>
        )}
        <button
          type="button"
          className="voice-orb-top-btn"
          aria-label={isEn ? "Close voice chat" : "Đóng chế độ nói chuyện"}
          onClick={onClose}
        >
          ×
        </button>
      </header>

      <div className="voice-orb-stage">
        <button
          ref={wrapRef}
          type="button"
          className={`voice-orb-wrap phase-${phase}${muted ? " is-muted" : ""}`}
          aria-label={phase === "speaking" ? (isEn ? "Tap to interrupt AI" : "Chạm để ngắt giọng AI") : title}
          onClick={() => {
            if (phase === "speaking" || phase === "thinking") onInterrupt?.();
          }}
        >
          <span className="voice-orb-ring ring-1" aria-hidden="true" />
          <span className="voice-orb-ring ring-2" aria-hidden="true" />
          <span className="voice-orb-ring ring-3" aria-hidden="true" />
          <span className="voice-orb-sphere" aria-hidden="true">
            <span className="voice-orb-cloud cloud-a" />
            <span className="voice-orb-cloud cloud-b" />
            <span className="voice-orb-shine" />
          </span>
        </button>

        <div className="voice-orb-caption">
          <p className="voice-orb-status" role="status">{phaseLabel}</p>
          {userText && (
            <p
              ref={userRef}
              className={`voice-orb-user${userScrolling ? " is-scrolling" : ""}`}
              onScroll={handleUserScroll}
            >
              {isEn ? "You:" : "Bạn:"} {userText}
            </p>
          )}
          {assistantText && (
            <div
              ref={replyRef}
              className={`voice-orb-reply${replyScrolling ? " is-scrolling" : ""}`}
              onScroll={handleReplyScroll}
            >
              {assistantText}
            </div>
          )}
        </div>

        {(sources.length > 0 || products.length > 0) && (
          <div className="voice-orb-extras">
            {sources.length > 0 && (
              <div className="voice-orb-sources" aria-label={isEn ? "Sources" : "Nguồn tham khảo"}>
                {sources.slice(0, 3).map(src => {
                  const isHttp = /^https?:\/\//i.test(src?.url ?? "");
                  const label = (isHttp && sourceHost(src.url)) || src?.title;
                  return isHttp ? (
                    <a key={src.id ?? src.url} className="voice-orb-source-pill" href={src.url} target="_blank" rel="noreferrer" title={src.title}>
                      🌐 {label}
                    </a>
                  ) : (
                    <span key={src.id ?? label} className="voice-orb-source-pill">{label}</span>
                  );
                })}
              </div>
            )}
            {products.length > 0 && (
              <div className="voice-orb-products">
                {products.slice(0, 2).map(prod => {
                  const priceLabel = formatMiniPrice(prod);
                  return (
                    <div key={prod.sku || prod.title} className="voice-orb-product-card">
                      {prod.imageUrl && (
                        <img className="voice-orb-product-img" src={prod.imageUrl} alt={prod.title}
                          referrerPolicy="no-referrer" onError={e => { e.currentTarget.hidden = true; }} />
                      )}
                      <div className="voice-orb-product-info">
                        <strong>{prod.title}</strong>
                        {priceLabel && <span>{priceLabel}</span>}
                      </div>
                      {onSelectProduct && (
                        <button type="button" className="voice-orb-product-btn" onClick={() => onSelectProduct(prod)}>
                          {isEn ? "Quote" : "Báo giá"}
                        </button>
                      )}
                    </div>
                  );
                })}
              </div>
            )}
          </div>
        )}
      </div>

      {reminderAlert && (
        <div className="voice-orb-reminder" role="status">
          <span>🔔 <strong>{isEn ? "Reminder:" : "Hết giờ nhắc nhở:"}</strong> {reminderAlert.label}</span>
          {onDismissReminder && (
            <button type="button" className="voice-orb-reminder-btn" onClick={onDismissReminder}>
              {isEn ? "Got it" : "Đã hiểu"}
            </button>
          )}
        </div>
      )}

      {music && (
        <div className="voice-orb-music" role="region" aria-label="Trạng thái trình phát nhạc">
          <div className="voice-orb-music-row">
            <span className={`voice-orb-eq state-${music.state || "loading"}`} aria-hidden="true">
              <span />
              <span />
              <span />
            </span>
            <div className="voice-orb-music-meta">
              <strong className="voice-orb-music-title" title={music.title}>{music.title}</strong>
              <div className="voice-orb-music-sub">
                <span>{musicStatusLabel}</span>
                {music.queueLength > 1 && <span>· {music.index + 1}/{music.queueLength}</span>}
                {music.duration > 0 && (
                  <span>· {formatCountdown(music.currentTime)} / {formatCountdown(music.duration)}</span>
                )}
                <span>· {isDucked ? `🔉 ${volPct}%` : `🔊 ${volPct}%`}</span>
              </div>
            </div>
            <div className="voice-orb-music-actions">
              {music.hasPrev && music.onPrev && (
                <button
                  type="button"
                  className="voice-orb-music-btn"
                  aria-label={isEn ? "Previous track" : "Bài trước"}
                  title={isEn ? "Previous track" : "Bài trước"}
                  onClick={music.onPrev}
                >
                  ⏮
                </button>
              )}
              {music.hasAudio && music.onTogglePlay && (
                <button
                  type="button"
                  className="voice-orb-music-btn"
                  aria-label={music.state === "playing" ? "Tạm dừng nhạc" : "Tiếp tục phát nhạc"}
                  title={music.state === "playing" ? "Tạm dừng nhạc" : "Tiếp tục phát nhạc"}
                  onClick={music.onTogglePlay}
                >
                  {music.state === "playing" ? "⏸" : "▶"}
                </button>
              )}
              {music.hasNext && music.onNext && (
                <button
                  type="button"
                  className="voice-orb-music-btn"
                  aria-label="Bài tiếp theo"
                  title="Bài tiếp theo"
                  onClick={music.onNext}
                >
                  ⏭
                </button>
              )}
              {music.state === "error" && music.youtubeUrl && (
                <a
                  className="voice-orb-music-btn"
                  href={music.youtubeUrl}
                  target="_blank"
                  rel="noreferrer"
                  aria-label={isEn ? "Open on YouTube" : "Mở trên YouTube"}
                  title={isEn ? "Open on YouTube" : "Mở trên YouTube"}
                >
                  ↗
                </a>
              )}
              {music.onStop && (
                <button
                  type="button"
                  className="voice-orb-music-btn danger"
                  aria-label="Dừng phát nhạc"
                  title="Dừng phát nhạc"
                  onClick={music.onStop}
                >
                  ×
                </button>
              )}
            </div>
          </div>
          {music.duration > 0 && (
            <div className="voice-orb-music-progress" aria-hidden="true">
              <div className="voice-orb-music-progress-fill" style={{ width: `${musicPct}%` }} />
            </div>
          )}
          {music.note && <p className="voice-orb-music-note">{music.note}</p>}
        </div>
      )}

      <footer className="voice-orb-controls">
        {onToggleMute && (
          <button
            type="button"
            className={`voice-orb-btn${muted ? " active" : ""}`}
            aria-pressed={muted}
            aria-label={muted ? "Bật mic" : "Tắt mic tạm thời"}
            title={muted ? "Bật mic" : "Tắt mic tạm thời"}
            onClick={onToggleMute}
          >
            <svg width="20" height="20" viewBox="0 0 16 16" fill="none" aria-hidden="true">
              <rect x="5.5" y="1.8" width="5" height="8.2" rx="2.5" stroke="currentColor" strokeWidth="1.5" />
              <path d="M3.2 7.8a4.8 4.8 0 0 0 9.6 0M8 12.6v2M5.8 14.6h4.4" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
              {muted && <path d="M2.5 2.5l11 11" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" />}
            </svg>
          </button>
        )}

        {(phase === "speaking" || phase === "thinking") && onInterrupt && (
          <button
            type="button"
            className="voice-orb-btn interrupt"
            aria-label="Ngắt giọng AI"
            title="Ngắt giọng AI"
            onClick={onInterrupt}
          >
            ■
          </button>
        )}

        <button
          type="button"
          className="voice-orb-close"
          aria-label="Kết thúc nói chuyện"
          title="Kết thúc nói chuyện"
          onClick={onClose}
        >
          ×
        </button>
      </footer>
    </div>
  );
}
