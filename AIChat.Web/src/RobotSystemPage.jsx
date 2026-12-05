import { useEffect, useRef, useState } from "react";
import {
  bootstrapAdmin,
  createAdminUser,
  deleteAdminUser,
  fetchAdminUsers,
  fetchShops,
  streamRobotReply,
  stripMarkdownForSpeech,
  synthesizeSpeech,
  transcribeAudio,
  updateAdminUser,
  warmupVoiceEngine
} from "./chat-api";
import VoiceOrbOverlay from "./VoiceOrbOverlay";

const ROBOT_SAMPLES = [
  "Mở bài nhạc Sơn Tùng M-TP trên YouTube",
  "Đặt nhắc nhở sau 10 giây uống nước",
  "Chào khách thân thiện kèm biểu cảm vui vẻ",
  "Dừng phát nhạc giúp mình"
];

const EXPRESSION_LABELS = {
  neutral: "🙂 Bình thường",
  happy: "😊 Vui vẻ",
  thinking: "🤔 Đang nghĩ",
  curious: "🧐 Tò mò",
  listening: "🎧 Lắng nghe",
  sleepy: "😴 Buồn ngủ",
  excited: "🤩 Hào hứng"
};

function formatCountdown(totalSeconds) {
  const sec = Math.max(0, Math.floor(totalSeconds));
  const h = Math.floor(sec / 3600);
  const m = Math.floor((sec % 3600) / 60);
  const s = sec % 60;
  if (h > 0) return `${h}:${String(m).padStart(2, "0")}:${String(s).padStart(2, "0")}`;
  return `${String(m).padStart(2, "0")}:${String(s).padStart(2, "0")}`;
}

function playChimeBell() {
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

export default function RobotSystemPage({ capabilities, adminSession, onSessionChanged, onOpenPlayground }) {
  const [messages, setMessages] = useState([]);
  const [input, setInput] = useState("");
  const [pendingText, setPendingText] = useState("");
  const [pendingStatus, setPendingStatus] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [robotSpeak, setRobotSpeak] = useState(true);
  const [robotRecording, setRobotRecording] = useState(false);
  const [robotSpeaking, setRobotSpeaking] = useState(false);
  const [robotVoiceOpen, setRobotVoiceOpen] = useState(false);
  const [robotVoicePhase, setRobotVoicePhase] = useState("listening");
  const robotVoiceLevelRef = useRef(0);
  const [robotVoiceMuted, setRobotVoiceMuted] = useState(false);
  const [robotVoiceCaption, setRobotVoiceCaption] = useState({ user: "", assistant: "" });
  const [robotMusic, setRobotMusic] = useState(null);
  const [robotMusicMode, setRobotMusicMode] = useState("audio");
  const [robotReminders, setRobotReminders] = useState([]);
  const [reminderNow, setReminderNow] = useState(() => Date.now());
  const [reminderAlert, setReminderAlert] = useState(null);
  const [robotExpression, setRobotExpression] = useState("neutral");
  const [quickRemLabel, setQuickRemLabel] = useState("");
  const [quickRemMinutes, setQuickRemMinutes] = useState("5");
  const abortRef = useRef(null);
  const pendingMusicRef = useRef(null);
  const robotRecorderRef = useRef(null);
  const robotAudioRef = useRef(null);
  const ttsAbortRef = useRef(null);
  const robotVoiceRef = useRef(false);
  const robotVoiceMutedRef = useRef(false);
  const robotVoiceStreamRef = useRef(null);
  const robotVoiceCtxRef = useRef(null);
  const robotVoiceVadRef = useRef(null);
  const robotVoiceRecRef = useRef(null);
  const robotVoiceSttAbortRef = useRef(null);
  const robotVoiceSeqRef = useRef(0);
  const robotMessagesRef = useRef([]);
  robotMessagesRef.current = messages;

  const postgresConnected = Boolean(capabilities?.postgres?.connected);
  const canManageUsers = postgresConnected && (!adminSession?.enabled || adminSession?.user?.role === "super_admin");
  const [users, setUsers] = useState([]);
  const [shops, setShops] = useState([]);
  const [usersBusy, setUsersBusy] = useState(false);
  const [userError, setUserError] = useState("");
  const [userNote, setUserNote] = useState("");

  const [creating, setCreating] = useState(false);
  const [formUsername, setFormUsername] = useState("");
  const [formDisplayName, setFormDisplayName] = useState("");
  const [formPassword, setFormPassword] = useState("");
  const [formRole, setFormRole] = useState("shop_owner");
  const [formSiteKeys, setFormSiteKeys] = useState([]);

  async function loadUsersAndShops() {
    if (!canManageUsers) return;
    setUsersBusy(true);
    try {
      const [userList, shopList] = await Promise.all([
        fetchAdminUsers().catch(() => []),
        fetchShops().catch(() => [])
      ]);
      setUsers(userList);
      setShops(shopList);
    } finally {
      setUsersBusy(false);
    }
  }

  useEffect(() => {
    loadUsersAndShops();
  }, [canManageUsers, adminSession?.hasUsers]);

  function toggleSiteKey(siteKey) {
    setFormSiteKeys(prev => prev.includes(siteKey) ? prev.filter(k => k !== siteKey) : [...prev, siteKey]);
  }

  async function handleBootstrap(event) {
    event.preventDefault();
    setUserError("");
    setUserNote("");
    setUsersBusy(true);
    try {
      await bootstrapAdmin({
        username: formUsername.trim(),
        displayName: formDisplayName.trim(),
        password: formPassword
      });
      setFormUsername("");
      setFormDisplayName("");
      setFormPassword("");
      setUserNote("Đã tạo Super Admin đầu tiên trong PostgreSQL và đăng nhập thành công.");
      onSessionChanged?.();
      await loadUsersAndShops();
    } catch (err) {
      setUserError(err.message);
    } finally {
      setUsersBusy(false);
    }
  }

  async function handleCreateUser(event) {
    event.preventDefault();
    setUserError("");
    setUserNote("");
    setUsersBusy(true);
    try {
      const created = await createAdminUser({
        username: formUsername.trim(),
        displayName: formDisplayName.trim(),
        password: formPassword,
        role: formRole,
        siteKeys: formRole === "shop_owner" ? formSiteKeys : []
      });
      setCreating(false);
      setFormUsername("");
      setFormDisplayName("");
      setFormPassword("");
      setFormSiteKeys([]);
      setUserNote(`Đã tạo tài khoản "${created.username}" (${created.role}).`);
      await loadUsersAndShops();
    } catch (err) {
      setUserError(err.message);
    } finally {
      setUsersBusy(false);
    }
  }

  async function handleToggleActive(user) {
    setUserError("");
    setUserNote("");
    try {
      await updateAdminUser(user.id, { isActive: !user.isActive });
      await loadUsersAndShops();
    } catch (err) {
      setUserError(err.message);
    }
  }

  async function handleResetPassword(user) {
    const nextPassword = window.prompt(`Nhập mật khẩu mới cho "${user.username}" (tối thiểu 6 ký tự):`);
    if (!nextPassword) return;
    setUserError("");
    setUserNote("");
    try {
      await updateAdminUser(user.id, { newPassword: nextPassword });
      setUserNote(`Đã đổi mật khẩu cho "${user.username}" (các phiên cũ đã bị thu hồi).`);
      await loadUsersAndShops();
    } catch (err) {
      setUserError(err.message);
    }
  }

  async function handleDeleteUser(user) {
    setUserError("");
    setUserNote("");
    try {
      await deleteAdminUser(user.id);
      setUserNote(`Đã xóa tài khoản "${user.username}".`);
      await loadUsersAndShops();
    } catch (err) {
      setUserError(err.message);
    }
  }

  async function sendRobotCommand(rawText) {
    const text = rawText.trim();
    if (!text || busy) return;
    setError("");
    const userTurn = { role: "user", text };
    const nextHistory = [...messages, userTurn];
    setMessages(nextHistory);
    setInput("");
    setBusy(true);
    setPendingText("");
    setPendingStatus("Đang gửi tới Robot pipeline…");

    const controller = new AbortController();
    abortRef.current = controller;

    try {
      let streamed = "";
      const res = await streamRobotReply(
        nextHistory,
        delta => {
          streamed += delta;
          setPendingText(streamed);
          setPendingStatus("");
        },
        controller.signal,
        status => setPendingStatus(status)
      );
      setMessages([
        ...nextHistory,
        {
          role: "assistant",
          text: res.text,
          actions: res.actions ?? [],
          elapsedMs: res.elapsedMs
        }
      ]);
      setPendingText("");
      setPendingStatus("");
      const willSpeak = robotSpeak && Boolean(res.text) && capabilities?.ttsAvailable !== false;
      executeRobotActions(res.actions, { deferMusic: willSpeak });
      if (willSpeak) {
        playRobotSpeech(res.text, { onDone: flushPendingMusic });
      }
    } catch (err) {
      if (err?.name !== "AbortError") {
        setError(err?.message || "Không kết nối được Robot endpoint.");
      }
    } finally {
      setBusy(false);
      if (abortRef.current === controller) abortRef.current = null;
    }
  }

  function flushPendingMusic() {
    if (pendingMusicRef.current) {
      setRobotMusicMode("audio");
      setRobotMusic(pendingMusicRef.current);
      pendingMusicRef.current = null;
    }
  }

  function addRobotReminder(label, totalSeconds) {
    const cleanLabel = String(label ?? "").trim() || "Nhắc nhở";
    const sec = Math.max(5, Math.min(86400, Math.round(Number(totalSeconds) || 60)));
    const id = typeof crypto !== "undefined" && crypto.randomUUID ? crypto.randomUUID() : `rem-${Date.now()}-${Math.random()}`;
    setRobotReminders(prev => [
      ...prev,
      { id, label: cleanLabel, totalSeconds: sec, dueAt: Date.now() + sec * 1000, fired: false }
    ]);
  }

  function executeRobotActions(actions, { deferMusic = false } = {}) {
    if (!Array.isArray(actions) || actions.length === 0) return;
    for (const act of actions) {
      const p = act?.parameters ?? {};
      if (act.type === "play_music") {
        const track = {
          videoId: p.videoId || "",
          title: p.title || p.query || "Nhạc YouTube",
          query: p.query || "",
          artist: p.artist || "",
          youtubeUrl: p.youtubeUrl || (p.query ? `https://www.youtube.com/results?search_query=${encodeURIComponent(p.query)}` : "https://www.youtube.com")
        };
        if (deferMusic) {
          pendingMusicRef.current = track;
        } else {
          setRobotMusicMode("audio");
          setRobotMusic(track);
        }
      } else if (act.type === "stop_media") {
        pendingMusicRef.current = null;
        setRobotMusic(null);
      } else if (act.type === "set_reminder") {
        const sec = Number(p.afterSeconds) || (Number(p.afterMinutes) || 1) * 60;
        addRobotReminder(p.label || "Nhắc nhở", sec);
      } else if (act.type === "set_expression" && p.expression) {
        setRobotExpression(p.expression);
      }
    }
  }

  function stopRobotSpeech() {
    ttsAbortRef.current?.abort();
    ttsAbortRef.current = null;
    if (robotAudioRef.current) {
      try {
        robotAudioRef.current.pause();
        if (robotAudioRef.current.src?.startsWith("blob:")) URL.revokeObjectURL(robotAudioRef.current.src);
        robotAudioRef.current.removeAttribute("src");
      } catch { /* Ignore audio stop errors. */ }
    }
    setRobotSpeaking(false);
  }

  async function playRobotSpeech(text, { onDone } = {}) {
    const clean = stripMarkdownForSpeech(text);
    if (!clean) { onDone?.(); return; }
    stopRobotSpeech();
    const ac = new AbortController();
    ttsAbortRef.current = ac;
    setRobotSpeaking(true);
    if (robotVoiceRef.current) setRobotVoicePhase("speaking");
    try {
      const blob = await synthesizeSpeech(clean, { language: "vi", signal: ac.signal });
      const url = URL.createObjectURL(blob);
      const audio = robotAudioRef.current ?? new Audio();
      robotAudioRef.current = audio;
      audio.src = url;
      audio.onended = () => {
        URL.revokeObjectURL(url);
        setRobotSpeaking(false);
        if (robotVoiceRef.current) setRobotVoicePhase("listening");
        onDone?.();
      };
      audio.onerror = () => {
        URL.revokeObjectURL(url);
        setRobotSpeaking(false);
        if (robotVoiceRef.current) setRobotVoicePhase("listening");
        onDone?.();
      };
      await audio.play();
    } catch (err) {
      if (err?.name !== "AbortError") setError(err?.message || "Không phát được giọng nói Robot.");
      setRobotSpeaking(false);
      if (robotVoiceRef.current) setRobotVoicePhase("listening");
      onDone?.();
    }
  }

  function stopRobotVoiceMode() {
    robotVoiceRef.current = false;
    robotVoiceMutedRef.current = false;
    setRobotVoiceOpen(false);
    setRobotVoiceMuted(false);
    setRobotVoicePhase("listening");
    robotVoiceLevelRef.current = 0;
    setRobotVoiceCaption({ user: "", assistant: "" });
    robotVoiceSeqRef.current += 1;
    robotVoiceSttAbortRef.current?.abort();
    robotVoiceSttAbortRef.current = null;
    if (robotVoiceVadRef.current) {
      clearInterval(robotVoiceVadRef.current);
      robotVoiceVadRef.current = null;
    }
    try {
      if (robotVoiceRecRef.current?.state === "recording") robotVoiceRecRef.current.stop();
    } catch { /* Ignore stop errors. */ }
    robotVoiceRecRef.current = null;
    if (robotVoiceStreamRef.current) {
      robotVoiceStreamRef.current.getTracks().forEach(t => t.stop());
      robotVoiceStreamRef.current = null;
    }
    if (robotVoiceCtxRef.current) {
      robotVoiceCtxRef.current.close().catch(() => {});
      robotVoiceCtxRef.current = null;
    }
    stopRobotSpeech();
    abortRef.current?.abort();
  }

  async function runRobotVoiceTurn(spokenText) {
    const trimmed = String(spokenText ?? "").trim();
    if (!trimmed || !robotVoiceRef.current) return;
    abortRef.current?.abort();
    const nextHistory = [...robotMessagesRef.current, { role: "user", text: trimmed }];
    setMessages(nextHistory);
    setRobotVoicePhase("thinking");
    setRobotVoiceCaption({ user: trimmed, assistant: "" });

    const controller = new AbortController();
    abortRef.current = controller;
    try {
      let streamed = "";
      const res = await streamRobotReply(
        nextHistory,
        delta => {
          streamed += delta;
          setRobotVoiceCaption({ user: trimmed, assistant: streamed });
        },
        controller.signal
      );
      if (controller.signal.aborted || !robotVoiceRef.current) return;
      setMessages([
        ...nextHistory,
        { role: "assistant", text: res.text, actions: res.actions ?? [], elapsedMs: res.elapsedMs }
      ]);
      setRobotVoiceCaption({ user: trimmed, assistant: res.text });
      const willSpeak = Boolean(res.text) && capabilities?.ttsAvailable !== false;
      executeRobotActions(res.actions, { deferMusic: willSpeak });
      if (willSpeak) {
        await playRobotSpeech(res.text, { onDone: flushPendingMusic });
      } else {
        setRobotVoicePhase("listening");
      }
    } catch (err) {
      if (err?.name !== "AbortError" && robotVoiceRef.current) {
        setError(err?.message || "Không kết nối được Robot endpoint.");
        setRobotVoicePhase("listening");
      }
    } finally {
      if (abortRef.current === controller) abortRef.current = null;
    }
  }

  async function startRobotVoiceMode() {
    if (robotVoiceRef.current) return;
    warmupVoiceEngine();
    if (!navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === "undefined") {
      setError("Trình duyệt chưa hỗ trợ ghi âm micro.");
      return;
    }
    if (!robotAudioRef.current) robotAudioRef.current = new Audio();
    try {
      robotAudioRef.current.src = "data:audio/wav;base64,UklGRigAAABXQVZFZm10IBIAAAABAAEARKwAAIhYAQACABAAAABkYXRhAgAAAAEA";
      robotAudioRef.current.play().then(() => robotAudioRef.current?.pause()).catch(() => {});
    } catch { /* Ignore unlock errors. */ }

    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    const ctx = AudioCtx ? new AudioCtx() : null;
    if (ctx) {
      robotVoiceCtxRef.current = ctx;
      if (ctx.state === "suspended") ctx.resume().catch(() => {});
    }

    try {
      const stream = await navigator.mediaDevices.getUserMedia({
        audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true }
      });
      robotVoiceStreamRef.current = stream;
      robotVoiceRef.current = true;
      robotVoiceMutedRef.current = false;
      setRobotVoiceMuted(false);
      setRobotVoicePhase("listening");
      setRobotVoiceCaption({ user: "", assistant: "" });
      setRobotVoiceOpen(true);

      if (!ctx) throw new Error("AudioContext unavailable");
      if (ctx.state === "suspended") ctx.resume().catch(() => {});
      const src = ctx.createMediaStreamSource(stream);
      const analyser = ctx.createAnalyser();
      analyser.fftSize = 1024;
      src.connect(analyser);
      const samples = new Float32Array(analyser.fftSize);
      const mimeType = ["audio/webm;codecs=opus", "audio/webm", "audio/mp4"].find(t => MediaRecorder.isTypeSupported(t));

      let speechTicks = 0;
      let isCapturing = false;
      let speechStartAt = 0;
      let lastVoiceAt = 0;
      let activeTicks = 0;
      let noiseFloor = 0.008;

      const startCapture = () => {
        if (isCapturing || !robotVoiceRef.current) return;
        isCapturing = true;
        speechStartAt = performance.now();
        lastVoiceAt = speechStartAt;
        activeTicks = speechTicks;
        const turnSeq = ++robotVoiceSeqRef.current;
        robotVoiceSttAbortRef.current?.abort();
        stopRobotSpeech();
        abortRef.current?.abort();
        const chunks = [];
        const rec = mimeType ? new MediaRecorder(stream, { mimeType }) : new MediaRecorder(stream);
        robotVoiceRecRef.current = rec;
        rec.ondataavailable = ev => { if (ev.data?.size > 0) chunks.push(ev.data); };
        rec.onstop = async () => {
          const okTicks = activeTicks >= 2;
          isCapturing = false;
          if (!robotVoiceRef.current || turnSeq !== robotVoiceSeqRef.current) return;
          const type = rec.mimeType || "audio/webm";
          const ext = type.includes("mp4") ? "m4a" : type.includes("ogg") ? "ogg" : "webm";
          const blob = new Blob(chunks, { type });
          if (!okTicks || blob.size < 800) {
            setRobotVoicePhase("listening");
            return;
          }
          const sttAc = new AbortController();
          robotVoiceSttAbortRef.current = sttAc;
          setRobotVoicePhase("thinking");
          try {
            const file = new File([blob], `robot-voice-${Date.now()}.${ext}`, { type });
            const res = await transcribeAudio(file, { language: "vi", signal: sttAc.signal });
            if (!robotVoiceRef.current || turnSeq !== robotVoiceSeqRef.current) return;
            const spoken = (res.text ?? "").trim();
            if (spoken) await runRobotVoiceTurn(spoken);
            else setRobotVoicePhase("listening");
          } catch (err) {
            if (err?.name !== "AbortError" && robotVoiceRef.current) {
              setRobotVoicePhase("listening");
            }
          } finally {
            if (robotVoiceSttAbortRef.current === sttAc) robotVoiceSttAbortRef.current = null;
          }
        };
        rec.start(100);
        setRobotVoicePhase("recording");
      };

      robotVoiceVadRef.current = setInterval(() => {
        if (!robotVoiceRef.current) return;
        if (robotVoiceMutedRef.current) {
          robotVoiceLevelRef.current = 0;
          return;
        }
        if (ctx.state === "suspended") {
          ctx.resume().catch(() => {});
        }
        analyser.getFloatTimeDomainData(samples);
        let sum = 0;
        for (let i = 0; i < samples.length; i += 1) sum += samples[i] * samples[i];
        const rms = Math.sqrt(sum / samples.length);
        const playing = Boolean(robotAudioRef.current && !robotAudioRef.current.paused);
        const aiBusy = playing || Boolean(abortRef.current) || Boolean(robotVoiceSttAbortRef.current);
        robotVoiceLevelRef.current = playing ? 0.6 : Math.min(1, rms * 10);
        if (!isCapturing && !playing && !aiBusy && rms < 0.03) {
          noiseFloor = Math.max(0.004, Math.min(0.02, noiseFloor * 0.92 + rms * 0.08));
        }
        const listenThreshold = Math.max(0.014, Math.min(0.032, noiseFloor * 2.4));
        const threshold = playing
          ? Math.max(0.072, listenThreshold * 3.2)
          : aiBusy
            ? Math.max(0.055, listenThreshold * 2.5)
            : listenThreshold;
        const needed = (playing || aiBusy) ? 5 : 2;

        if (rms > threshold) {
          speechTicks += 1;
          lastVoiceAt = performance.now();
          if (isCapturing) activeTicks += 1;
          if (speechTicks >= needed) {
            if (aiBusy) {
              stopRobotSpeech();
              abortRef.current?.abort();
            }
            if (!isCapturing) startCapture();
          }
        } else {
          speechTicks = 0;
          if (isCapturing) {
            const now = performance.now();
            if (now - lastVoiceAt >= 750 && now - speechStartAt >= 320) {
              try {
                if (robotVoiceRecRef.current?.state === "recording") {
                  setRobotVoicePhase("thinking");
                  robotVoiceRecRef.current.stop();
                }
              } catch { isCapturing = false; }
            }
          }
        }
      }, 60);
    } catch {
      stopRobotVoiceMode();
      setError("Không mở được micro cho chế độ trò chuyện.");
    }
  }

  useEffect(() => () => stopRobotVoiceMode(), []);

  useEffect(() => {
    const hasPending = robotReminders.some(item => !item.fired);
    if (!hasPending) return undefined;
    const timer = setInterval(() => {
      const now = Date.now();
      setReminderNow(now);
      setRobotReminders(prev => {
        let changed = false;
        const firedLabels = [];
        const next = prev.map(item => {
          if (!item.fired && item.dueAt <= now) {
            changed = true;
            firedLabels.push({ id: item.id, label: item.label });
            return { ...item, fired: true };
          }
          return item;
        });
        if (changed && firedLabels.length > 0) {
          const latest = firedLabels[firedLabels.length - 1];
          setReminderAlert(latest);
          playChimeBell();
          if (robotSpeak || robotVoiceRef.current) {
            playRobotSpeech(`Đã đến giờ nhắc nhở: ${latest.label}`);
          }
        }
        return changed ? next : prev;
      });
    }, 1000);
    return () => clearInterval(timer);
  }, [robotReminders, robotSpeak]);

  async function toggleRobotMic() {
    if (robotRecording) {
      robotRecorderRef.current?.stop();
      return;
    }
    stopRobotSpeech();
    warmupVoiceEngine();
    if (!navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === "undefined") {
      setError("Trình duyệt chưa hỗ trợ ghi âm micro.");
      return;
    }
    try {
      const stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true } });
      const mimeType = ["audio/webm;codecs=opus", "audio/webm", "audio/mp4"].find(t => MediaRecorder.isTypeSupported(t));
      const rec = mimeType ? new MediaRecorder(stream, { mimeType }) : new MediaRecorder(stream);
      const chunks = [];
      robotRecorderRef.current = rec;
      rec.ondataavailable = ev => { if (ev.data?.size > 0) chunks.push(ev.data); };
      rec.onstop = async () => {
        stream.getTracks().forEach(t => t.stop());
        robotRecorderRef.current = null;
        setRobotRecording(false);
        const type = rec.mimeType || "audio/webm";
        const ext = type.includes("mp4") ? "m4a" : type.includes("ogg") ? "ogg" : "webm";
        const blob = new Blob(chunks, { type });
        if (blob.size < 1500) return;
        setPendingStatus("Đang nhận diện giọng nói…");
        try {
          const file = new File([blob], `robot-${Date.now()}.${ext}`, { type });
          const res = await transcribeAudio(file, { language: "vi" });
          const spoken = (res.text ?? "").trim();
          if (spoken) await sendRobotCommand(spoken);
        } catch (err) {
          setError(err?.message || "Lỗi nhận diện giọng nói.");
        }
      };
      rec.start();
      setRobotRecording(true);
    } catch {
      setError("Không mở được micro.");
    }
  }

  return (
    <div className="manage-scroll">
      <div className="manage-container">
        <div className="manage-header-row">
          <div>
            <h2>Robot &amp; Hệ thống</h2>
            <p className="panel-muted">Thử nghiệm trợ lý Robot bằng giọng nói và quản lý tài khoản quản trị.</p>
          </div>
          <div className="panel-actions">
            {onOpenPlayground && (
              <button type="button" className="chip" onClick={onOpenPlayground}>
                ← Quay lại Chat
              </button>
            )}
          </div>
        </div>

        <div className="manage-grid-2">
          <section className="manage-card">
            <h3>Trạng thái Hệ thống</h3>
            <div className="cap-model">{capabilities?.model ?? "Đang kiểm tra…"}</div>
            <div className="cap-badges">
              <span className={`cap-badge${postgresConnected ? " ok" : ""}`}>
                Database: {postgresConnected ? "Đã kết nối" : "Chưa bật"}
              </span>
              <span className={`cap-badge${capabilities?.sttAvailable ? " ok" : ""}`}>
                STT: {capabilities?.sttAvailable ? capabilities.sttModel ?? "Sẵn sàng" : "Tắt"}
              </span>
              <span className={`cap-badge${capabilities?.ttsAvailable ? " ok" : ""}`}>
                TTS: {capabilities?.ttsAvailable ? capabilities.ttsModel ?? "Sẵn sàng" : "Tắt"}
              </span>
              <span className={`cap-badge${capabilities?.webSearchAvailable ? " ok" : ""}`}>
                Web Search: {capabilities?.webSearchAvailable ? "Bật" : "Tắt"}
              </span>
            </div>

            <div className="guard-pipeline-list">
              <div className="guard-pipeline-item">
                <strong>Bảo mật &amp; Giới hạn truy cập</strong>
                <p>
                  Đăng nhập Admin: <strong>{capabilities?.security?.adminAuthEnabled ? "Đã bật" : "Chưa bật"}</strong>
                  {" · "}
                  Rate Limit: <strong>
                    {capabilities?.security?.rateLimitEnabled
                      ? `${capabilities.security.chatPerMinutePerIp} req/phút/IP`
                      : "Tắt"}
                  </strong>
                </p>
              </div>
              <div className="guard-pipeline-item">
                <strong>Chế độ Robot (Voice)</strong>
                <p>Trả lời ngắn gọn bằng văn nói tự nhiên (tự bỏ Markdown/URL) để đọc qua loa mượt nhất.</p>
              </div>
            </div>
          </section>

          <section className="manage-card">
            <div className="manage-card-head">
              <div>
                <h3>Thử nghiệm Robot bằng giọng nói</h3>
                <p className="panel-muted">Nói hoặc nhập lệnh để nghe Robot phản hồi và xem lệnh điều khiển trả về.</p>
              </div>
              <div className="panel-actions">
                <button
                  type="button"
                  className="chip primary"
                  disabled={capabilities !== null && (!capabilities.sttAvailable || !capabilities.ttsAvailable)}
                  onClick={startRobotVoiceMode}
                >
                  Chế độ trò chuyện
                </button>
                <button
                  type="button"
                  className={`chip${robotSpeak ? " primary" : ""}`}
                  onClick={() => {
                    const next = !robotSpeak;
                    setRobotSpeak(next);
                    if (!next) stopRobotSpeech();
                  }}
                >
                  {robotSpeak ? "Loa TTS: Bật" : "Loa TTS: Tắt"}
                </button>
                {robotSpeaking && (
                  <button type="button" className="chip danger" onClick={stopRobotSpeech}>Dừng nói</button>
                )}
                <button type="button" className="chip" disabled={busy || messages.length === 0} onClick={() => { stopRobotSpeech(); setMessages([]); }}>
                  Xóa phiên test
                </button>
              </div>
            </div>

            <div className="presets">
              {ROBOT_SAMPLES.map(sample => (
                <button key={sample} type="button" className="chip" disabled={busy} onClick={() => sendRobotCommand(sample)}>
                  {sample}
                </button>
              ))}
              <span className="robot-expression-pill" title="Biểu cảm Robot">
                {EXPRESSION_LABELS[robotExpression] ?? robotExpression}
              </span>
            </div>

            {reminderAlert && (
              <div className="robot-reminder-alert" role="status">
                <span>🔔 <strong>Hết giờ nhắc nhở:</strong> {reminderAlert.label}</span>
                <button type="button" className="chip" onClick={() => setReminderAlert(null)}>Đã hiểu</button>
              </div>
            )}

            {robotMusic && (
              <div className="robot-music-card">
                <div className="robot-music-head">
                  <div className="robot-music-info">
                    <span className="robot-music-badge">
                      {robotMusicMode === "audio" ? "🎵 Audio (yt-dlp)" : "▶ Video YouTube"}
                    </span>
                    <strong>{robotMusic.title}</strong>
                  </div>
                  <div className="panel-actions">
                    {robotMusic.videoId && (
                      <button
                        type="button"
                        className="chip"
                        onClick={() => setRobotMusicMode(m => m === "audio" ? "video" : "audio")}
                      >
                        {robotMusicMode === "audio" ? "Xem video" : "Nghe audio"}
                      </button>
                    )}
                    {robotMusic.youtubeUrl && (
                      <a className="chip" href={robotMusic.youtubeUrl} target="_blank" rel="noreferrer">Mở YouTube</a>
                    )}
                    <button type="button" className="chip danger" onClick={() => setRobotMusic(null)}>Dừng nhạc</button>
                  </div>
                </div>
                {robotMusic.videoId ? (
                  robotMusicMode === "audio" ? (
                    <audio
                      key={`aud-${robotMusic.videoId}`}
                      className="robot-audio-player"
                      controls
                      autoPlay
                      src={`/api/robot/youtube-audio/${encodeURIComponent(robotMusic.videoId)}`}
                      onError={() => setRobotMusicMode("video")}
                    />
                  ) : (
                    <iframe
                      key={`vid-${robotMusic.videoId}`}
                      className="robot-yt-frame"
                      src={`https://www.youtube.com/embed/${robotMusic.videoId}?autoplay=1&rel=0`}
                      title={robotMusic.title}
                      allow="accelerometer; autoplay; clipboard-write; encrypted-media; gyroscope; picture-in-picture"
                      allowFullScreen
                    />
                  )
                ) : (
                  <p className="panel-muted">Chưa nhúng trực tiếp được video; bấm “Mở YouTube” để phát ngay.</p>
                )}
              </div>
            )}

            <div className="robot-reminders-panel">
              <div className="robot-reminders-head">
                <strong>⏰ Hẹn giờ nhắc nhở ({robotReminders.filter(r => !r.fired).length} đang chạy)</strong>
                <form
                  className="robot-reminder-quick"
                  onSubmit={e => {
                    e.preventDefault();
                    const mins = Number(quickRemMinutes);
                    if (!quickRemLabel.trim() || !Number.isFinite(mins) || mins <= 0) return;
                    addRobotReminder(quickRemLabel.trim(), Math.round(mins * 60));
                    setQuickRemLabel("");
                  }}
                >
                  <input
                    value={quickRemLabel}
                    maxLength={80}
                    placeholder="Nội dung nhắc (VD: Uống nước)"
                    onChange={e => setQuickRemLabel(e.target.value)}
                  />
                  <input
                    type="number"
                    min="0.1"
                    max="1440"
                    step="any"
                    value={quickRemMinutes}
                    onChange={e => setQuickRemMinutes(e.target.value)}
                    title="Số phút"
                    style={{ width: 68 }}
                  />
                  <span className="panel-muted">phút</span>
                  <button type="submit" className="chip primary" disabled={!quickRemLabel.trim()}>+ Hẹn</button>
                </form>
              </div>
              {robotReminders.length > 0 && (
                <div className="robot-reminders-list">
                  {robotReminders.map(rem => {
                    const leftSec = Math.max(0, Math.ceil((rem.dueAt - reminderNow) / 1000));
                    return (
                      <span key={rem.id} className={`robot-reminder-chip${rem.fired ? " fired" : ""}`}>
                        <span>{rem.fired ? "✅" : "⏳"} <strong>{rem.label}</strong></span>
                        <span className="robot-reminder-time">{rem.fired ? "Đã nhắc" : formatCountdown(leftSec)}</span>
                        <button
                          type="button"
                          className="robot-reminder-del"
                          title="Xóa"
                          onClick={() => setRobotReminders(prev => prev.filter(x => x.id !== rem.id))}
                        >
                          ×
                        </button>
                      </span>
                    );
                  })}
                </div>
              )}
            </div>

            <div className="robot-chat-box">
              {messages.length === 0 && !busy && (
                <p className="panel-muted">Chọn 1 lệnh mẫu bên trên hoặc nhập câu nói để kiểm tra Robot pipeline.</p>
              )}
              {messages.map((msg, idx) => (
                <div key={idx} className={`robot-turn ${msg.role}`}>
                  <div className="robot-turn-role">{msg.role === "user" ? "Người dùng" : "Robot TTS"}</div>
                  <div className="robot-turn-text">{msg.text}</div>
                  {msg.actions?.length > 0 && (
                    <div className="robot-actions">
                      {msg.actions.map((act, aIdx) => (
                        <span className="action-chip" key={aIdx}>
                          <strong>{act.type}</strong>
                          <code>{JSON.stringify(act.parameters)}</code>
                        </span>
                      ))}
                    </div>
                  )}
                </div>
              ))}
              {busy && (
                <div className="robot-turn assistant">
                  <div className="robot-turn-role">Robot TTS</div>
                  <div className="robot-turn-text">{pendingText || pendingStatus || "Đang xử lý…"}</div>
                </div>
              )}
            </div>

            {error && <p className="panel-error" role="alert">{error}</p>}

            <form className="robot-compose" onSubmit={e => { e.preventDefault(); sendRobotCommand(input); }}>
              <input
                value={input}
                maxLength={400}
                placeholder="Nhập câu lệnh cho Robot (VD: mở nhạc nhẹ, hẹn giờ 5 phút)…"
                onChange={e => setInput(e.target.value)}
              />
              <button
                type="button"
                className={`chip${robotRecording ? " danger" : ""}`}
                disabled={busy || (capabilities !== null && !capabilities.sttAvailable)}
                onClick={toggleRobotMic}
              >
                {robotRecording ? "Dừng mic" : "Nói mic"}
              </button>
              {busy ? (
                <button type="button" className="chip" onClick={() => abortRef.current?.abort()}>Dừng</button>
              ) : (
                <button type="submit" className="chip primary" disabled={!input.trim()}>Gửi lệnh</button>
              )}
            </form>
          </section>
        </div>

        <section className="manage-card">
          <div className="manage-card-head">
            <div>
              <h3>Tài khoản quản trị</h3>
              <p className="panel-muted">
                Phân quyền Super Admin (toàn hệ thống) hoặc Shop Owner (chỉ quản lý các shop được cấp).
              </p>
            </div>
            {canManageUsers && users.length > 0 && (
              <button type="button" className="chip primary" onClick={() => { setCreating(v => !v); setUserError(""); }}>
                {creating ? "Đóng form" : "+ Thêm tài khoản Admin"}
              </button>
            )}
          </div>

          {userError && <p className="panel-error" role="alert">{userError}</p>}
          {userNote && <p className="panel-note" role="status">{userNote}</p>}

          {!postgresConnected ? (
            <p className="panel-muted">Cần kết nối PostgreSQL để lưu và quản lý nhiều tài khoản Admin.</p>
          ) : !canManageUsers ? (
            <p className="panel-muted">
              Bạn đang đăng nhập với quyền <strong>shop_owner</strong> (quản lý shop: {(adminSession?.user?.siteKeys ?? []).join(", ") || "chưa cấp"}). Chỉ Super Admin mới quản lý được tài khoản.
            </p>
          ) : users.length === 0 ? (
            <form className="manage-field" onSubmit={handleBootstrap}>
              <p className="panel-muted">Chưa có tài khoản nào trong `admin_users`. Tạo <strong>Super Admin đầu tiên</strong> để khóa Studio bằng mật khẩu:</p>
              <div className="manage-form-grid">
                <div>
                  <label htmlFor="adm-boot-user">Tên đăng nhập</label>
                  <input id="adm-boot-user" required minLength={3} maxLength={63} value={formUsername}
                    placeholder="admin" onChange={e => setFormUsername(e.target.value)} />
                </div>
                <div>
                  <label htmlFor="adm-boot-name">Tên hiển thị</label>
                  <input id="adm-boot-name" maxLength={120} value={formDisplayName}
                    placeholder="Quản trị viên" onChange={e => setFormDisplayName(e.target.value)} />
                </div>
                <div>
                  <label htmlFor="adm-boot-pass">Mật khẩu (tối thiểu 6 ký tự)</label>
                  <input id="adm-boot-pass" type="password" required minLength={6} value={formPassword}
                    placeholder="••••••••" onChange={e => setFormPassword(e.target.value)} />
                </div>
              </div>
              <div className="panel-actions">
                <button type="submit" className="chip primary" disabled={usersBusy}>Tạo Super Admin đầu tiên</button>
              </div>
            </form>
          ) : (
            <>
              {creating && (
                <form className="shop-inline-form" onSubmit={handleCreateUser}>
                  <div className="manage-form-grid">
                    <div>
                      <label htmlFor="adm-new-user">Tên đăng nhập</label>
                      <input id="adm-new-user" required minLength={3} maxLength={63} value={formUsername}
                        placeholder="nv-knott" onChange={e => setFormUsername(e.target.value)} />
                    </div>
                    <div>
                      <label htmlFor="adm-new-name">Tên hiển thị</label>
                      <input id="adm-new-name" maxLength={120} value={formDisplayName}
                        placeholder="Chủ shop The Knott" onChange={e => setFormDisplayName(e.target.value)} />
                    </div>
                    <div>
                      <label htmlFor="adm-new-pass">Mật khẩu (tối thiểu 6 ký tự)</label>
                      <input id="adm-new-pass" type="password" required minLength={6} value={formPassword}
                        placeholder="••••••••" onChange={e => setFormPassword(e.target.value)} />
                    </div>
                    <div>
                      <label htmlFor="adm-new-role">Vai trò</label>
                      <select id="adm-new-role" value={formRole} onChange={e => setFormRole(e.target.value)}>
                        <option value="shop_owner">shop_owner (Chỉ sửa shop được gán)</option>
                        <option value="super_admin">super_admin (Toàn hệ thống)</option>
                      </select>
                    </div>
                  </div>
                  {formRole === "shop_owner" && shops.length > 0 && (
                    <div className="manage-field">
                      <label>Gán quyền quản lý các Shop:</label>
                      <div className="shop-attr-chips">
                        {shops.map(shop => {
                          const checked = formSiteKeys.includes(shop.siteKey);
                          function flushPendingMusic() {
    if (pendingMusicRef.current) {
      setRobotMusicMode("audio");
      setRobotMusic(pendingMusicRef.current);
      pendingMusicRef.current = null;
    }
  }

  function addRobotReminder(label, totalSeconds) {
    const cleanLabel = String(label ?? "").trim() || "Nhắc nhở";
    const sec = Math.max(5, Math.min(86400, Math.round(Number(totalSeconds) || 60)));
    const id = typeof crypto !== "undefined" && crypto.randomUUID ? crypto.randomUUID() : `rem-${Date.now()}-${Math.random()}`;
    setRobotReminders(prev => [
      ...prev,
      { id, label: cleanLabel, totalSeconds: sec, dueAt: Date.now() + sec * 1000, fired: false }
    ]);
  }

  function executeRobotActions(actions, { deferMusic = false } = {}) {
    if (!Array.isArray(actions) || actions.length === 0) return;
    for (const act of actions) {
      const p = act?.parameters ?? {};
      if (act.type === "play_music") {
        const track = {
          videoId: p.videoId || "",
          title: p.title || p.query || "Nhạc YouTube",
          query: p.query || "",
          artist: p.artist || "",
          youtubeUrl: p.youtubeUrl || (p.query ? `https://www.youtube.com/results?search_query=${encodeURIComponent(p.query)}` : "https://www.youtube.com")
        };
        if (deferMusic) {
          pendingMusicRef.current = track;
        } else {
          setRobotMusicMode("audio");
          setRobotMusic(track);
        }
      } else if (act.type === "stop_media") {
        pendingMusicRef.current = null;
        setRobotMusic(null);
      } else if (act.type === "set_reminder") {
        const sec = Number(p.afterSeconds) || (Number(p.afterMinutes) || 1) * 60;
        addRobotReminder(p.label || "Nhắc nhở", sec);
      } else if (act.type === "set_expression" && p.expression) {
        setRobotExpression(p.expression);
      }
    }
  }

  function stopRobotSpeech() {
    ttsAbortRef.current?.abort();
    ttsAbortRef.current = null;
    if (robotAudioRef.current) {
      try {
        robotAudioRef.current.pause();
        if (robotAudioRef.current.src?.startsWith("blob:")) URL.revokeObjectURL(robotAudioRef.current.src);
        robotAudioRef.current.removeAttribute("src");
      } catch { /* Ignore audio stop errors. */ }
    }
    setRobotSpeaking(false);
  }

  async function playRobotSpeech(text, { onDone } = {}) {
    const clean = stripMarkdownForSpeech(text);
    if (!clean) { onDone?.(); return; }
    stopRobotSpeech();
    const ac = new AbortController();
    ttsAbortRef.current = ac;
    setRobotSpeaking(true);
    if (robotVoiceRef.current) setRobotVoicePhase("speaking");
    try {
      const blob = await synthesizeSpeech(clean, { language: "vi", signal: ac.signal });
      const url = URL.createObjectURL(blob);
      const audio = robotAudioRef.current ?? new Audio();
      robotAudioRef.current = audio;
      audio.src = url;
      audio.onended = () => {
        URL.revokeObjectURL(url);
        setRobotSpeaking(false);
        if (robotVoiceRef.current) setRobotVoicePhase("listening");
        onDone?.();
      };
      audio.onerror = () => {
        URL.revokeObjectURL(url);
        setRobotSpeaking(false);
        if (robotVoiceRef.current) setRobotVoicePhase("listening");
        onDone?.();
      };
      await audio.play();
    } catch (err) {
      if (err?.name !== "AbortError") setError(err?.message || "Không phát được giọng nói Robot.");
      setRobotSpeaking(false);
      if (robotVoiceRef.current) setRobotVoicePhase("listening");
      onDone?.();
    }
  }

  function stopRobotVoiceMode() {
    robotVoiceRef.current = false;
    robotVoiceMutedRef.current = false;
    setRobotVoiceOpen(false);
    setRobotVoiceMuted(false);
    setRobotVoicePhase("listening");
    robotVoiceLevelRef.current = 0;
    setRobotVoiceCaption({ user: "", assistant: "" });
    robotVoiceSeqRef.current += 1;
    robotVoiceSttAbortRef.current?.abort();
    robotVoiceSttAbortRef.current = null;
    if (robotVoiceVadRef.current) {
      clearInterval(robotVoiceVadRef.current);
      robotVoiceVadRef.current = null;
    }
    try {
      if (robotVoiceRecRef.current?.state === "recording") robotVoiceRecRef.current.stop();
    } catch { /* Ignore stop errors. */ }
    robotVoiceRecRef.current = null;
    if (robotVoiceStreamRef.current) {
      robotVoiceStreamRef.current.getTracks().forEach(t => t.stop());
      robotVoiceStreamRef.current = null;
    }
    if (robotVoiceCtxRef.current) {
      robotVoiceCtxRef.current.close().catch(() => {});
      robotVoiceCtxRef.current = null;
    }
    stopRobotSpeech();
    abortRef.current?.abort();
  }

  async function runRobotVoiceTurn(spokenText) {
    const trimmed = String(spokenText ?? "").trim();
    if (!trimmed || !robotVoiceRef.current) return;
    abortRef.current?.abort();
    const nextHistory = [...robotMessagesRef.current, { role: "user", text: trimmed }];
    setMessages(nextHistory);
    setRobotVoicePhase("thinking");
    setRobotVoiceCaption({ user: trimmed, assistant: "" });

    const controller = new AbortController();
    abortRef.current = controller;
    try {
      let streamed = "";
      const res = await streamRobotReply(
        nextHistory,
        delta => {
          streamed += delta;
          setRobotVoiceCaption({ user: trimmed, assistant: streamed });
        },
        controller.signal
      );
      if (controller.signal.aborted || !robotVoiceRef.current) return;
      setMessages([
        ...nextHistory,
        { role: "assistant", text: res.text, actions: res.actions ?? [], elapsedMs: res.elapsedMs }
      ]);
      setRobotVoiceCaption({ user: trimmed, assistant: res.text });
      const willSpeak = Boolean(res.text) && capabilities?.ttsAvailable !== false;
      executeRobotActions(res.actions, { deferMusic: willSpeak });
      if (willSpeak) {
        await playRobotSpeech(res.text, { onDone: flushPendingMusic });
      } else {
        setRobotVoicePhase("listening");
      }
    } catch (err) {
      if (err?.name !== "AbortError" && robotVoiceRef.current) {
        setError(err?.message || "Không kết nối được Robot endpoint.");
        setRobotVoicePhase("listening");
      }
    } finally {
      if (abortRef.current === controller) abortRef.current = null;
    }
  }

  async function startRobotVoiceMode() {
    if (robotVoiceRef.current) return;
    warmupVoiceEngine();
    if (!navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === "undefined") {
      setError("Trình duyệt chưa hỗ trợ ghi âm micro.");
      return;
    }
    if (!robotAudioRef.current) robotAudioRef.current = new Audio();
    try {
      robotAudioRef.current.src = "data:audio/wav;base64,UklGRigAAABXQVZFZm10IBIAAAABAAEARKwAAIhYAQACABAAAABkYXRhAgAAAAEA";
      robotAudioRef.current.play().then(() => robotAudioRef.current?.pause()).catch(() => {});
    } catch { /* Ignore unlock errors. */ }

    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    const ctx = AudioCtx ? new AudioCtx() : null;
    if (ctx) {
      robotVoiceCtxRef.current = ctx;
      if (ctx.state === "suspended") ctx.resume().catch(() => {});
    }

    try {
      const stream = await navigator.mediaDevices.getUserMedia({
        audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true }
      });
      robotVoiceStreamRef.current = stream;
      robotVoiceRef.current = true;
      robotVoiceMutedRef.current = false;
      setRobotVoiceMuted(false);
      setRobotVoicePhase("listening");
      setRobotVoiceCaption({ user: "", assistant: "" });
      setRobotVoiceOpen(true);

      if (!ctx) throw new Error("AudioContext unavailable");
      if (ctx.state === "suspended") ctx.resume().catch(() => {});
      const src = ctx.createMediaStreamSource(stream);
      const analyser = ctx.createAnalyser();
      analyser.fftSize = 1024;
      src.connect(analyser);
      const samples = new Float32Array(analyser.fftSize);
      const mimeType = ["audio/webm;codecs=opus", "audio/webm", "audio/mp4"].find(t => MediaRecorder.isTypeSupported(t));

      let speechTicks = 0;
      let isCapturing = false;
      let speechStartAt = 0;
      let lastVoiceAt = 0;
      let activeTicks = 0;
      let noiseFloor = 0.008;

      const startCapture = () => {
        if (isCapturing || !robotVoiceRef.current) return;
        isCapturing = true;
        speechStartAt = performance.now();
        lastVoiceAt = speechStartAt;
        activeTicks = speechTicks;
        const turnSeq = ++robotVoiceSeqRef.current;
        robotVoiceSttAbortRef.current?.abort();
        stopRobotSpeech();
        abortRef.current?.abort();
        const chunks = [];
        const rec = mimeType ? new MediaRecorder(stream, { mimeType }) : new MediaRecorder(stream);
        robotVoiceRecRef.current = rec;
        rec.ondataavailable = ev => { if (ev.data?.size > 0) chunks.push(ev.data); };
        rec.onstop = async () => {
          const okTicks = activeTicks >= 2;
          isCapturing = false;
          if (!robotVoiceRef.current || turnSeq !== robotVoiceSeqRef.current) return;
          const type = rec.mimeType || "audio/webm";
          const ext = type.includes("mp4") ? "m4a" : type.includes("ogg") ? "ogg" : "webm";
          const blob = new Blob(chunks, { type });
          if (!okTicks || blob.size < 800) {
            setRobotVoicePhase("listening");
            return;
          }
          const sttAc = new AbortController();
          robotVoiceSttAbortRef.current = sttAc;
          setRobotVoicePhase("thinking");
          try {
            const file = new File([blob], `robot-voice-${Date.now()}.${ext}`, { type });
            const res = await transcribeAudio(file, { language: "vi", signal: sttAc.signal });
            if (!robotVoiceRef.current || turnSeq !== robotVoiceSeqRef.current) return;
            const spoken = (res.text ?? "").trim();
            if (spoken) await runRobotVoiceTurn(spoken);
            else setRobotVoicePhase("listening");
          } catch (err) {
            if (err?.name !== "AbortError" && robotVoiceRef.current) {
              setRobotVoicePhase("listening");
            }
          } finally {
            if (robotVoiceSttAbortRef.current === sttAc) robotVoiceSttAbortRef.current = null;
          }
        };
        rec.start(100);
        setRobotVoicePhase("recording");
      };

      robotVoiceVadRef.current = setInterval(() => {
        if (!robotVoiceRef.current) return;
        if (robotVoiceMutedRef.current) {
          robotVoiceLevelRef.current = 0;
          return;
        }
        if (ctx.state === "suspended") {
          ctx.resume().catch(() => {});
        }
        analyser.getFloatTimeDomainData(samples);
        let sum = 0;
        for (let i = 0; i < samples.length; i += 1) sum += samples[i] * samples[i];
        const rms = Math.sqrt(sum / samples.length);
        const playing = Boolean(robotAudioRef.current && !robotAudioRef.current.paused);
        const aiBusy = playing || Boolean(abortRef.current) || Boolean(robotVoiceSttAbortRef.current);
        robotVoiceLevelRef.current = playing ? 0.6 : Math.min(1, rms * 10);
        if (!isCapturing && !playing && !aiBusy && rms < 0.03) {
          noiseFloor = Math.max(0.004, Math.min(0.02, noiseFloor * 0.92 + rms * 0.08));
        }
        const listenThreshold = Math.max(0.014, Math.min(0.032, noiseFloor * 2.4));
        const threshold = playing
          ? Math.max(0.072, listenThreshold * 3.2)
          : aiBusy
            ? Math.max(0.055, listenThreshold * 2.5)
            : listenThreshold;
        const needed = (playing || aiBusy) ? 5 : 2;

        if (rms > threshold) {
          speechTicks += 1;
          lastVoiceAt = performance.now();
          if (isCapturing) activeTicks += 1;
          if (speechTicks >= needed) {
            if (aiBusy) {
              stopRobotSpeech();
              abortRef.current?.abort();
            }
            if (!isCapturing) startCapture();
          }
        } else {
          speechTicks = 0;
          if (isCapturing) {
            const now = performance.now();
            if (now - lastVoiceAt >= 750 && now - speechStartAt >= 320) {
              try {
                if (robotVoiceRecRef.current?.state === "recording") {
                  setRobotVoicePhase("thinking");
                  robotVoiceRecRef.current.stop();
                }
              } catch { isCapturing = false; }
            }
          }
        }
      }, 60);
    } catch {
      stopRobotVoiceMode();
      setError("Không mở được micro cho chế độ trò chuyện.");
    }
  }

  useEffect(() => () => stopRobotVoiceMode(), []);

  useEffect(() => {
    const hasPending = robotReminders.some(item => !item.fired);
    if (!hasPending) return undefined;
    const timer = setInterval(() => {
      const now = Date.now();
      setReminderNow(now);
      setRobotReminders(prev => {
        let changed = false;
        const firedLabels = [];
        const next = prev.map(item => {
          if (!item.fired && item.dueAt <= now) {
            changed = true;
            firedLabels.push({ id: item.id, label: item.label });
            return { ...item, fired: true };
          }
          return item;
        });
        if (changed && firedLabels.length > 0) {
          const latest = firedLabels[firedLabels.length - 1];
          setReminderAlert(latest);
          playChimeBell();
          if (robotSpeak || robotVoiceRef.current) {
            playRobotSpeech(`Đã đến giờ nhắc nhở: ${latest.label}`);
          }
        }
        return changed ? next : prev;
      });
    }, 1000);
    return () => clearInterval(timer);
  }, [robotReminders, robotSpeak]);

  async function toggleRobotMic() {
    if (robotRecording) {
      robotRecorderRef.current?.stop();
      return;
    }
    stopRobotSpeech();
    warmupVoiceEngine();
    if (!navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === "undefined") {
      setError("Trình duyệt chưa hỗ trợ ghi âm micro.");
      return;
    }
    try {
      const stream = await navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true } });
      const mimeType = ["audio/webm;codecs=opus", "audio/webm", "audio/mp4"].find(t => MediaRecorder.isTypeSupported(t));
      const rec = mimeType ? new MediaRecorder(stream, { mimeType }) : new MediaRecorder(stream);
      const chunks = [];
      robotRecorderRef.current = rec;
      rec.ondataavailable = ev => { if (ev.data?.size > 0) chunks.push(ev.data); };
      rec.onstop = async () => {
        stream.getTracks().forEach(t => t.stop());
        robotRecorderRef.current = null;
        setRobotRecording(false);
        const type = rec.mimeType || "audio/webm";
        const ext = type.includes("mp4") ? "m4a" : type.includes("ogg") ? "ogg" : "webm";
        const blob = new Blob(chunks, { type });
        if (blob.size < 1500) return;
        setPendingStatus("Đang nhận diện giọng nói…");
        try {
          const file = new File([blob], `robot-${Date.now()}.${ext}`, { type });
          const res = await transcribeAudio(file, { language: "vi" });
          const spoken = (res.text ?? "").trim();
          if (spoken) await sendRobotCommand(spoken);
        } catch (err) {
          setError(err?.message || "Lỗi nhận diện giọng nói.");
        }
      };
      rec.start();
      setRobotRecording(true);
    } catch {
      setError("Không mở được micro.");
    }
  }

  return (
                            <button key={shop.siteKey} type="button" className="chip" aria-pressed={checked}
                              onClick={() => toggleSiteKey(shop.siteKey)}>
                              {shop.name} ({shop.siteKey})
                            </button>
                          );
                        })}
                      </div>
                    </div>
                  )}
                  <div className="panel-actions">
                    <button type="submit" className="chip primary" disabled={usersBusy}>Lưu tài khoản</button>
                    <button type="button" className="chip" onClick={() => setCreating(false)}>Hủy</button>
                  </div>
                </form>
              )}

              <div className="catalog-table-wrap">
                <table className="catalog-table">
                  <thead>
                    <tr>
                      <th>Tài khoản</th>
                      <th>Vai trò</th>
                      <th>Phạm vi Shop</th>
                      <th>Trạng thái</th>
                      <th>Thao tác</th>
                    </tr>
                  </thead>
                  <tbody>
                    {users.map(user => (
                      <tr key={user.id}>
                        <td>
                          <strong>{user.displayName}</strong>
                          <div><code>@{user.username}</code></div>
                        </td>
                        <td className="col-nowrap">
                          <span className={`cap-badge${user.role === "super_admin" ? " ok" : ""}`}>{user.role}</span>
                        </td>
                        <td>
                          {user.role === "super_admin"
                            ? <span className="table-muted">Toàn bộ hệ thống</span>
                            : user.siteKeys?.length > 0
                              ? <div className="shop-attr-chips">{user.siteKeys.map(k => <span className="cap-badge" key={k}>{k}</span>)}</div>
                              : <span className="table-muted">Chưa gán shop</span>}
                        </td>
                        <td className="col-nowrap">
                          <span className={`cap-badge${user.isActive ? " ok" : ""}`}>{user.isActive ? "Hoạt động" : "Đã khóa"}</span>
                        </td>
                        <td className="col-nowrap">
                          <div className="panel-actions">
                            <button type="button" className="chip" onClick={() => handleToggleActive(user)}>
                              {user.isActive ? "Khóa" : "Mở"}
                            </button>
                            <button type="button" className="chip" onClick={() => handleResetPassword(user)}>
                              Đổi MK
                            </button>
                            {adminSession?.user?.id !== user.id && (
                              <button type="button" className="chip danger" onClick={() => handleDeleteUser(user)}>
                                Xóa
                              </button>
                            )}
                          </div>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            </>
          )}
        </section>
      </div>
      <VoiceOrbOverlay
        open={robotVoiceOpen}
        phase={robotVoicePhase}
        levelRef={robotVoiceLevelRef}
        muted={robotVoiceMuted}
        title="Robot Voice"
        userText={robotVoiceCaption.user}
        assistantText={robotVoiceCaption.assistant}
        onToggleMute={() => {
          const next = !robotVoiceMutedRef.current;
          robotVoiceMutedRef.current = next;
          setRobotVoiceMuted(next);
        }}
        onInterrupt={() => {
          stopRobotSpeech();
          abortRef.current?.abort();
          setRobotVoicePhase("listening");
        }}
        onClose={stopRobotVoiceMode}
      />
    </div>
  );
}
