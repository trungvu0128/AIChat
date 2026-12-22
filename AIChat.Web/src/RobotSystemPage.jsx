import { useEffect, useRef, useState } from "react";
import {
  bootstrapAdmin,
  createAdminUser,
  deleteAdminUser,
  extractReadySpeechChunks,
  fetchAdminUsers,
  fetchShops,
  inferSpeechLanguage,
  prefetchYouTubeAudio,
  streamRobotReply,
  stripMarkdownForSpeech,
  synthesizeSpeech,
  transcribeAudio,
  updateAdminUser,
  warmupVoiceEngine
} from "./chat-api";
import VoiceOrbOverlay from "./VoiceOrbOverlay";
import VoicePickerModal from "./VoicePickerModal";
import VoiceSettingsFields from "./VoiceSettingsFields";
import {
  MUSIC_DUCK_LISTENING,
  MUSIC_DUCK_RECORDING,
  MUSIC_DUCK_SPEAKING,
  VOICE_CUE_ECHO_GRACE_MS,
  applyMusicDucking,
  buildYouTubeAudioUrl,
  canRetryYouTubeAudio,
  computeMusicDuckRatio,
  formatCountdown,
  formatReminderSpeech,
  isTypingTarget,
  loadRobotSttLanguage,
  loadRobotTtsModel,
  loadRobotWebSearch,
  loadSavedReminders,
  loadSkipVoicePicker,
  parseMusicAction,
  playAudioElementSrc,
  playChimeBell,
  playRecordingCue,
  recordUserMusicVolume,
  resetYouTubeRetryState,
  saveReminders,
  saveRobotSttLanguage,
  saveRobotTtsModel,
  saveRobotWebSearch,
  syncMusicMediaSession,
  unlockMediaElement,
  unlockMusicAudioContext
} from "./robot-helpers";
import {
  createGeminiLiveSession,
  loadGeminiLiveConfig,
  loadVoiceMode
} from "./gemini-live-client";
import {
  createVoiceSession,
  FULL_DUPLEX_MIC_CONSTRAINTS,
  preloadVoiceVad,
  PTT_MIC_CONSTRAINTS
} from "./voice-vad";

const ROBOT_SAMPLES = [
  "Mở bài nhạc Sơn Tùng M-TP trên YouTube",
  "Đặt nhắc nhở sau 10 giây uống nước",
  "Chào khách thân thiện kèm biểu cảm vui vẻ",
  "Dừng phát nhạc giúp mình"
];

const ROBOT_WEB_SAMPLES = [
  "Tin tức công nghệ mới nhất hôm nay",
  "Thời tiết Hà Nội hôm nay thế nào?"
];

function sourceHost(url) {
  try {
    return new URL(url).hostname.replace(/^www\./i, "");
  } catch {
    return "";
  }
}

function formatActionSummary(act) {
  const p = act?.parameters ?? {};
  switch (act?.type) {
    case "play_music":
      return p.title || p.query || "YouTube";
    case "set_reminder": {
      const sec = Number(p.afterSeconds);
      const timeNote = Number.isFinite(sec) && sec > 0 ? ` (${formatCountdown(sec)})` : "";
      return `${p.label || "Nhắc nhở"}${timeNote}`;
    }
    case "set_expression":
      return p.expression || "";
    default:
      return "";
  }
}

const EXPRESSION_LABELS = {
  neutral: "🙂 Bình thường",
  happy: "😊 Vui vẻ",
  thinking: "🤔 Đang nghĩ",
  curious: "🧐 Tò mò",
  listening: "🎧 Lắng nghe",
  sleepy: "😴 Buồn ngủ",
  excited: "🤩 Hào hứng"
};

export default function RobotSystemPage({ capabilities, adminSession, onSessionChanged, onOpenPlayground }) {
  const [messages, setMessages] = useState([]);
  const [input, setInput] = useState("");
  const [pendingText, setPendingText] = useState("");
  const [pendingStatus, setPendingStatus] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [robotSpeak, setRobotSpeak] = useState(true);
  const [robotWebSearch, setRobotWebSearch] = useState(() => loadRobotWebSearch());
  const [robotSttLanguage, setRobotSttLanguage] = useState(() => loadRobotSttLanguage());
  const [robotTtsModel, setRobotTtsModel] = useState(() => loadRobotTtsModel());
  const [robotRecording, setRobotRecording] = useState(false);
  const [robotMicStarting, setRobotMicStarting] = useState(false);
  const [robotPttDucking, setRobotPttDucking] = useState(false);
  const [robotTranscribing, setRobotTranscribing] = useState(false);
  const [robotSpeaking, setRobotSpeaking] = useState(false);
  const [robotVoiceOpen, setRobotVoiceOpen] = useState(false);
  const [robotVoicePickerOpen, setRobotVoicePickerOpen] = useState(false);
  const [robotVoicePhase, setRobotVoicePhase] = useState("listening");
  const [robotVoiceMode, setRobotVoiceMode] = useState(() => loadVoiceMode());
  const [robotLiveConfig, setRobotLiveConfig] = useState(() => loadGeminiLiveConfig());
  const [robotVoiceStatus, setRobotVoiceStatus] = useState("");
  const robotVoiceLevelRef = useRef(0);
  const [robotVoiceMuted, setRobotVoiceMuted] = useState(false);
  const [robotVoiceCaption, setRobotVoiceCaption] = useState({ user: "", assistant: "" });
  const [robotVoiceSources, setRobotVoiceSources] = useState([]);
  const [robotMusic, setRobotMusic] = useState(null);
  const [robotMusicQueue, setRobotMusicQueue] = useState([]);
  const [robotMusicIndex, setRobotMusicIndex] = useState(0);
  const [robotMusicNote, setRobotMusicNote] = useState("");
  const [robotMusicState, setRobotMusicState] = useState("loading");
  const [robotMusicTime, setRobotMusicTime] = useState({ current: 0, duration: 0 });
  const [robotReminders, setRobotReminders] = useState(() => loadSavedReminders());
  const [reminderNow, setReminderNow] = useState(() => Date.now());
  const [reminderAlert, setReminderAlert] = useState(null);
  const [robotExpression, setRobotExpression] = useState("neutral");
  const [quickRemLabel, setQuickRemLabel] = useState("");
  const [quickRemMinutes, setQuickRemMinutes] = useState("5");
  const abortRef = useRef(null);
  const robotMusicQueueRef = useRef([]);
  const robotMusicIndexRef = useRef(0);
  const robotMusicRetryRef = useRef({ videoId: "", attempts: 0, lastRetryAt: 0 });
  const robotMusicAutoSkipRef = useRef(0);
  const robotMusicRetryTimerRef = useRef(null);
  const robotAudioPlayerRef = useRef(null);
  const robotMusicBaseVolRef = useRef(1);
  const robotMusicDuckRatioRef = useRef(1);
  const robotMusicPausedRef = useRef(false);
  const pttActiveRef = useRef(false);
  const pttTempUnmuteRef = useRef(false);
  const robotRecorderRef = useRef(null);
  const robotAudioRef = useRef(null);
  const robotGeminiLiveRef = useRef(null);
  const robotGeminiLiveActiveRef = useRef(false);
  const robotSpeakingRef = useRef(false);
  const robotPlayStartedAtRef = useRef(0);
  const ttsAbortRef = useRef(null);
  const robotTtsQueueRef = useRef([]);
  const robotTtsDrainingRef = useRef(false);
  const robotTtsGenRef = useRef(0);
  const robotTtsPausedRef = useRef(false);
  const robotTtsResumeWaiterRef = useRef(null);
  const robotVoiceRef = useRef(false);
  const robotVoiceMutedRef = useRef(false);
  const robotVoiceStreamRef = useRef(null);
  const robotVoiceCtxRef = useRef(null);
  const robotVadSessionRef = useRef(null);
  const robotVoiceSttAbortRef = useRef(null);
  const robotVoiceSeqRef = useRef(0);
  const unmountedRef = useRef(false);
  const robotMessagesRef = useRef([]);
  robotMessagesRef.current = messages;
  const robotRemindersRef = useRef(robotReminders);
  robotRemindersRef.current = robotReminders;
  const robotSpeakRef = useRef(robotSpeak);
  robotSpeakRef.current = robotSpeak;
  const webSearchAvailable = Boolean(capabilities?.webSearchAvailable);
  const robotWebSearchRef = useRef(false);
  robotWebSearchRef.current = webSearchAvailable && robotWebSearch;
  const robotSttLanguageRef = useRef(robotSttLanguage);
  robotSttLanguageRef.current = robotSttLanguage;
  const robotTtsModelRef = useRef(robotTtsModel);
  robotTtsModelRef.current = robotTtsModel;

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

  async function sendRobotCommand(rawText, { detectedLanguage } = {}) {
    const text = rawText.trim();
    if (!text || busy) return;
    unlockMusicAudioContext();
    unlockMediaElement(robotAudioPlayerRef.current);
    applyMusicDucking(robotAudioPlayerRef.current, MUSIC_DUCK_SPEAKING, robotMusicBaseVolRef.current);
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
    let spokenOffset = 0;
    let queuedAnyTts = false;
    const canSpeak = robotSpeakRef.current && capabilities?.ttsAvailable !== false;
    if (canSpeak) {
      stopRobotSpeech();
      warmupVoiceEngine();
    }

    try {
      let streamed = "";
      const res = await streamRobotReply(
        nextHistory,
        delta => {
          streamed += delta;
          setPendingText(streamed);
          setPendingStatus("");
          if (canSpeak && robotSpeakRef.current && !controller.signal.aborted) {
            const { chunks, nextOffset } = extractReadySpeechChunks(streamed, spokenOffset, {
              earlyFirstChunk: spokenOffset === 0
            });
            spokenOffset = nextOffset;
            for (const chunk of chunks) {
              if (enqueueRobotTts(chunk, { detectedLanguage })) queuedAnyTts = true;
            }
          }
        },
        controller.signal,
        status => setPendingStatus(status),
        { useWebSearch: robotWebSearchRef.current }
      );
      setMessages([
        ...nextHistory,
        {
          role: "assistant",
          text: res.text,
          actions: res.actions ?? [],
          sources: res.sources ?? [],
          elapsedMs: res.elapsedMs
        }
      ]);
      setPendingText("");
      setPendingStatus("");
      if (canSpeak && robotSpeakRef.current && res.text) {
        const { chunks } = extractReadySpeechChunks(res.text, spokenOffset, { flush: true });
        for (const chunk of chunks) {
          if (enqueueRobotTts(chunk, { detectedLanguage })) queuedAnyTts = true;
        }
      }
      executeRobotActions(res.actions);
    } catch (err) {
      if (err?.name !== "AbortError") {
        setError(err?.message || "Không kết nối được Robot endpoint.");
      }
    } finally {
      setBusy(false);
      if (abortRef.current === controller) abortRef.current = null;
    }
  }

  function stopRobotMusic() {
    clearTimeout(robotMusicRetryTimerRef.current);
    robotMusicRetryTimerRef.current = null;
    robotMusicQueueRef.current = [];
    robotMusicIndexRef.current = 0;
    setRobotMusic(null);
    setRobotMusicQueue([]);
    setRobotMusicIndex(0);
    setRobotMusicNote("");
  }

  function playNextRobotTrack() {
    const queue = robotMusicQueueRef.current;
    if (queue.length === 0) return;
    const nextIdx = robotMusicIndexRef.current + 1;
    if (nextIdx >= queue.length) {
      setRobotMusicNote("Đã phát hết danh sách nhạc.");
      return;
    }
    robotMusicIndexRef.current = nextIdx;
    setRobotMusicIndex(nextIdx);
    setRobotMusicNote("");
    setRobotMusic(queue[nextIdx]);
  }

  function playPrevRobotTrack() {
    const queue = robotMusicQueueRef.current;
    if (queue.length === 0) return;
    const prevIdx = robotMusicIndexRef.current - 1;
    if (prevIdx < 0) {
      const el = robotAudioPlayerRef.current;
      if (el && Number.isFinite(el.currentTime)) {
        el.currentTime = 0;
        el.play?.().catch(() => {});
      }
      return;
    }
    robotMusicIndexRef.current = prevIdx;
    setRobotMusicIndex(prevIdx);
    setRobotMusicNote("");
    setRobotMusic(queue[prevIdx]);
  }

  function prefetchNextRobotTrack() {
    const queue = robotMusicQueueRef.current;
    const nextTrack = queue[robotMusicIndexRef.current + 1];
    if (nextTrack?.videoId) prefetchYouTubeAudio(nextTrack.videoId);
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

  function executeRobotActions(actions) {
    if (!Array.isArray(actions) || actions.length === 0) return;
    for (const act of actions) {
      const p = act?.parameters ?? {};
      if (act.type === "play_music") {
        const parsed = parseMusicAction(p);
        robotMusicAutoSkipRef.current = 0;
        robotMusicQueueRef.current = parsed.queue;
        robotMusicIndexRef.current = 0;
        setRobotMusicQueue(parsed.queue);
        setRobotMusicIndex(0);
        setRobotMusicNote("");
        setRobotMusic(parsed.track);
      } else if (act.type === "pause_music") {
        robotAudioPlayerRef.current?.pause();
      } else if (act.type === "resume_music") {
        robotAudioPlayerRef.current?.play()?.catch(() => {});
      } else if (act.type === "next_track") {
        playNextRobotTrack();
      } else if (act.type === "prev_track") {
        playPrevRobotTrack();
      } else if (act.type === "stop_media") {
        stopRobotMusic();
      } else if (act.type === "set_reminder") {
        const sec = Number(p.afterSeconds) || (Number(p.afterMinutes) || 1) * 60;
        addRobotReminder(p.label || "Nhắc nhở", sec);
      } else if (act.type === "set_expression" && p.expression) {
        setRobotExpression(p.expression);
      }
    }
  }

  function stopRobotSpeech() {
    robotTtsPausedRef.current = false;
    const resolveWaiter = robotTtsResumeWaiterRef.current;
    robotTtsResumeWaiterRef.current = null;
    resolveWaiter?.();
    robotTtsGenRef.current += 1;
    ttsAbortRef.current?.abort();
    ttsAbortRef.current = null;
    robotTtsQueueRef.current = [];
    if (robotAudioRef.current) {
      try {
        robotAudioRef.current.onended = null;
        robotAudioRef.current.onerror = null;
        robotAudioRef.current.onpause = null;
        robotAudioRef.current.pause();
        robotAudioRef.current.currentTime = 0;
        if (robotAudioRef.current.src?.startsWith("blob:")) URL.revokeObjectURL(robotAudioRef.current.src);
      } catch { /* Ignore audio stop errors. */ }
    }
    robotTtsDrainingRef.current = false;
    robotSpeakingRef.current = false;
    setRobotSpeaking(false);
  }

  function pauseRobotSpeech() {
    robotTtsPausedRef.current = true;
    const player = robotAudioRef.current;
    if (player && !player.paused) {
      try {
        player.pause();
      } catch { /* Ignore pause errors. */ }
    }
  }

  function resumeRobotSpeech() {
    if (!robotTtsPausedRef.current) return false;
    robotTtsPausedRef.current = false;
    const resolveWaiter = robotTtsResumeWaiterRef.current;
    robotTtsResumeWaiterRef.current = null;
    resolveWaiter?.();

    const activeAudio = robotAudioRef.current;
    if (activeAudio && activeAudio.paused && !activeAudio.ended) {
      activeAudio.volume = 1;
      robotPlayStartedAtRef.current = performance.now();
      robotSpeakingRef.current = true;
      setRobotSpeaking(true);
      const micActive = robotVoiceRef.current && (!robotVoiceMutedRef.current || pttTempUnmuteRef.current);
      const resumeDuckRatio = micActive ? MUSIC_DUCK_SPEAKING : 1;
      applyMusicDucking(robotAudioPlayerRef.current, resumeDuckRatio, robotMusicBaseVolRef.current);
      if (robotVoiceRef.current) {
        setRobotVoicePhase("speaking");
        setRobotVoiceStatus("Đang nói… (nói chen để ngắt)");
      }
      activeAudio.play().catch(() => {});
      return true;
    }

    if (robotTtsDrainingRef.current || robotTtsQueueRef.current.length > 0 || Boolean(abortRef.current)) {
      if (robotVoiceRef.current) {
        setRobotVoicePhase("thinking");
        setRobotVoiceStatus("Đang tạo giọng nói…");
      }
      if (!robotTtsDrainingRef.current && robotTtsQueueRef.current.length > 0) {
        drainRobotTtsQueue();
      }
      return true;
    }

    return false;
  }

  async function drainRobotTtsQueue() {
    if (robotTtsDrainingRef.current) return;
    robotTtsDrainingRef.current = true;
    const gen = robotTtsGenRef.current;
    try {
      while (robotTtsGenRef.current === gen && robotTtsQueueRef.current.length > 0) {
        const item = robotTtsQueueRef.current.shift();
        if (!item || item.gen !== gen) continue;
        if (!robotSpeakingRef.current && !robotTtsPausedRef.current && robotVoiceRef.current) {
          setRobotVoicePhase("thinking");
          setRobotVoiceStatus("Đang tạo giọng nói…");
        }
        const blob = await item.promise;
        if (robotTtsGenRef.current !== gen) break;
        const url = URL.createObjectURL(blob);
        await new Promise((resolve, reject) => {
          const audio = robotAudioRef.current ?? new Audio();
          robotAudioRef.current = audio;
          let settled = false;
          const finish = err => {
            if (settled) return;
            settled = true;
            audio.onended = null;
            audio.onerror = null;
            audio.onpause = null;
            URL.revokeObjectURL(url);
            if (err) reject(err);
            else resolve();
          };
          audio.onended = () => finish();
          audio.onerror = () => finish(new Error("Không phát được audio TTS trên trình duyệt."));
          audio.onpause = () => { if (audio.ended || robotTtsGenRef.current !== gen) finish(); };
          audio.src = url;
          audio.volume = 1;

          const startChunkPlayback = () => {
            if (robotTtsGenRef.current !== gen) {
              finish();
              return;
            }
            robotPlayStartedAtRef.current = performance.now();
            robotSpeakingRef.current = true;
            setRobotSpeaking(true);
            const micActive = robotVoiceRef.current && (!robotVoiceMutedRef.current || pttTempUnmuteRef.current);
            const speakDuckRatio = micActive ? MUSIC_DUCK_SPEAKING : 1;
            applyMusicDucking(robotAudioPlayerRef.current, speakDuckRatio, robotMusicBaseVolRef.current);
            if (robotVoiceRef.current) {
              setRobotVoicePhase("speaking");
              setRobotVoiceStatus("Đang nói… (nói chen để ngắt)");
            }
            audio.play().catch(err => finish(err));
          };

          if (robotTtsPausedRef.current) {
            new Promise(waitResolve => {
              robotTtsResumeWaiterRef.current = waitResolve;
            }).then(startChunkPlayback);
          } else {
            startChunkPlayback();
          }
        });
      }
    } catch (err) {
      if (robotTtsGenRef.current === gen && err?.name !== "AbortError") {
        if (robotVoiceRef.current) setRobotVoiceStatus(err?.message || "Không phát được giọng nói Robot.");
        else setError(err?.message || "Không phát được giọng nói Robot.");
      }
    } finally {
      if (robotTtsGenRef.current === gen) {
        robotTtsDrainingRef.current = false;
        if (robotTtsQueueRef.current.length === 0) ttsAbortRef.current = null;
        robotSpeakingRef.current = false;
        setRobotSpeaking(false);
        if (robotVoiceRef.current && !robotTtsPausedRef.current && !robotVoiceSttAbortRef.current && !abortRef.current) {
          setRobotVoicePhase("listening");
          setRobotVoiceStatus("Đang lắng nghe… Nói để trò chuyện");
        }
      }
    }
  }

  function enqueueRobotTts(text, { detectedLanguage } = {}) {
    const clean = stripMarkdownForSpeech(text);
    if (!clean) return false;
    if (!ttsAbortRef.current || ttsAbortRef.current.signal.aborted) {
      ttsAbortRef.current = new AbortController();
    }
    const gen = robotTtsGenRef.current;
    const ttsLanguage = inferSpeechLanguage(clean, robotSttLanguageRef.current)
      ?? (detectedLanguage && detectedLanguage !== "auto" ? detectedLanguage : undefined);
    const promise = synthesizeSpeech(clean, {
      model: robotTtsModelRef.current || undefined,
      language: ttsLanguage,
      signal: ttsAbortRef.current.signal
    });
    promise.catch(() => {});
    robotTtsQueueRef.current.push({ promise, gen });
    drainRobotTtsQueue();
    return true;
  }

  function playRobotSpeech(text, { detectedLanguage } = {}) {
    stopRobotSpeech();
    const { chunks } = extractReadySpeechChunks(text, 0, { flush: true });
    for (const chunk of chunks) {
      enqueueRobotTts(chunk, { detectedLanguage });
    }
  }

  function stopRobotVoiceMode() {
    robotVoiceRef.current = false;
    robotVoiceMutedRef.current = false;
    setRobotPttDucking(false);
    setRobotVoiceOpen(false);
    setRobotVoiceMuted(false);
    setRobotVoicePhase("listening");
    robotVoiceLevelRef.current = 0;
    setRobotVoiceCaption({ user: "", assistant: "" });
    setRobotVoiceSources([]);
    robotVoiceSeqRef.current += 1;
    robotVoiceSttAbortRef.current?.abort();
    robotVoiceSttAbortRef.current = null;
    if (robotGeminiLiveRef.current) {
      const live = robotGeminiLiveRef.current;
      robotGeminiLiveRef.current = null;
      robotGeminiLiveActiveRef.current = false;
      live.dispose?.();
    }
    if (robotVadSessionRef.current) {
      const session = robotVadSessionRef.current;
      robotVadSessionRef.current = null;
      session.dispose?.().catch(() => {});
    }
    if (robotVoiceStreamRef.current) {
      robotVoiceStreamRef.current.getTracks().forEach(t => t.stop());
      robotVoiceStreamRef.current = null;
    }
    if (robotVoiceCtxRef.current) {
      if (robotVoiceCtxRef.current.state !== "closed") {
        robotVoiceCtxRef.current.close().catch(() => {});
      }
      robotVoiceCtxRef.current = null;
    }
    if (robotAudioRef.current) {
      robotAudioRef.current.volume = 1;
    }
    stopRobotSpeech();
    abortRef.current?.abort();
    const el = robotAudioPlayerRef.current;
    if (el) {
      applyMusicDucking(el, 1, robotMusicBaseVolRef.current);
      if (!robotMusicPausedRef.current) {
        setTimeout(() => {
          if (robotAudioPlayerRef.current && robotAudioPlayerRef.current.paused && !robotMusicPausedRef.current) {
            robotAudioPlayerRef.current.play().catch(() => {});
          }
        }, 80);
      }
    }
  }

  async function runRobotVoiceTurn(spokenText, detectedLanguage) {
    const trimmed = String(spokenText ?? "").trim();
    if (!trimmed || !robotVoiceRef.current) return;
    abortRef.current?.abort();
    const nextHistory = [...robotMessagesRef.current, { role: "user", text: trimmed }];
    setMessages(nextHistory);
    setRobotVoicePhase("thinking");
    setRobotVoiceCaption({ user: trimmed, assistant: "" });
    setRobotVoiceSources([]);

    const controller = new AbortController();
    abortRef.current = controller;
    let spokenOffset = 0;
    let queuedAnyTts = false;
    const canSpeak = capabilities?.ttsAvailable !== false;
    if (canSpeak) stopRobotSpeech();
    try {
      let streamed = "";
      const res = await streamRobotReply(
        nextHistory,
        delta => {
          streamed += delta;
          setRobotVoiceCaption({ user: trimmed, assistant: streamed });
          if (canSpeak && !controller.signal.aborted && robotVoiceRef.current) {
            const { chunks, nextOffset } = extractReadySpeechChunks(streamed, spokenOffset, {
              earlyFirstChunk: spokenOffset === 0
            });
            spokenOffset = nextOffset;
            for (const chunk of chunks) {
              if (enqueueRobotTts(chunk, { detectedLanguage })) queuedAnyTts = true;
            }
          }
        },
        controller.signal,
        status => setRobotVoiceStatus(status),
        { useWebSearch: robotWebSearchRef.current }
      );
      if (controller.signal.aborted || !robotVoiceRef.current) return;
      if (abortRef.current === controller) abortRef.current = null;
      setMessages([
        ...nextHistory,
        {
          role: "assistant",
          text: res.text,
          actions: res.actions ?? [],
          sources: res.sources ?? [],
          elapsedMs: res.elapsedMs
        }
      ]);
      setRobotVoiceCaption({ user: trimmed, assistant: res.text });
      setRobotVoiceSources(res.sources ?? []);
      if (canSpeak) {
        const { chunks } = extractReadySpeechChunks(res.text, spokenOffset, { flush: true });
        for (const chunk of chunks) {
          if (enqueueRobotTts(chunk, { detectedLanguage })) queuedAnyTts = true;
        }
      }
      const willSpeak = queuedAnyTts || robotTtsDrainingRef.current || robotTtsQueueRef.current.length > 0;
      executeRobotActions(res.actions);
      if (!willSpeak) {
        setRobotVoicePhase("listening");
        setRobotVoiceStatus("Đang lắng nghe… Nói để trò chuyện");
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

  async function setRobotVoiceMicMuted(next, { flush = false } = {}) {
    robotVoiceMutedRef.current = next;
    setRobotVoiceMuted(next);
    if (next) {
      if (!flush) {
        setRobotVoicePhase(prev => (prev === "recording" ? "listening" : prev));
      }
      robotVoiceLevelRef.current = 0;
      if (robotAudioRef.current) robotAudioRef.current.volume = 1;
      robotMusicDuckRatioRef.current = 1;
      applyMusicDucking(robotAudioPlayerRef.current, 1, robotMusicBaseVolRef.current);
      try {
        robotGeminiLiveRef.current?.setMuted?.(true);
        await robotVadSessionRef.current?.setMuted?.(true, { flush });
      } catch { /* Ignore mute errors. */ }
      return;
    }

    const activeRatio = computeMusicDuckRatio({
      recording: robotRecording,
      micStarting: robotMicStarting,
      transcribing: robotTranscribing,
      aiBusy: busy,
      aiSpeaking: robotSpeaking,
      voiceOpen: robotVoiceRef.current,
      voicePhase: robotVoicePhase,
      voiceMuted: false,
      pttTempUnmute: pttTempUnmuteRef.current
    });
    robotMusicDuckRatioRef.current = activeRatio;
    applyMusicDucking(robotAudioPlayerRef.current, activeRatio, robotMusicBaseVolRef.current);
    try {
      if (robotGeminiLiveRef.current) {
        robotGeminiLiveRef.current.setMuted?.(false);
      } else {
        await robotVadSessionRef.current?.setMuted?.(false);
      }
    } catch (error) {
      if (robotVoiceRef.current && !robotVoiceMutedRef.current) {
        robotVoiceMutedRef.current = true;
        setRobotVoiceMuted(true);
        pttTempUnmuteRef.current = false;
        setRobotPttDucking(false);
        robotMusicDuckRatioRef.current = 1;
        applyMusicDucking(robotAudioPlayerRef.current, 1, robotMusicBaseVolRef.current);
        setRobotVoiceStatus(error?.name === "NotAllowedError" ? "Bạn chưa cấp quyền dùng micro." : "Không mở lại được micro.");
      }
    }
  }

  async function startRobotGeminiLive(liveConfig) {
    stopRobotVoiceMode();
    unlockMusicAudioContext();
    unlockMediaElement(robotAudioPlayerRef.current);

    setRobotVoiceMode("gemini-live");
    setRobotLiveConfig(liveConfig);
    robotVoiceRef.current = true;
    robotGeminiLiveActiveRef.current = true;
    robotVoiceMutedRef.current = false;
    setRobotVoiceMuted(false);
    setRobotVoiceOpen(true);
    setRobotVoicePhase("connecting");
    setRobotVoiceCaption({ user: "", assistant: "" });
    setRobotVoiceSources([]);
    setRobotVoiceStatus(`Đang kết nối Gemini Live (${liveConfig.model})…`);
    applyMusicDucking(robotAudioPlayerRef.current, MUSIC_DUCK_LISTENING, robotMusicBaseVolRef.current);

    try {
      const session = await createGeminiLiveSession(liveConfig, {
        channel: "robot",
        isMuted: () => robotVoiceMutedRef.current,
        onPhase: nextPhase => {
          if (!robotVoiceRef.current) return;
          setRobotVoicePhase(nextPhase);
          if (!robotVoiceMutedRef.current) {
            const ratio = nextPhase === "speaking" ? MUSIC_DUCK_SPEAKING : MUSIC_DUCK_LISTENING;
            applyMusicDucking(robotAudioPlayerRef.current, ratio, robotMusicBaseVolRef.current);
          }
        },
        onLevel: level => {
          robotVoiceLevelRef.current = level;
        },
        onStatus: text => {
          if (robotVoiceRef.current) setRobotVoiceStatus(text);
        },
        onTranscript: caption => {
          if (robotVoiceRef.current) setRobotVoiceCaption(caption);
        },
        onTurnComplete: ({ user: uText, assistant: aText }) => {
          const additions = [];
          if (uText) additions.push({ role: "user", text: uText });
          if (aText) additions.push({ role: "assistant", text: aText, actions: [], sources: [] });
          if (additions.length > 0) setMessages(prev => [...prev, ...additions]);
        },
        onError: message => {
          if (robotVoiceRef.current) setRobotVoiceStatus(message);
        },
        onClose: () => {
          if (robotGeminiLiveActiveRef.current) {
            stopRobotVoiceMode();
            setError("Phiên Gemini Live đã kết thúc.");
          }
        }
      });
      if (!robotVoiceRef.current || !robotGeminiLiveActiveRef.current) {
        session.dispose();
        return;
      }
      robotGeminiLiveRef.current = session;
    } catch (err) {
      stopRobotVoiceMode();
      setError(err?.name === "NotAllowedError"
        ? "Bạn chưa cấp quyền dùng micro."
        : (err?.message || "Không khởi động được Gemini Live."));
    }
  }

  async function startRobotVoiceMode() {
    if (robotVoiceRef.current && !robotGeminiLiveActiveRef.current) return;
    if (robotGeminiLiveActiveRef.current) stopRobotVoiceMode();
    setRobotVoiceMode("standard");
    unlockMusicAudioContext();
    unlockMediaElement(robotAudioPlayerRef.current);
    warmupVoiceEngine({ force: true });
    preloadVoiceVad();
    if (!navigator.mediaDevices?.getUserMedia || !(window.AudioContext || window.webkitAudioContext)) {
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
      const stream = await navigator.mediaDevices.getUserMedia(FULL_DUPLEX_MIC_CONSTRAINTS);
      robotVoiceStreamRef.current = stream;
      robotVoiceRef.current = true;
      robotVoiceMutedRef.current = false;
      setRobotVoiceMuted(false);
      setRobotVoicePhase("thinking");
      setRobotVoiceStatus("Đang khởi động bộ nhận diện giọng nói…");
      setRobotVoiceCaption({ user: "", assistant: "" });
      setRobotVoiceSources([]);
      setRobotVoiceOpen(true);
      applyMusicDucking(robotAudioPlayerRef.current, MUSIC_DUCK_LISTENING, robotMusicBaseVolRef.current);

      if (!ctx) throw new Error("AudioContext unavailable");
      if (ctx.state === "suspended") ctx.resume().catch(() => {});

      let cueEchoGraceUntil = 0;

      const vadSession = await createVoiceSession(stream, {
        audioContext: ctx,
        acquireStream: () => navigator.mediaDevices.getUserMedia(FULL_DUPLEX_MIC_CONSTRAINTS),
        onStreamChange: nextStream => {
          robotVoiceStreamRef.current = nextStream;
        },
        getAudioState: () => ({
          isAssistantPlaying: !robotTtsPausedRef.current && (robotSpeakingRef.current || robotTtsDrainingRef.current),
          playStartedAt: robotPlayStartedAtRef.current,
          cueEchoGraceUntil
        }),
        isMuted: () => robotVoiceMutedRef.current,
        onLevel: level => {
          robotVoiceLevelRef.current = level;
        },
        onSoftDuck: () => {
          if (robotVoiceMutedRef.current && !pttTempUnmuteRef.current) return;
          if (robotAudioRef.current) robotAudioRef.current.volume = 0.15;
          applyMusicDucking(robotAudioPlayerRef.current, MUSIC_DUCK_RECORDING, robotMusicBaseVolRef.current);
        },
        onDuckRestore: () => {
          if (robotAudioRef.current) robotAudioRef.current.volume = 1;
          const micActive = robotVoiceRef.current && (!robotVoiceMutedRef.current || pttTempUnmuteRef.current);
          const targetRatio = micActive
            ? (robotSpeakingRef.current ? MUSIC_DUCK_SPEAKING : robotMusicDuckRatioRef.current)
            : 1;
          applyMusicDucking(robotAudioPlayerRef.current, targetRatio, robotMusicBaseVolRef.current);
        },
        onHardInterrupt: () => {
          if (robotAudioRef.current) robotAudioRef.current.volume = 1;
          robotVoiceSttAbortRef.current?.abort();
          pauseRobotSpeech();
        },
        onSpeechStart: () => {
          if (!robotVoiceRef.current || (robotVoiceMutedRef.current && !pttTempUnmuteRef.current)) return;
          robotVoiceSeqRef.current += 1;
          applyMusicDucking(robotAudioPlayerRef.current, MUSIC_DUCK_RECORDING, robotMusicBaseVolRef.current);
          playRecordingCue("start");
          setRobotVoicePhase("recording");
          setRobotVoiceStatus("Đang nghe bạn nói…");
        },
        onSpeechMisfire: () => {
          if (!robotVoiceRef.current) return;
          if (resumeRobotSpeech()) return;
          const isBusy = robotSpeakingRef.current || robotTtsDrainingRef.current
            || Boolean(abortRef.current) || Boolean(robotVoiceSttAbortRef.current);
          if (!isBusy) {
            setRobotVoicePhase("listening");
            const micActive = !robotVoiceMutedRef.current || pttTempUnmuteRef.current;
            applyMusicDucking(robotAudioPlayerRef.current, micActive ? robotMusicDuckRatioRef.current : 1, robotMusicBaseVolRef.current);
            setRobotVoiceStatus("Đang lắng nghe… Nói để trò chuyện");
          }
        },
        onSpeechEnd: async wavBlob => {
          const turnSeq = robotVoiceSeqRef.current;
          if (!robotVoiceRef.current) return;
          playRecordingCue("end");
          cueEchoGraceUntil = performance.now() + VOICE_CUE_ECHO_GRACE_MS;
          const sttAc = new AbortController();
          robotVoiceSttAbortRef.current = sttAc;
          setRobotVoicePhase("thinking");
          setRobotVoiceStatus("Đang nhận diện giọng nói…");
          try {
            warmupVoiceEngine();
            const file = new File([wavBlob], `robot-voice-${Date.now()}.wav`, { type: "audio/wav" });
            const res = await transcribeAudio(file, { language: robotSttLanguageRef.current, signal: sttAc.signal });
            if (!robotVoiceRef.current || turnSeq !== robotVoiceSeqRef.current) return;
            const spoken = (res.text ?? "").trim();
            if (spoken) {
              stopRobotSpeech();
              abortRef.current?.abort();
              await runRobotVoiceTurn(spoken, res.language);
            } else {
              if (resumeRobotSpeech()) return;
              setRobotVoicePhase("listening");
              setRobotVoiceStatus("Không nghe rõ chữ — mời bạn nói lại…");
            }
          } catch (err) {
            if (err?.name !== "AbortError" && robotVoiceRef.current) {
              if (resumeRobotSpeech()) return;
              setRobotVoicePhase("listening");
              setRobotVoiceStatus(err?.message || "Lỗi nhận diện giọng nói.");
            }
          } finally {
            if (robotVoiceSttAbortRef.current === sttAc) robotVoiceSttAbortRef.current = null;
          }
        },
        onDeviceLost: () => {
          if (!robotVoiceRef.current) return;
          stopRobotVoiceMode();
          setError("Micro đã bị ngắt kết nối.");
        }
      });

      if (!robotVoiceRef.current) {
        await vadSession.dispose();
        return;
      }
      robotVadSessionRef.current = vadSession;
      setRobotVoicePhase("listening");
      if (robotVoiceMutedRef.current) {
        vadSession.setMuted?.(true).catch(() => {});
      }
      setRobotVoiceStatus("Đang lắng nghe… Nói để trò chuyện");
    } catch {
      stopRobotVoiceMode();
      setError("Không mở được micro cho chế độ trò chuyện.");
    }
  }

  useEffect(() => () => {
    unmountedRef.current = true;
    clearTimeout(robotMusicRetryTimerRef.current);
    robotMusicRetryTimerRef.current = null;
    try {
      if (robotRecorderRef.current?.state === "recording") robotRecorderRef.current.stop();
      robotRecorderRef.current?.stream?.getTracks().forEach(t => t.stop());
    } catch { /* Ignore cleanup errors on unmount. */ }
    stopRobotVoiceMode();
  }, []);

  useEffect(() => {
    saveReminders(robotReminders);
  }, [robotReminders]);

  useEffect(() => {
    saveRobotWebSearch(robotWebSearch);
  }, [robotWebSearch]);

  useEffect(() => {
    saveRobotSttLanguage(robotSttLanguage);
  }, [robotSttLanguage]);

  useEffect(() => {
    saveRobotTtsModel(robotTtsModel);
  }, [robotTtsModel]);

  const robotMusicDuckRatio = computeMusicDuckRatio({
    recording: robotRecording,
    micStarting: robotMicStarting,
    transcribing: robotTranscribing,
    aiBusy: busy,
    aiSpeaking: robotSpeaking,
    voiceOpen: robotVoiceOpen,
    voicePhase: robotVoicePhase,
    voiceMuted: robotVoiceMuted,
    pttTempUnmute: robotPttDucking
  });
  robotMusicDuckRatioRef.current = robotMusicDuckRatio;

  useEffect(() => {
    clearTimeout(robotMusicRetryTimerRef.current);
    robotMusicRetryTimerRef.current = null;
    const el = robotAudioPlayerRef.current;
    if (!robotMusic) {
      resetYouTubeRetryState(robotMusicRetryRef.current, "");
      setRobotMusicTime({ current: 0, duration: 0 });
      if (el) {
        el.dataset.musicActive = "";
        try {
          el.pause();
          el.removeAttribute("src");
          el.load();
        } catch { /* Ignore audio reset errors. */ }
      }
      return;
    }
    robotMusicPausedRef.current = false;
    resetYouTubeRetryState(robotMusicRetryRef.current, robotMusic.videoId ?? "");
    setRobotMusicState(robotMusic.videoId ? "loading" : "error");
    setRobotMusicTime({ current: 0, duration: 0 });
    if (!el || !robotMusic.videoId) return;
    el.dataset.musicActive = "1";
    const nextSrc = buildYouTubeAudioUrl(robotMusic.videoId);
    if (el.getAttribute("src") === nextSrc && !el.paused) {
      setRobotMusicState("playing");
    }
    playAudioElementSrc(el, nextSrc, {
      duckRatio: robotMusicDuckRatioRef.current,
      baseVolume: robotMusicBaseVolRef.current,
      onAutoplayBlocked: () => {
        setRobotMusicState("paused");
        setRobotMusicNote("Trình duyệt đang chặn tự phát — bấm ▶ để nghe ngay.");
      }
    });
  }, [robotMusic]);

  useEffect(() => {
    const el = robotAudioPlayerRef.current;
    if (!el || !robotMusic) return;
    applyMusicDucking(el, robotMusicDuckRatio, robotMusicBaseVolRef.current);
  }, [robotMusicDuckRatio, robotMusic]);

  useEffect(() => {
    syncMusicMediaSession({
      track: robotMusic,
      state: robotMusicState,
      hasPrev: robotMusicIndex > 0,
      hasNext: robotMusicQueue.length > 1 && robotMusicIndex + 1 < robotMusicQueue.length,
      onPlay: () => { robotAudioPlayerRef.current?.play()?.catch(() => {}); },
      onPause: () => { robotAudioPlayerRef.current?.pause(); },
      onPrev: playPrevRobotTrack,
      onNext: playNextRobotTrack,
      onStop: stopRobotMusic
    });
  }, [robotMusic, robotMusicState, robotMusicIndex, robotMusicQueue]);

  useEffect(() => () => syncMusicMediaSession(), []);

  useEffect(() => {
    const onKeyDown = e => {
      if (e.code !== "Space" || e.repeat || e.ctrlKey || e.metaKey || e.altKey) return;
      if (isTypingTarget(e.target)) return;
      e.preventDefault();
      unlockMusicAudioContext();
      unlockMediaElement(robotAudioPlayerRef.current);
      if (robotVoiceOpen) {
        if (robotVoiceMutedRef.current) {
          pttTempUnmuteRef.current = true;
          setRobotPttDucking(true);
          setRobotVoiceMicMuted(false);
        }
        return;
      }
      if (!robotRecording && !robotMicStarting && !robotTranscribing && !busy && !pttActiveRef.current) {
        pttActiveRef.current = true;
        toggleRobotMic();
      }
    };
    const onKeyUp = e => {
      if (e.code !== "Space") return;
      if (pttTempUnmuteRef.current) {
        pttTempUnmuteRef.current = false;
        setRobotPttDucking(false);
        setRobotVoiceMicMuted(true, { flush: true });
      }
      if (pttActiveRef.current) {
        pttActiveRef.current = false;
        if (robotRecorderRef.current?.state === "recording") {
          robotRecorderRef.current.stop();
        }
      }
    };
    window.addEventListener("keydown", onKeyDown);
    window.addEventListener("keyup", onKeyUp);
    return () => {
      window.removeEventListener("keydown", onKeyDown);
      window.removeEventListener("keyup", onKeyUp);
    };
  }, [robotVoiceOpen, robotRecording, robotMicStarting, robotTranscribing, busy]);

  useEffect(() => {
    const hasPending = robotReminders.some(item => !item.fired);
    if (!hasPending) return undefined;
    const timer = setInterval(() => {
      const now = Date.now();
      setReminderNow(now);
      const firedLabels = robotRemindersRef.current
        .filter(item => !item.fired && item.dueAt <= now)
        .map(item => ({ id: item.id, label: item.label }));
      if (firedLabels.length === 0) return;

      setRobotReminders(prev => prev.map(item =>
        !item.fired && item.dueAt <= now ? { ...item, fired: true } : item
      ));
      const latest = firedLabels[firedLabels.length - 1];
      setReminderAlert(latest);
      playChimeBell();
      if (robotSpeakRef.current || robotVoiceRef.current) {
        playRobotSpeech(formatReminderSpeech(latest.label, robotSttLanguageRef.current));
      }
    }, 1000);
    return () => clearInterval(timer);
  }, [robotReminders, robotSpeak]);

  async function toggleRobotMic() {
    if (robotTranscribing || robotMicStarting) return;
    if (robotRecording) {
      robotRecorderRef.current?.stop();
      return;
    }
    unlockMusicAudioContext();
    unlockMediaElement(robotAudioPlayerRef.current);
    setError("");
    stopRobotSpeech();
    warmupVoiceEngine();
    if (!navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === "undefined") {
      setError("Trình duyệt chưa hỗ trợ ghi âm micro.");
      return;
    }
    setRobotMicStarting(true);
    applyMusicDucking(robotAudioPlayerRef.current, MUSIC_DUCK_RECORDING, robotMusicBaseVolRef.current);
    try {
      const stream = await navigator.mediaDevices.getUserMedia(PTT_MIC_CONSTRAINTS);
      const mimeType = ["audio/webm;codecs=opus", "audio/webm", "audio/mp4"].find(t => MediaRecorder.isTypeSupported(t));
      const rec = mimeType ? new MediaRecorder(stream, { mimeType }) : new MediaRecorder(stream);
      const chunks = [];
      robotRecorderRef.current = rec;
      rec.ondataavailable = ev => { if (ev.data?.size > 0) chunks.push(ev.data); };
      rec.onstop = async () => {
        stream.getTracks().forEach(t => t.stop());
        robotRecorderRef.current = null;
        setRobotRecording(false);
        if (!unmountedRef.current) playRecordingCue("end");
        const type = rec.mimeType || "audio/webm";
        const ext = type.includes("mp4") ? "m4a" : type.includes("ogg") ? "ogg" : "webm";
        const blob = new Blob(chunks, { type });
        if (blob.size < 400) {
          setError("Chưa thu được âm thanh. Hãy giữ nút nói lâu hơn một chút.");
          return;
        }
        setRobotTranscribing(true);
        setPendingStatus("Đang nhận diện giọng nói…");
        try {
          const file = new File([blob], `robot-${Date.now()}.${ext}`, { type });
          const res = await transcribeAudio(file, { language: robotSttLanguageRef.current });
          const spoken = (res.text ?? "").trim();
          if (spoken) {
            await sendRobotCommand(spoken, { detectedLanguage: res.language });
          } else {
            setError("Không nghe rõ nội dung. Hãy thử nói lại.");
          }
        } catch (err) {
          setError(err?.message || "Lỗi nhận diện giọng nói.");
        } finally {
          setRobotTranscribing(false);
        }
      };
      rec.start(100);
      playRecordingCue("start");
      setRobotRecording(true);
      setRobotMicStarting(false);
    } catch {
      setRobotMicStarting(false);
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
          <div className="manage-detail-col">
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
              <div>
                <h3>Giọng nói Robot (STT &amp; TTS)</h3>
                <p className="panel-muted">Chọn ngôn ngữ nhận diện và giọng đọc cho Robot (tự lưu cho các lần sau).</p>
              </div>
              <VoiceSettingsFields
                capabilities={capabilities}
                sttLanguage={robotSttLanguage}
                ttsModel={robotTtsModel}
                idPrefix="robot"
                onChangeSttLanguage={setRobotSttLanguage}
                onChangeTtsModel={setRobotTtsModel}
              />
            </section>
          </div>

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
                  onClick={() => {
                    const savedMode = loadVoiceMode();
                    if (loadSkipVoicePicker() && (savedMode !== "gemini-live" || capabilities?.geminiLive?.available)) {
                      if (savedMode === "gemini-live") startRobotGeminiLive(loadGeminiLiveConfig());
                      else startRobotVoiceMode();
                    } else {
                      unlockMusicAudioContext();
                      unlockMediaElement(robotAudioPlayerRef.current);
                      warmupVoiceEngine();
                      preloadVoiceVad();
                      setRobotVoicePickerOpen(true);
                    }
                  }}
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

            <div className="setting-box robot-options-box">
              <label className="setting-toggle">
                <input
                  type="checkbox"
                  checked={webSearchAvailable && robotWebSearch}
                  disabled={!webSearchAvailable}
                  onChange={event => setRobotWebSearch(event.target.checked)}
                />
                <span>
                  <strong>Tìm kiếm Web (<code>useWebSearch</code>)</strong>
                  <small>
                    {webSearchAvailable
                      ? "Cho phép Robot tra cứu tin tức, thời tiết và thông tin mới qua Internet."
                      : "Server đang tắt hoặc chưa cấu hình WebSearch."}
                  </small>
                </span>
              </label>
            </div>

            <div className="presets">
              {[...ROBOT_SAMPLES, ...(webSearchAvailable && robotWebSearch ? ROBOT_WEB_SAMPLES : [])].map(sample => (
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

            <div className="robot-music-card" hidden={!robotMusic}>
              {robotMusic && <>
                <div className="robot-music-head">
                  <div className="robot-music-info">
                    <span className="robot-music-badge">
                      🎵 Đang phát ({robotMusicIndex + 1}/{Math.max(1, robotMusicQueue.length)})
                    </span>
                    <strong>{robotMusic.title}</strong>
                    {robotMusicDuckRatio < 0.99 && (
                      <span className="panel-muted">🔉 Nhạc nhỏ ({Math.round(robotMusicDuckRatio * 100)}%)</span>
                    )}
                  </div>
                  <div className="panel-actions">
                    {robotMusicIndex > 0 && (
                      <button type="button" className="chip" onClick={playPrevRobotTrack}>
                        ⏮ Bài trước
                      </button>
                    )}
                    {robotMusicQueue.length > 1 && robotMusicIndex + 1 < robotMusicQueue.length && (
                      <button type="button" className="chip" onClick={playNextRobotTrack}>
                        Bài sau ⏭
                      </button>
                    )}
                    {robotMusic.youtubeUrl && (
                      <a className="chip" href={robotMusic.youtubeUrl} target="_blank" rel="noreferrer">Mở YouTube</a>
                    )}
                    <button
                      type="button"
                      className="chip danger"
                      onClick={stopRobotMusic}
                    >
                      Dừng nhạc
                    </button>
                  </div>
                </div>
                {robotMusicNote && <p className="panel-muted">{robotMusicNote}</p>}
                {!robotMusic.videoId && (
                  <p className="panel-muted">Chưa lấy được luồng audio trực tiếp; bấm “Mở YouTube” để nghe ngay.</p>
                )}
              </>}
              <audio
                ref={robotAudioPlayerRef}
                className="robot-audio-player"
                controls
                hidden={!robotMusic?.videoId}
                onLoadStart={e => {
                  if (e.currentTarget.dataset.musicActive !== "1") return;
                  setRobotMusicState("loading");
                }}
                onWaiting={e => {
                  if (e.currentTarget.dataset.musicActive !== "1") return;
                  setRobotMusicState("loading");
                }}
                onCanPlay={e => {
                  if (e.currentTarget.dataset.musicActive !== "1") return;
                  if (e.currentTarget.paused && !robotMusicPausedRef.current) {
                    e.currentTarget.play().catch(() => {});
                  }
                }}
                onPlay={e => {
                  if (e.currentTarget.dataset.musicActive !== "1") return;
                  robotMusicPausedRef.current = false;
                  setRobotMusicState("playing");
                  applyMusicDucking(e.currentTarget, robotMusicDuckRatioRef.current, robotMusicBaseVolRef.current);
                }}
                onPlaying={e => {
                  if (e.currentTarget.dataset.musicActive !== "1") return;
                  setRobotMusicState("playing");
                  applyMusicDucking(e.currentTarget, robotMusicDuckRatioRef.current, robotMusicBaseVolRef.current);
                  prefetchNextRobotTrack();
                }}
                onLoadedMetadata={e => {
                  if (e.currentTarget.dataset.musicActive !== "1") return;
                  const dur = Number.isFinite(e.currentTarget.duration) ? Math.floor(e.currentTarget.duration) : 0;
                  if (dur > 0) {
                    setRobotMusicTime(prev => (prev.duration === dur ? prev : { current: prev.current, duration: dur }));
                  }
                  applyMusicDucking(e.currentTarget, robotMusicDuckRatioRef.current, robotMusicBaseVolRef.current);
                }}
                onTimeUpdate={e => {
                  if (e.currentTarget.dataset.musicActive !== "1") return;
                  const cur = Math.floor(e.currentTarget.currentTime || 0);
                  const dur = Number.isFinite(e.currentTarget.duration) ? Math.floor(e.currentTarget.duration) : 0;
                  setRobotMusicTime(prev => (prev.current === cur && prev.duration === dur ? prev : { current: cur, duration: dur }));
                }}
                onPause={e => {
                  if (e.currentTarget.dataset.musicActive !== "1") return;
                  if (!e.currentTarget.ended) {
                    robotMusicPausedRef.current = true;
                    setRobotMusicState("paused");
                  }
                }}
                onEnded={e => {
                  if (e.currentTarget.dataset.musicActive !== "1") return;
                  playNextRobotTrack();
                }}
                onVolumeChange={e => {
                  if (e.currentTarget.dataset.musicActive !== "1") return;
                  recordUserMusicVolume(e.currentTarget, robotMusicBaseVolRef, robotMusicDuckRatioRef.current);
                }}
                onError={e => {
                  const el = e.currentTarget;
                  if (el.dataset.musicActive !== "1") return;
                  const videoId = robotMusic?.videoId;
                  console.warn("[AIChat Robot Audio] error", { videoId, code: el.error?.code, src: el.currentSrc });
                  if (videoId && robotMusicRetryRef.current.videoId === videoId && robotMusicRetryRef.current.attempts < 1) {
                    robotMusicRetryRef.current.attempts += 1;
                    setRobotMusicState("loading");
                    setRobotMusicNote("Đang thử tải lại luồng nhạc…");
                    clearTimeout(robotMusicRetryTimerRef.current);
                    robotMusicRetryTimerRef.current = setTimeout(() => {
                      if (el.dataset.musicActive !== "1") return;
                      if (!canRetryYouTubeAudio(robotMusicRetryRef.current, videoId)) return;
                      playAudioElementSrc(el, buildYouTubeAudioUrl(videoId, { retry: true }), {
                        duckRatio: robotMusicDuckRatioRef.current,
                        baseVolume: robotMusicBaseVolRef.current,
                        autoPlay: !robotMusicPausedRef.current,
                        onAutoplayBlocked: () => {
                          setRobotMusicState("paused");
                          setRobotMusicNote("Trình duyệt đang chặn tự phát — bấm ▶ để nghe ngay.");
                        }
                      });
                    }, 1000);
                    return;
                  }
                  const queue = robotMusicQueueRef.current;
                  if (queue.length > 1 && robotMusicIndexRef.current + 1 < queue.length && robotMusicAutoSkipRef.current < 2) {
                    robotMusicAutoSkipRef.current += 1;
                    const nextIdx = robotMusicIndexRef.current + 1;
                    robotMusicIndexRef.current = nextIdx;
                    setRobotMusicIndex(nextIdx);
                    setRobotMusicNote("Bài trước lỗi nguồn, đang chuyển sang bản khác…");
                    setRobotMusic(queue[nextIdx]);
                    return;
                  }
                  setRobotMusicState("error");
                  setRobotMusicNote("Không tải được audio từ VPS cho bài này — bấm ▶ thử lại, “Bài sau” hoặc mở YouTube.");
                }}
              />
            </div>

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
                      {msg.actions.map((act, aIdx) => {
                        const summary = formatActionSummary(act);
                        return (
                          <span className="action-chip" key={aIdx}>
                            <strong>{act.type}</strong>
                            {summary && <code>{summary}</code>}
                          </span>
                        );
                      })}
                    </div>
                  )}
                  {msg.sources?.length > 0 && (
                    <div className="source-pills" aria-label="Nguồn tham khảo">
                      {msg.sources.map(source => {
                        const isHttp = /^https?:\/\//i.test(source.url ?? "");
                        const label = (isHttp && sourceHost(source.url)) || source.title;
                        return isHttp ? (
                          <a key={source.id ?? source.url} className="source-pill" href={source.url} target="_blank" rel="noreferrer" title={source.title}>
                            <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
                              <circle cx="8" cy="8" r="6" stroke="currentColor" strokeWidth="1.4" />
                              <path d="M2 8h12M8 2a8.5 8.5 0 0 1 0 12M8 2a8.5 8.5 0 0 0 0 12" stroke="currentColor" strokeWidth="1.2" />
                            </svg>
                            <span>{label}</span>
                          </a>
                        ) : (
                          <span key={source.id ?? label} className="source-pill" title={source.title}><span>{label}</span></span>
                        );
                      })}
                    </div>
                  )}
                </div>
              ))}
              {(busy || robotTranscribing) && (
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
                disabled={busy || robotTranscribing || (capabilities !== null && !capabilities.sttAvailable)}
                onClick={toggleRobotMic}
              >
                {robotTranscribing ? "Đang nhận…" : robotRecording ? "Dừng mic" : "Nói mic"}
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
        title={robotVoiceMode === "gemini-live" ? "Robot · Gemini Live" : "Robot Voice"}
        badgeText={robotVoiceMode === "gemini-live" ? `${robotLiveConfig.model} · ${robotLiveConfig.voice}` : ""}
        statusText={robotVoiceStatus}
        userText={robotVoiceCaption.user}
        assistantText={robotVoiceCaption.assistant}
        sources={robotVoiceSources}
        sttLanguage={robotSttLanguage}
        onChangeSttLanguage={lang => {
          robotSttLanguageRef.current = lang;
          setRobotSttLanguage(lang);
        }}
        onOpenVoicePicker={() => {
          warmupVoiceEngine();
          preloadVoiceVad();
          setRobotVoicePickerOpen(true);
        }}
        reminderAlert={reminderAlert}
        onDismissReminder={() => setReminderAlert(null)}
        music={robotMusic ? {
          title: robotMusic.title,
          state: robotMusicState,
          index: robotMusicIndex,
          queueLength: robotMusicQueue.length,
          currentTime: robotMusicTime.current,
          duration: robotMusicTime.duration,
          baseVolume: robotMusicBaseVolRef.current,
          duckRatio: robotMusicDuckRatio,
          note: robotMusicNote,
          hasAudio: Boolean(robotMusic.videoId),
          hasPrev: robotMusicIndex > 0,
          hasNext: robotMusicQueue.length > 1 && robotMusicIndex + 1 < robotMusicQueue.length,
          youtubeUrl: robotMusic.youtubeUrl || "",
          onTogglePlay: () => {
            const el = robotAudioPlayerRef.current;
            if (!el) return;
            if ((robotMusicState === "error" || el.error) && robotMusic?.videoId) {
              if (!canRetryYouTubeAudio(robotMusicRetryRef.current, robotMusic.videoId)) return;
              robotMusicPausedRef.current = false;
              robotMusicRetryRef.current.attempts = 1;
              setRobotMusicState("loading");
              setRobotMusicNote("");
              playAudioElementSrc(el, buildYouTubeAudioUrl(robotMusic.videoId, { retry: true }), {
                duckRatio: robotMusicDuckRatioRef.current,
                baseVolume: robotMusicBaseVolRef.current,
                onAutoplayBlocked: () => {
                  setRobotMusicState("paused");
                  setRobotMusicNote("Trình duyệt đang chặn tự phát — bấm ▶ để nghe ngay.");
                }
              });
              return;
            }
            if (el.paused) el.play().catch(() => {});
            else el.pause();
          },
          onPrev: playPrevRobotTrack,
          onNext: playNextRobotTrack,
          onStop: stopRobotMusic
        } : null}
        onToggleMute={() => {
          setRobotVoiceMicMuted(!robotVoiceMutedRef.current);
        }}
        onInterrupt={() => {
          if (robotGeminiLiveRef.current) {
            robotGeminiLiveRef.current.interrupt();
          } else {
            stopRobotSpeech();
            abortRef.current?.abort();
          }
          setRobotVoicePhase("listening");
        }}
        onClose={stopRobotVoiceMode}
      />
      <VoicePickerModal
        open={robotVoicePickerOpen}
        capabilities={capabilities}
        currentModel={robotTtsModel}
        sttLanguage={robotSttLanguage}
        onCancel={() => setRobotVoicePickerOpen(false)}
        onConfirm={(selectedModel, options) => {
          setRobotVoicePickerOpen(false);
          unlockMusicAudioContext();
          unlockMediaElement(robotAudioPlayerRef.current);
          if (options?.mode === "gemini-live" && options?.geminiLiveConfig) {
            startRobotGeminiLive(options.geminiLiveConfig);
            return;
          }
          robotTtsModelRef.current = selectedModel;
          setRobotTtsModel(selectedModel);
          if (!robotVoiceRef.current || robotGeminiLiveActiveRef.current) startRobotVoiceMode();
        }}
      />
    </div>
  );
}
