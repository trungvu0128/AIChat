import { useEffect, useRef } from "react";

export default function VoiceOrbOverlay({
  open,
  phase = "listening",
  level = 0,
  levelRef = null,
  muted = false,
  title = "Trò chuyện với AI",
  statusText = "",
  userText = "",
  assistantText = "",
  onToggleMute,
  onInterrupt,
  onClose
}) {
  const wrapRef = useRef(null);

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

  const phaseLabel =
    muted ? "Mic đang tắt"
      : phase === "speaking" ? "AI đang nói · nói chen hoặc chạm quả cầu để ngắt"
      : phase === "thinking" ? "Đang xử lý…"
      : phase === "recording" ? "Đang nghe bạn nói…"
      : statusText || "Đang lắng nghe… Nói để trò chuyện";

  return (
    <div className="voice-orb-overlay" role="dialog" aria-modal="true" aria-label={title}>
      <header className="voice-orb-top">
        <span className="voice-orb-pill">{title}</span>
        <button
          type="button"
          className="voice-orb-top-btn"
          aria-label="Đóng chế độ nói chuyện"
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
          aria-label={phase === "speaking" ? "Chạm để ngắt giọng AI" : "Quả cầu giọng nói AI"}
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
          {userText && <p className="voice-orb-user">Bạn: {userText}</p>}
          {assistantText && <p className="voice-orb-reply">{assistantText}</p>}
        </div>
      </div>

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
