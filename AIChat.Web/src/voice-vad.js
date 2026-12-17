import { createPreRollRecorder, encodeFloat32Wav16k } from "./robot-helpers.js";

/**
 * Recommended WebRTC/getUserMedia audio constraints for full-duplex voice mode
 * (simultaneous speaker playback + mic capture with AEC, NS, AGC).
 */
export const FULL_DUPLEX_MIC_CONSTRAINTS = Object.freeze({
  audio: Object.freeze({
    echoCancellation: true,
    noiseSuppression: true,
    autoGainControl: true,
    channelCount: 1,
    sampleRate: Object.freeze({ ideal: 16000 })
  })
});

/**
 * Recommended audio constraints for Push-to-Talk (speaker stopped before recording)
 * so hardware/browser processing does not attenuate or distort STT audio.
 */
export const PTT_MIC_CONSTRAINTS = Object.freeze({
  audio: Object.freeze({
    echoCancellation: false,
    noiseSuppression: false,
    autoGainControl: false,
    channelCount: 1,
    sampleRate: Object.freeze({ ideal: 16000 })
  })
});

const ECHO_GRACE_MS = 400;
const SILERO_VAD_OPTIONS = {
  model: "v5",
  baseAssetPath: "/vad/",
  onnxWASMBasePath: "/vad/",
  positiveSpeechThreshold: 0.45,
  negativeSpeechThreshold: 0.30,
  redemptionMs: 800,
  preSpeechPadMs: 360,
  minSpeechMs: 128,
  submitUserSpeechOnPause: false
};

let vadModulePromise = null;
let vadPreloadPromise = null;

function loadVadModule() {
  if (!vadModulePromise) {
    vadModulePromise = import("@ricky0123/vad-web").catch(err => {
      vadModulePromise = null;
      throw err;
    });
  }
  return vadModulePromise;
}

/**
 * Idempotently preloads @ricky0123/vad-web and its ONNX/WASM/Worklet assets into browser cache
 * so opening Voice Conversation Mode starts listening without a multi-second cold-fetch delay.
 */
export function preloadVoiceVad() {
  if (typeof window === "undefined") return Promise.resolve();
  if (vadPreloadPromise) return vadPreloadPromise;
  const tasks = [loadVadModule()];
  if (typeof fetch === "function") {
    tasks.push(
      fetch("/vad/silero_vad_v5.onnx", { cache: "force-cache" }),
      fetch("/vad/vad.worklet.bundle.min.js", { cache: "force-cache" }),
      fetch("/vad/ort-wasm-simd-threaded.mjs", { cache: "force-cache" }),
      fetch("/vad/ort-wasm-simd-threaded.wasm", { cache: "force-cache" })
    );
  }
  vadPreloadPromise = Promise.allSettled(tasks).then(() => undefined);
  return vadPreloadPromise;
}

function computeFrameRms(samples) {
  if (!samples || samples.length === 0) return 0;
  let sum = 0;
  for (let i = 0; i < samples.length; i += 1) {
    sum += samples[i] * samples[i];
  }
  return Math.sqrt(sum / samples.length);
}

function createRmsFallbackSession(initialStream, callbacks = {}, streamHooks = {}) {
  const {
    audioContext: suppliedCtx,
    getAudioState,
    isMuted,
    acquireStream,
    onStreamChange,
    onLevel,
    onSoftDuck,
    onDuckRestore,
    onHardInterrupt,
    onSpeechStart,
    onSpeechEnd,
    onSpeechMisfire
  } = callbacks;
  const { attachTrackListeners, detachTrackListeners, stopTracks } = streamHooks;

  const AudioCtx = window.AudioContext || window.webkitAudioContext;
  const audioCtx = suppliedCtx ?? new AudioCtx();
  if (audioCtx.state === "suspended") {
    audioCtx.resume().catch(() => {});
  }
  let currentStream = initialStream;
  let source = audioCtx.createMediaStreamSource(currentStream);
  const analyser = audioCtx.createAnalyser();
  analyser.fftSize = 1024;
  source.connect(analyser);

  const preRoll = createPreRollRecorder(audioCtx, source, {
    preRollMs: 650,
    maxDurationMs: 30000,
    targetSampleRate: 16000,
    isMuted: () => pausedByMute || (typeof isMuted === "function" && isMuted())
  });

  const data = new Float32Array(analyser.fftSize);
  let speaking = false;
  let softDucked = false;
  let voiceStartTs = 0;
  let silenceStartTs = 0;
  let disposed = false;
  let pausedByMute = false;
  let muteSeq = 0;

  const deliverCapture = () => {
    if (!speaking) return;
    speaking = false;
    voiceStartTs = 0;
    silenceStartTs = 0;
    const wavBlob = preRoll.stopCapture();
    if (wavBlob && wavBlob.size >= 4000) {
      onSpeechEnd?.(wavBlob);
    } else {
      onSpeechMisfire?.();
    }
  };

  const timer = setInterval(() => {
    if (disposed) return;
    const state = getAudioState?.() ?? {};
    const isPlaying = Boolean(state.isAssistantPlaying);
    const playStartedAt = Number(state.playStartedAt) || 0;
    const cueEchoGraceUntil = Number(state.cueEchoGraceUntil) || 0;

    if (pausedByMute || (typeof isMuted === "function" && isMuted())) {
      onLevel?.(0);
      voiceStartTs = 0;
      if (softDucked) {
        softDucked = false;
        onDuckRestore?.();
      }
      if (speaking) {
        speaking = false;
        preRoll.cancelCapture();
        onSpeechMisfire?.();
      }
      return;
    }

    if (audioCtx.state === "suspended") {
      audioCtx.resume().catch(() => {});
    }

    analyser.getFloatTimeDomainData(data);
    const rms = computeFrameRms(data);
    onLevel?.(isPlaying ? 0.6 : Math.min(1, rms * 10));

    const now = performance.now();
    const withinEchoGrace = (isPlaying && playStartedAt > 0 && now - playStartedAt < ECHO_GRACE_MS)
      || (!speaking && cueEchoGraceUntil > 0 && now < cueEchoGraceUntil);

    const threshold = isPlaying ? 0.055 : 0.022;
    const hangoverMs = 750;

    if (!speaking) {
      if (rms > threshold && !withinEchoGrace) {
        if (!voiceStartTs) voiceStartTs = now;
        const heldMs = now - voiceStartTs;
        if (isPlaying && !softDucked && heldMs >= 100) {
          softDucked = true;
          onSoftDuck?.();
        }
        const confirmMs = isPlaying ? 225 : 140;
        if (heldMs >= confirmMs) {
          speaking = true;
          silenceStartTs = 0;
          if (softDucked || isPlaying) {
            softDucked = false;
            onHardInterrupt?.();
          }
          preRoll.startCapture();
          onSpeechStart?.();
        }
      } else {
        if (softDucked) {
          softDucked = false;
          onDuckRestore?.();
          onSpeechMisfire?.();
        }
        voiceStartTs = 0;
      }
      return;
    }

    if (rms > threshold * 0.72) {
      silenceStartTs = 0;
    } else {
      if (!silenceStartTs) silenceStartTs = now;
      if (now - silenceStartTs >= hangoverMs) {
        deliverCapture();
      }
    }
  }, 45);

  return {
    engine: "rms",
    flushCapture() {
      if (!disposed) deliverCapture();
    },
    async setMuted(muted, { flush = false } = {}) {
      if (disposed) return false;
      const opSeq = ++muteSeq;
      if (muted) {
        if (flush && speaking) {
          deliverCapture();
        } else {
          speaking = false;
          preRoll.cancelCapture();
        }
        pausedByMute = true;
        voiceStartTs = 0;
        silenceStartTs = 0;
        onLevel?.(0);
        if (softDucked) {
          softDucked = false;
          onDuckRestore?.();
        }
        try { source?.disconnect(); } catch { /* Ignore disconnect errors. */ }
        preRoll.setSource(null);
        source = null;
        if (typeof acquireStream === "function") {
          detachTrackListeners?.(currentStream);
          stopTracks?.(currentStream);
          currentStream = null;
          onStreamChange?.(null);
        } else {
          for (const t of currentStream?.getAudioTracks?.() ?? []) t.enabled = false;
        }
        return true;
      }

      pausedByMute = false;
      const liveTracks = currentStream?.getAudioTracks?.() ?? [];
      if (liveTracks.length === 0 || liveTracks.some(t => t.readyState !== "live")) {
        if (typeof acquireStream !== "function") return false;
        const nextStream = await acquireStream();
        if (disposed || opSeq !== muteSeq || pausedByMute) {
          stopTracks?.(nextStream);
          return false;
        }
        detachTrackListeners?.(currentStream);
        attachTrackListeners?.(nextStream);
        currentStream = nextStream;
        onStreamChange?.(nextStream);
      }
      for (const t of currentStream?.getAudioTracks?.() ?? []) t.enabled = true;
      if (audioCtx.state === "suspended") {
        await audioCtx.resume().catch(() => {});
      }
      if (!source && currentStream) {
        source = audioCtx.createMediaStreamSource(currentStream);
        source.connect(analyser);
        preRoll.setSource(source);
      }
      return true;
    },
    async dispose() {
      if (disposed) return;
      disposed = true;
      clearInterval(timer);
      if (softDucked) {
        softDucked = false;
        onDuckRestore?.();
      }
      preRoll.dispose();
      try { source?.disconnect(); } catch { /* Ignore disconnect errors. */ }
      if (currentStream) {
        detachTrackListeners?.(currentStream);
        stopTracks?.(currentStream);
      }
      try { await audioCtx.close(); } catch { /* Ignore AudioContext close errors. */ }
    }
  };
}

/**
 * Starts a full-duplex voice session on an already-acquired MediaStream using Silero VAD
 * (`@ricky0123/vad-web`) with automatic fallback to enhanced RMS VAD if Silero cannot load.
 * Implements 2-stage duck-then-cancel barge-in, 400ms echo grace, mute/pause mic isolation,
 * and mic disconnect detection.
 */
export async function createVoiceSession(stream, callbacks = {}) {
  const {
    audioContext,
    getAudioState,
    isMuted,
    acquireStream,
    onStreamChange,
    onLevel,
    onSoftDuck,
    onDuckRestore,
    onHardInterrupt,
    onSpeechStart,
    onSpeechEnd,
    onSpeechMisfire,
    onDeviceLost
  } = callbacks;

  let disposed = false;
  let vad = null;
  let rmsFallback = null;
  let currentStream = stream;

  const handleTrackEnded = () => {
    if (disposed) return;
    onDeviceLost?.();
  };
  const attachTrackListeners = targetStream => {
    const list = typeof targetStream?.getAudioTracks === "function" ? targetStream.getAudioTracks() : [];
    for (const track of list) {
      track.addEventListener?.("ended", handleTrackEnded);
    }
  };
  const detachTrackListeners = targetStream => {
    const list = typeof targetStream?.getAudioTracks === "function" ? targetStream.getAudioTracks() : [];
    for (const track of list) {
      track.removeEventListener?.("ended", handleTrackEnded);
    }
  };
  const stopTracks = targetStream => {
    const list = typeof targetStream?.getAudioTracks === "function" ? targetStream.getAudioTracks() : [];
    for (const track of list) {
      try { track.enabled = false; } catch { /* Ignore track disable errors. */ }
      try { track.stop(); } catch { /* Ignore track stop errors. */ }
    }
  };

  attachTrackListeners(currentStream);

  let softDucked = false;
  let hardInterrupted = false;
  let realSpeechActive = false;
  let deferredSpeechStart = false;
  let bargeInStrongFrames = 0;
  let flushing = false;
  let suppressedByMuteOrGrace = false;
  let mutedState = false;
  let muteSeq = 0;

  try {
    const { MicVAD } = await loadVadModule();
    if (disposed) {
      detachTrackListeners(currentStream);
      stopTracks(currentStream);
      if (audioContext && audioContext.state !== "closed") {
        audioContext.close().catch(() => {});
      }
      return { engine: "silero", flushCapture() {}, async setMuted() { return false; }, async dispose() {} };
    }

    vad = await MicVAD.new({
      ...SILERO_VAD_OPTIONS,
      ...(audioContext ? { audioContext } : {}),
      getStream: async () => currentStream,
      pauseStream: async () => {},
      resumeStream: async () => currentStream,
      ortConfig: ort => {
        ort.env.logLevel = "error";
        if (ort.env?.wasm) {
          ort.env.wasm.numThreads = 1;
        }
      },
      onFrameProcessed: (probs, frame) => {
        if (disposed) return;
        if (mutedState || (typeof isMuted === "function" && isMuted())) {
          bargeInStrongFrames = 0;
          onLevel?.(0);
          return;
        }
        const state = getAudioState?.() ?? {};
        const isPlaying = Boolean(state.isAssistantPlaying);
        if (!isPlaying) {
          bargeInStrongFrames = 0;
          if (deferredSpeechStart && !realSpeechActive && !suppressedByMuteOrGrace) {
            deferredSpeechStart = false;
            realSpeechActive = true;
            onSpeechStart?.();
          }
          onLevel?.(Math.min(1, computeFrameRms(frame) * 10));
          return;
        }

        onLevel?.(0.6);
        const playStartedAt = Number(state.playStartedAt) || 0;
        const withinEchoGrace = playStartedAt > 0 && performance.now() - playStartedAt < ECHO_GRACE_MS;
        if (withinEchoGrace) {
          bargeInStrongFrames = 0;
          return;
        }

        const speechProb = Number(probs?.isSpeech) || 0;
        if (speechProb >= 0.65) {
          bargeInStrongFrames += 1;
          if (bargeInStrongFrames >= 2 && !softDucked && !hardInterrupted) {
            softDucked = true;
            onSoftDuck?.();
          }
          if (bargeInStrongFrames >= 6 && !hardInterrupted && !suppressedByMuteOrGrace) {
            softDucked = false;
            deferredSpeechStart = false;
            hardInterrupted = true;
            realSpeechActive = true;
            onHardInterrupt?.();
            onSpeechStart?.();
          }
        } else if (speechProb < 0.45) {
          bargeInStrongFrames = 0;
        }
      },
      onSpeechStart: () => {
        if (disposed) return;
        hardInterrupted = false;
        realSpeechActive = false;
        deferredSpeechStart = false;
        softDucked = false;
        suppressedByMuteOrGrace = mutedState || Boolean(typeof isMuted === "function" && isMuted());
        if (suppressedByMuteOrGrace) return;

        const state = getAudioState?.() ?? {};
        const isPlaying = Boolean(state.isAssistantPlaying);
        const playStartedAt = Number(state.playStartedAt) || 0;
        const cueEchoGraceUntil = Number(state.cueEchoGraceUntil) || 0;
        const now = performance.now();

        if (!isPlaying && cueEchoGraceUntil > 0 && now < cueEchoGraceUntil) {
          suppressedByMuteOrGrace = true;
          return;
        }

        const withinEchoGrace = isPlaying && playStartedAt > 0 && now - playStartedAt < ECHO_GRACE_MS;
        if (isPlaying && !withinEchoGrace) {
          softDucked = true;
          onSoftDuck?.();
        }
      },
      onSpeechRealStart: () => {
        if (disposed) return;
        if (suppressedByMuteOrGrace || mutedState || (typeof isMuted === "function" && isMuted())) {
          suppressedByMuteOrGrace = true;
          return;
        }
        const state = getAudioState?.() ?? {};
        const isPlaying = Boolean(state.isAssistantPlaying);

        if (isPlaying) {
          if (bargeInStrongFrames >= 6 && !hardInterrupted) {
            softDucked = false;
            deferredSpeechStart = false;
            hardInterrupted = true;
            realSpeechActive = true;
            onHardInterrupt?.();
            onSpeechStart?.();
          } else if (!hardInterrupted) {
            deferredSpeechStart = true;
          }
          return;
        }

        if (softDucked) {
          softDucked = false;
          hardInterrupted = true;
          onHardInterrupt?.();
        }

        deferredSpeechStart = false;
        realSpeechActive = true;
        onSpeechStart?.();
      },
      onVADMisfire: () => {
        if (disposed) return;
        const wasSuppressed = suppressedByMuteOrGrace || mutedState || Boolean(typeof isMuted === "function" && isMuted());
        suppressedByMuteOrGrace = false;
        realSpeechActive = false;
        deferredSpeechStart = false;
        bargeInStrongFrames = 0;
        if (softDucked && !hardInterrupted) {
          softDucked = false;
          onDuckRestore?.();
        }
        if (!wasSuppressed) {
          onSpeechMisfire?.();
        }
      },
      onSpeechEnd: audioFloat32 => {
        if (disposed) return;
        const wasReal = realSpeechActive;
        const wasFlushing = flushing;
        const wasSuppressed = suppressedByMuteOrGrace || ((mutedState || Boolean(typeof isMuted === "function" && isMuted())) && !wasFlushing);
        realSpeechActive = false;
        deferredSpeechStart = false;
        bargeInStrongFrames = 0;
        suppressedByMuteOrGrace = false;
        softDucked = false;
        hardInterrupted = false;
        flushing = false;

        if (wasSuppressed || (!wasReal && !wasFlushing) || !audioFloat32 || audioFloat32.length < 2400) {
          if (!wasSuppressed) onSpeechMisfire?.();
          return;
        }
        const wavBlob = encodeFloat32Wav16k(audioFloat32, 16000);
        if (wavBlob) {
          onSpeechEnd?.(wavBlob);
        } else {
          onSpeechMisfire?.();
        }
      }
    });

    if (disposed) {
      await vad.destroy().catch(() => {});
      detachTrackListeners(currentStream);
      stopTracks(currentStream);
      if (audioContext && audioContext.state !== "closed") {
        audioContext.close().catch(() => {});
      }
      return { engine: "silero", flushCapture() {}, async setMuted() { return false; }, async dispose() {} };
    }

    if (audioContext && audioContext.state === "suspended") {
      await audioContext.resume().catch(() => {});
    }

    const pauseAndReleaseMic = async () => {
      vad.setOptions({ submitUserSpeechOnPause: false });
      try { await vad.pause(); } catch { /* Ignore VAD pause errors. */ }
      if (typeof acquireStream === "function") {
        detachTrackListeners(currentStream);
        stopTracks(currentStream);
        onStreamChange?.(null);
      } else {
        for (const t of currentStream?.getAudioTracks?.() ?? []) t.enabled = false;
      }
    };

    return {
      engine: "silero",
      async flushCapture() {
        if (disposed || !vad || !realSpeechActive) return;
        flushing = true;
        try {
          vad.setOptions({ submitUserSpeechOnPause: true });
          await vad.pause();
          if (!disposed) {
            vad.setOptions({ submitUserSpeechOnPause: false });
            if (!mutedState && !(typeof isMuted === "function" && isMuted())) {
              await vad.start();
            }
          }
        } catch {
          flushing = false;
        }
      },
      async setMuted(muted, { flush = false } = {}) {
        if (disposed || !vad) return false;
        const opSeq = ++muteSeq;
        if (muted) {
          if (flush && realSpeechActive) {
            flushing = true;
            try {
              vad.setOptions({ submitUserSpeechOnPause: true });
              await vad.pause();
            } finally {
              flushing = false;
              vad.setOptions({ submitUserSpeechOnPause: false });
            }
          }
          mutedState = true;
          suppressedByMuteOrGrace = true;
          realSpeechActive = false;
          deferredSpeechStart = false;
          bargeInStrongFrames = 0;
          onLevel?.(0);
          if (softDucked && !hardInterrupted) {
            softDucked = false;
            onDuckRestore?.();
          }
          if (disposed || opSeq !== muteSeq || !mutedState) return false;
          await pauseAndReleaseMic();
          return true;
        }

        mutedState = false;
        suppressedByMuteOrGrace = false;
        const tracks = currentStream?.getAudioTracks?.() ?? [];
        if (tracks.length === 0 || tracks.some(t => t.readyState !== "live")) {
          if (typeof acquireStream !== "function") return false;
          const nextStream = await acquireStream();
          if (disposed || opSeq !== muteSeq || mutedState) {
            stopTracks(nextStream);
            return false;
          }
          detachTrackListeners(currentStream);
          attachTrackListeners(nextStream);
          currentStream = nextStream;
          onStreamChange?.(nextStream);
        }
        for (const t of currentStream?.getAudioTracks?.() ?? []) t.enabled = true;
        if (audioContext && audioContext.state === "suspended") {
          await audioContext.resume().catch(() => {});
        }
        if (disposed || opSeq !== muteSeq || mutedState) {
          await pauseAndReleaseMic();
          return false;
        }
        vad.setOptions({ submitUserSpeechOnPause: false });
        await vad.start();
        if (disposed || opSeq !== muteSeq || mutedState) {
          await pauseAndReleaseMic();
          return false;
        }
        return true;
      },
      async dispose() {
        if (disposed) return;
        disposed = true;
        if (currentStream) detachTrackListeners(currentStream);
        if (softDucked && !hardInterrupted) {
          softDucked = false;
          onDuckRestore?.();
        }
        try { await vad?.destroy(); } catch { /* Ignore Silero VAD destroy errors. */ }
        if (currentStream) stopTracks(currentStream);
        if (audioContext && audioContext.state !== "closed") {
          try { await audioContext.close(); } catch { /* Ignore AudioContext close errors. */ }
        }
      }
    };
  } catch (err) {
    if (disposed) {
      return { engine: "rms", flushCapture() {}, async setMuted() { return false; }, async dispose() {} };
    }
    console.warn("Silero VAD unavailable, falling back to enhanced RMS VAD:", err);
    rmsFallback = createRmsFallbackSession(currentStream, callbacks, {
      attachTrackListeners,
      detachTrackListeners,
      stopTracks
    });
    return {
      engine: "rms",
      flushCapture() {
        rmsFallback?.flushCapture();
      },
      setMuted(muted, opts) {
        return rmsFallback?.setMuted?.(muted, opts) ?? Promise.resolve(false);
      },
      async dispose() {
        if (disposed) return;
        disposed = true;
        await rmsFallback?.dispose();
      }
    };
  }
}
