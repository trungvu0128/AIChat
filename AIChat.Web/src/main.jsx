import { useEffect, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import {
  ADMIN_UNAUTHORIZED_EVENT,
  REASONING_EFFORTS,
  activeAddOns,
  defaultChatSettings,
  deletePersistedChat,
  extractReadySpeechChunks,
  fetchAdminSession,
  fetchCapabilities,
  fetchPersistedChats,
  importPersistedChats,
  inferSpeechLanguage,
  logoutAdmin,
  normalizeSettings,
  patchPersistedChat,
  prefetchYouTubeAudio,
  savePersistedChat,
  streamReply,
  stripMarkdownForSpeech,
  synthesizeSpeech,
  transcribeAudio,
  visibleAssistantText,
  warmupVoiceEngine
} from "./chat-api";
import AdminLoginDialog from "./AdminLoginDialog";
import BrandMark, { AI_NAME } from "./BrandMark";
import ChatMarkdown from "./ChatMarkdown";
import ChatbotWidgetPage from "./ChatbotWidgetPage";
import RobotSystemPage from "./RobotSystemPage";
import SettingsPanel from "./SettingsPanel";
import ShopsPage from "./ShopsPage";
import VoiceOrbOverlay from "./VoiceOrbOverlay";
import VoicePickerModal from "./VoicePickerModal";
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
  loadSavedReminders,
  loadSkipVoicePicker,
  parseMusicAction,
  playAudioElementSrc,
  playChimeBell,
  playRecordingCue,
  recordUserMusicVolume,
  resetYouTubeRetryState,
  saveReminders,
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
import { ProductCards, QuoteDialog } from "./ProductCards";
import { isSupportedImage, readImage } from "./image-file";
import { quoteDraftFromMessage } from "./quote-draft";
import "./studio.css";

const STUDIO_VIEWS = [
  { id: "playground", label: "Playground" },
  { id: "shops", label: "Quản lý Shop" },
  { id: "chatbots", label: "Chatbot & Widget" },
  { id: "robot", label: "Robot & Hệ thống" }
];

const VIEW_IDS = new Set(STUDIO_VIEWS.map(v => v.id));

function readViewFromHash() {
  const hash = window.location.hash.replace(/^#/, "").trim().toLowerCase();
  return VIEW_IDS.has(hash) ? hash : "playground";
}

const storageKey = "aichat.studio.chats.v1";
const defaultsKey = "aichat.studio.defaults.v1";
const activeChatKey = "aichat.studio.activeChat.v1";
const newChatKey = "new-chat";
const messageClock = new Intl.DateTimeFormat("vi-VN", { hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
const messageDate = new Intl.DateTimeFormat("vi-VN", { year: "numeric", month: "2-digit", day: "2-digit" });

function loadDefaults() {
  try {
    const saved = JSON.parse(localStorage.getItem(defaultsKey) ?? "null");
    if (saved && typeof saved === "object") {
      return {
        name: "",
        context: typeof saved.context === "string" ? saved.context : "",
        settings: normalizeSettings(saved.settings)
      };
    }
  } catch {
    // Default workspace settings apply when storage is unavailable.
  }
  return { name: "", context: "", settings: normalizeSettings(defaultChatSettings) };
}

function loadChats() {
  try {
    const chats = JSON.parse(localStorage.getItem(storageKey) ?? "[]");
    if (Array.isArray(chats)) {
      return chats.filter(chat => typeof chat?.name === "string" && Array.isArray(chat.messages))
        .map(chat => ({
          ...chat,
          context: typeof chat.context === "string" ? chat.context : "",
          settings: normalizeSettings(chat.settings),
          id: chat.id ?? crypto.randomUUID()
        }));
    }
  } catch {
    // The workspace still works when browser storage is unavailable.
  }
  return [];
}

function loadActiveChatId(chats) {
  try {
    const savedId = localStorage.getItem(activeChatKey);
    if (savedId && chats.some(chat => chat.id === savedId)) return savedId;
  } catch {
    // Ignore storage errors when restoring the active chat.
  }
  return null;
}

function parseMessageDate(sentAt) {
  if (!sentAt) return null;
  const date = new Date(sentAt);
  return Number.isNaN(date.getTime()) ? null : date;
}

function relativeDay(date) {
  const today = new Date();
  const yesterday = new Date(today);
  yesterday.setDate(today.getDate() - 1);
  const day = date.toDateString();
  return day === today.toDateString() ? "Hôm nay"
    : day === yesterday.toDateString() ? "Hôm qua" : messageDate.format(date);
}

function chatTimestamp(chat) {
  const updated = parseMessageDate(chat.updatedAt);
  if (updated) return updated;
  const lastTimed = chat.messages.findLast(message => parseMessageDate(message?.sentAt));
  return parseMessageDate(lastTimed?.sentAt);
}

function historyGroupLabel(chat) {
  if (chat.pinned) return "Đã ghim";
  const date = chatTimestamp(chat);
  if (!date) return "Hôm nay";
  const now = new Date();
  const startOfToday = new Date(now.getFullYear(), now.getMonth(), now.getDate());
  const startOfChatDay = new Date(date.getFullYear(), date.getMonth(), date.getDate());
  const diffDays = Math.round((startOfToday - startOfChatDay) / 86_400_000);
  if (diffDays <= 0) return "Hôm nay";
  if (diffDays === 1) return "Hôm qua";
  if (diffDays <= 7) return "7 ngày trước";
  return "Cũ hơn";
}

function HistoryRow({ chat, selected, pending, onOpen, onRename, onTogglePin, onDelete }) {
  const name = chat.name.trim() || "Chat chưa đặt tên";
  const [editing, setEditing] = useState(false);
  const [draftName, setDraftName] = useState(name);
  const inputRef = useRef(null);

  useEffect(() => {
    if (editing) {
      inputRef.current?.focus();
      inputRef.current?.select();
    }
  }, [editing]);

  function startEdit() {
    setDraftName(name);
    setEditing(true);
  }

  function commitEdit() {
    const trimmed = draftName.trim();
    setEditing(false);
    if (trimmed && trimmed !== name) onRename(trimmed);
  }

  if (editing) {
    return <div className={`history-row editing${selected ? " selected" : ""}`}>
      <form className="history-rename-form" onSubmit={event => { event.preventDefault(); commitEdit(); }}>
        <input ref={inputRef} className="history-rename-input" value={draftName} maxLength={80}
          aria-label="Đổi tên cuộc trò chuyện"
          onChange={event => setDraftName(event.target.value)}
          onBlur={commitEdit}
          onKeyDown={event => {
            if (event.key === "Escape") {
              event.preventDefault();
              setEditing(false);
            }
          }} />
      </form>
    </div>;
  }

  return <div className={`history-row${selected ? " selected" : ""}${chat.pinned ? " pinned" : ""}`}>
    <button type="button" className="history-item" aria-current={selected ? "true" : undefined}
      onClick={onOpen} onDoubleClick={startEdit} title={name}>
      <span className="history-glyph" aria-hidden="true">
        {pending ? <span className="history-dot-live" role="status" aria-label="Đang trả lời" />
          : chat.pinned ? (
            <svg width="13" height="13" viewBox="0 0 16 16" fill="none">
              <path d="M9.8 2.2 13.8 6.2l-1.3 1.3-1-.4-2.8 2.8.5 2.4-1.1 1.1-2.4-2.4-3 3-.8-.8 3-3L2.5 7.8l1.1-1.1 2.4.5 2.8-2.8-.4-1L9.8 2.2Z" stroke="currentColor" strokeWidth="1.35" strokeLinejoin="round" />
            </svg>
          ) : (
            <svg width="14" height="14" viewBox="0 0 16 16" fill="none">
              <path d="M3 4.2A2.2 2.2 0 0 1 5.2 2h5.6A2.2 2.2 0 0 1 13 4.2v4.6a2.2 2.2 0 0 1-2.2 2.2H6.5L3.6 13.4c-.3.2-.6 0-.6-.4V4.2Z" stroke="currentColor" strokeWidth="1.35" strokeLinejoin="round" />
            </svg>
          )}
      </span>
      <span className="history-name">{name}</span>
    </button>
    <div className="history-actions">
      <button type="button" className={`history-action${chat.pinned ? " active" : ""}`} onClick={onTogglePin}
        aria-pressed={Boolean(chat.pinned)}
        aria-label={chat.pinned ? `Bỏ ghim ${name}` : `Ghim ${name}`}
        title={chat.pinned ? "Bỏ ghim" : "Ghim lên đầu"}>
        <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M9.8 2.2 13.8 6.2l-1.3 1.3-1-.4-2.8 2.8.5 2.4-1.1 1.1-2.4-2.4-3 3-.8-.8 3-3L2.5 7.8l1.1-1.1 2.4.5 2.8-2.8-.4-1L9.8 2.2Z" stroke="currentColor" strokeWidth="1.35" strokeLinejoin="round" />
        </svg>
      </button>
      <button type="button" className="history-action" onClick={startEdit}
        aria-label={`Đổi tên ${name}`} title="Đổi tên">
        <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M11.3 2.5a1.5 1.5 0 0 1 2.2 2.2l-7.6 7.6-3 .8.8-3 7.6-7.6Z" stroke="currentColor" strokeWidth="1.35" strokeLinejoin="round" />
        </svg>
      </button>
      <button type="button" className="history-action danger" onClick={onDelete}
        aria-label={`Xóa ${name}`} title="Xóa cuộc trò chuyện">
        <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true">
          <path d="M4.2 4.2l7.6 7.6M11.8 4.2l-7.6 7.6" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
        </svg>
      </button>
    </div>
  </div>;
}

function App() {
  const [chats, setChats] = useState(loadChats);
  const [dark, setDark] = useState(() => {
    try { return localStorage.getItem("aichat.studio.theme") === "dark"; } catch { return false; }
  });
  const [activeId, setActiveId] = useState(() => loadActiveChatId(chats));
  const [draft, setDraft] = useState(loadDefaults);
  const [adminSession, setAdminSession] = useState({
    loading: true,
    enabled: false,
    authenticated: true,
    hasUsers: false,
    hasAdminKey: false,
    user: null
  });
  const [capabilities, setCapabilities] = useState(null);
  const [sessions, setSessions] = useState({});
  const [contextOpen, setContextOpen] = useState(false);
  const [contextExpanded, setContextExpanded] = useState(false);
  const [activeView, setActiveView] = useState(readViewFromHash);
  const [selectedManageSiteKey, setSelectedManageSiteKey] = useState("");
  const [navOpen, setNavOpen] = useState(false);
  const [chatToDelete, setChatToDelete] = useState(null);
  const [quote, setQuote] = useState(null);
  const [storageError, setStorageError] = useState(false);
  const [recording, setRecording] = useState(false);
  const [micStarting, setMicStarting] = useState(false);
  const [transcribing, setTranscribing] = useState(false);
  const [voiceChatActive, setVoiceChatActive] = useState(false);
  const [voicePickerOpen, setVoicePickerOpen] = useState(false);
  const [voicePhase, setVoicePhase] = useState("listening");
  const [voiceMode, setVoiceMode] = useState(() => loadVoiceMode());
  const [activeLiveConfig, setActiveLiveConfig] = useState(() => loadGeminiLiveConfig());
  const voiceLevelRef = useRef(0);
  const [chatMusic, setChatMusic] = useState(null);
  const [chatMusicQueue, setChatMusicQueue] = useState([]);
  const [chatMusicIndex, setChatMusicIndex] = useState(0);
  const [chatMusicNote, setChatMusicNote] = useState("");
  const [chatMusicState, setChatMusicState] = useState("loading");
  const [chatMusicTime, setChatMusicTime] = useState({ current: 0, duration: 0 });
  const [chatReminders, setChatReminders] = useState(() => loadSavedReminders());
  const [chatReminderNow, setChatReminderNow] = useState(() => Date.now());
  const [chatReminderAlert, setChatReminderAlert] = useState(null);
  const chatMusicQueueRef = useRef([]);
  const chatMusicIndexRef = useRef(0);
  const chatMusicRetryRef = useRef({ videoId: "", attempts: 0, lastRetryAt: 0 });
  const chatMusicAutoSkipRef = useRef(0);
  const chatMusicRetryTimerRef = useRef(null);
  const chatAudioPlayerRef = useRef(null);
  const chatMusicBaseVolRef = useRef(1);
  const chatMusicDuckRatioRef = useRef(1);
  const chatMusicPausedRef = useRef(false);
  const [chatPttDucking, setChatPttDucking] = useState(false);
  const chatPttActiveRef = useRef(false);
  const chatPttTempUnmuteRef = useRef(false);
  const chatPttSendRef = useRef(false);
  const [voiceMuted, setVoiceMuted] = useState(false);
  const [voiceCaption, setVoiceCaption] = useState({ user: "", assistant: "" });
  const [voiceExtras, setVoiceExtras] = useState({ sources: [], products: [] });
  const [toolsOpen, setToolsOpen] = useState(false);
  const [historySearchOpen, setHistorySearchOpen] = useState(false);
  const [historyQuery, setHistoryQuery] = useState("");
  const requests = useRef(new Map());
  const recorderRef = useRef(null);
  const voiceChatRef = useRef(false);
  const voiceMutedRef = useRef(false);
  const voiceStreamRef = useRef(null);
  const voiceAudioCtxRef = useRef(null);
  const voiceVadSessionRef = useRef(null);
  const geminiLiveSessionRef = useRef(null);
  const geminiLiveActiveRef = useRef(false);
  const chatsRef = useRef(chats);
  chatsRef.current = chats;
  const voiceAudioElRef = useRef(null);
  const voicePlayerRef = useRef(null);
  const voicePlayStartedAtRef = useRef(0);
  const ttsAbortRef = useRef(null);
  const sttAbortRef = useRef(null);
  const unmountedRef = useRef(false);
  const voiceTurnSeqRef = useRef(0);
  const ttsQueueRef = useRef([]);
  const ttsDrainingRef = useRef(false);
  const ttsGenRef = useRef(0);
  const ttsPausedRef = useRef(false);
  const ttsResumeWaiterRef = useRef(null);
  const voiceSessionRef = useRef(null);
  const sendMessageRef = useRef(null);
  const toolsMenuRef = useRef(null);
  const imageInputRef = useRef(null);
  const composer = useRef(null);
  const scrollArea = useRef(null);
  const contextButton = useRef(null);
  const patchTimers = useRef(new Map());
  const postgresConnected = Boolean(capabilities?.postgres?.connected);
  const active = chats.find(chat => chat.id === activeId);
  const current = active ?? draft;
  const currentSettings = normalizeSettings(current.settings);
  const voiceSettingsRef = useRef(currentSettings);
  voiceSettingsRef.current = currentSettings;
  const chatRemindersRef = useRef(chatReminders);
  chatRemindersRef.current = chatReminders;
  const sessionKey = active?.id ?? newChatKey;
  const { input = "", attachment = null, pending = null, interrupted = null, status = "" } = sessions[sessionKey] ?? {};
  const visibleTurn = pending ?? interrupted;

  function loadAdminAndCapabilities(signal) {
    fetchAdminSession(signal)
      .then(session => {
        setAdminSession({
          loading: false,
          enabled: Boolean(session.enabled),
          authenticated: Boolean(session.authenticated),
          hasUsers: Boolean(session.hasUsers),
          hasAdminKey: Boolean(session.hasAdminKey),
          user: session.user ?? null
        });
      })
      .catch(() => setAdminSession({
        loading: false,
        enabled: false,
        authenticated: true,
        hasUsers: false,
        hasAdminKey: false,
        user: null
      }));
    fetchCapabilities(signal).then(setCapabilities).catch(() => {});
  }

  useEffect(() => {
    const controller = new AbortController();
    loadAdminAndCapabilities(controller.signal);
    return () => controller.abort();
  }, []);

  useEffect(() => {
    if (!adminSession.enabled || !adminSession.authenticated) return undefined;
    let checking = false;
    function onUnauthorized() {
      if (checking) return;
      checking = true;
      fetchAdminSession()
        .then(session => {
          setAdminSession({
            loading: false,
            enabled: Boolean(session.enabled),
            authenticated: Boolean(session.authenticated),
            hasUsers: Boolean(session.hasUsers),
            hasAdminKey: Boolean(session.hasAdminKey),
            user: session.user ?? null
          });
        })
        .catch(() => {})
        .finally(() => { checking = false; });
    }
    window.addEventListener(ADMIN_UNAUTHORIZED_EVENT, onUnauthorized);
    return () => window.removeEventListener(ADMIN_UNAUTHORIZED_EVENT, onUnauthorized);
  }, [adminSession.enabled, adminSession.authenticated]);

  useEffect(() => {
    function onHashChange() {
      setActiveView(readViewFromHash());
    }
    window.addEventListener("hashchange", onHashChange);
    return () => window.removeEventListener("hashchange", onHashChange);
  }, []);

  function navigateTo(view, siteKey) {
    if (typeof siteKey === "string") setSelectedManageSiteKey(siteKey);
    const nextView = VIEW_IDS.has(view) ? view : "playground";
    setActiveView(nextView);
    setNavOpen(false);
    if (window.location.hash !== `#${nextView}`) {
      window.history.replaceState(null, "", `#${nextView}`);
    }
  }

  function testShopInPlayground(siteKey) {
    updateField("settings", { ...currentSettings, siteKey: siteKey || "", useCatalog: true });
    navigateTo("playground", siteKey);
  }

  useEffect(() => {
    if (!postgresConnected) return;
    const controller = new AbortController();
    (async () => {
      try {
        let remote = await fetchPersistedChats("", controller.signal);
        if (remote.length === 0 && chats.length > 0) {
          await importPersistedChats(chats, controller.signal);
          remote = await fetchPersistedChats("", controller.signal);
        }
        if (controller.signal.aborted) return;
        setChats(remote);
        setActiveId(previous => (previous && remote.some(chat => chat.id === previous)) ? previous : loadActiveChatId(remote));
      } catch {
        // Keep browser history if Postgres sync fails temporarily.
      }
    })();
    return () => controller.abort();
  }, [postgresConnected]);

  useEffect(() => {
    saveReminders(chatReminders);
  }, [chatReminders]);

  useEffect(() => {
    const hasPending = chatReminders.some(item => !item.fired);
    if (!hasPending) return undefined;
    const timer = setInterval(() => {
      const now = Date.now();
      setChatReminderNow(now);
      const firedLabels = chatRemindersRef.current
        .filter(item => !item.fired && item.dueAt <= now)
        .map(item => ({ id: item.id, label: item.label }));
      if (firedLabels.length === 0) return;

      setChatReminders(prev => prev.map(item =>
        !item.fired && item.dueAt <= now ? { ...item, fired: true } : item
      ));
      const latest = firedLabels[firedLabels.length - 1];
      setChatReminderAlert(latest);
      playChimeBell();
      if (voiceChatRef.current) {
        const vs = voiceSettingsRef.current;
        const spokenReminder = formatReminderSpeech(latest.label, vs.sttLanguage);
        enqueueTts(spokenReminder, vs.sttLanguage, voiceSessionRef.current ?? sessionKey, vs.ttsModel || undefined);
      }
    }, 1000);
    return () => clearInterval(timer);
  }, [chatReminders]);

  const chatMusicDuckRatio = computeMusicDuckRatio({
    recording,
    micStarting,
    transcribing,
    aiBusy: Boolean(pending),
    aiSpeaking: voicePhase === "speaking",
    voiceOpen: voiceChatActive,
    voicePhase,
    voiceMuted,
    pttTempUnmute: chatPttDucking
  });
  chatMusicDuckRatioRef.current = chatMusicDuckRatio;

  useEffect(() => {
    clearTimeout(chatMusicRetryTimerRef.current);
    chatMusicRetryTimerRef.current = null;
    const el = chatAudioPlayerRef.current;
    if (!chatMusic) {
      resetYouTubeRetryState(chatMusicRetryRef.current, "");
      setChatMusicTime({ current: 0, duration: 0 });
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
    chatMusicPausedRef.current = false;
    resetYouTubeRetryState(chatMusicRetryRef.current, chatMusic.videoId ?? "");
    setChatMusicState(chatMusic.videoId ? "loading" : "error");
    setChatMusicTime({ current: 0, duration: 0 });
    if (!el || !chatMusic.videoId) return;
    el.dataset.musicActive = "1";
    const nextSrc = buildYouTubeAudioUrl(chatMusic.videoId);
    if (el.getAttribute("src") === nextSrc && !el.paused) {
      setChatMusicState("playing");
    }
    playAudioElementSrc(el, nextSrc, {
      duckRatio: chatMusicDuckRatioRef.current,
      baseVolume: chatMusicBaseVolRef.current,
      onAutoplayBlocked: () => {
        setChatMusicState("paused");
        setChatMusicNote("Trình duyệt đang chặn tự phát — bấm ▶ để nghe ngay.");
      }
    });
  }, [chatMusic]);

  useEffect(() => {
    const el = chatAudioPlayerRef.current;
    if (!el || !chatMusic) return;
    applyMusicDucking(el, chatMusicDuckRatio, chatMusicBaseVolRef.current);
  }, [chatMusicDuckRatio, chatMusic]);

  useEffect(() => {
    if (activeView === "robot") return;
    syncMusicMediaSession({
      track: chatMusic,
      state: chatMusicState,
      hasPrev: chatMusicIndex > 0,
      hasNext: chatMusicQueue.length > 1 && chatMusicIndex + 1 < chatMusicQueue.length,
      onPlay: () => { chatAudioPlayerRef.current?.play()?.catch(() => {}); },
      onPause: () => { chatAudioPlayerRef.current?.pause(); },
      onPrev: playPrevChatTrack,
      onNext: playNextChatTrack,
      onStop: stopChatMusic
    });
  }, [activeView, chatMusic, chatMusicState, chatMusicIndex, chatMusicQueue]);

  useEffect(() => {
    if (activeView !== "playground") return undefined;
    const onKeyDown = e => {
      if (e.code !== "Space" || e.repeat || e.ctrlKey || e.metaKey || e.altKey) return;
      if (isTypingTarget(e.target)) return;
      e.preventDefault();
      unlockMusicAudioContext();
      unlockMediaElement(chatAudioPlayerRef.current);
      if (voiceChatActive) {
        if (voiceMutedRef.current) {
          chatPttTempUnmuteRef.current = true;
          setChatPttDucking(true);
          setChatVoiceMicMuted(false);
        }
        return;
      }
      if (!recording && !micStarting && !transcribing && !requests.current.has(sessionKey) && !chatPttActiveRef.current) {
        chatPttActiveRef.current = true;
        chatPttSendRef.current = true;
        toggleRecording();
      }
    };
    const onKeyUp = e => {
      if (e.code !== "Space") return;
      if (chatPttTempUnmuteRef.current) {
        chatPttTempUnmuteRef.current = false;
        setChatPttDucking(false);
        setChatVoiceMicMuted(true, { flush: true });
      }
      if (chatPttActiveRef.current) {
        chatPttActiveRef.current = false;
        if (recorderRef.current?.state === "recording") {
          recorderRef.current.stop();
        }
      }
    };
    window.addEventListener("keydown", onKeyDown);
    window.addEventListener("keyup", onKeyUp);
    return () => {
      window.removeEventListener("keydown", onKeyDown);
      window.removeEventListener("keyup", onKeyUp);
    };
  }, [activeView, voiceChatActive, recording, micStarting, transcribing, sessionKey]);

  useEffect(() => {
    return () => {
      unmountedRef.current = true;
      clearTimeout(chatMusicRetryTimerRef.current);
      chatMusicRetryTimerRef.current = null;
      try {
        if (recorderRef.current?.state === "recording") recorderRef.current.stop();
        recorderRef.current?.stream?.getTracks().forEach(track => track.stop());
      } catch { /* Ignore cleanup errors on unmount. */ }
      stopVoiceChat();
    };
  }, []);

  useEffect(() => {
    if (!toolsOpen) return;
    function onPointerDown(event) {
      if (toolsMenuRef.current && !toolsMenuRef.current.contains(event.target)) {
        setToolsOpen(false);
      }
    }
    function onKeyDown(event) {
      if (event.key === "Escape") setToolsOpen(false);
    }
    document.addEventListener("pointerdown", onPointerDown);
    document.addEventListener("keydown", onKeyDown);
    return () => {
      document.removeEventListener("pointerdown", onPointerDown);
      document.removeEventListener("keydown", onKeyDown);
    };
  }, [toolsOpen]);

  useEffect(() => {
    document.documentElement.dataset.theme = dark ? "dark" : "light";
    document.querySelector('meta[name="theme-color"]').content = dark ? "#101113" : "#fafafa";
    try { localStorage.setItem("aichat.studio.theme", dark ? "dark" : "light"); } catch { /* Session theme still applies. */ }
  }, [dark]);

  useEffect(() => {
    try {
      localStorage.setItem(storageKey, JSON.stringify(chats));
      setStorageError(false);
    } catch {
      setStorageError(true);
    }
  }, [chats]);

  useEffect(() => {
    try {
      if (activeId) localStorage.setItem(activeChatKey, activeId);
      else localStorage.removeItem(activeChatKey);
    } catch { /* Ignore storage errors. */ }
    document.querySelector('.history-item[aria-current="true"]')?.scrollIntoView({ block: "nearest" });
  }, [activeId]);

  useEffect(() => {
    composer.current?.focus();
  }, []);

  useEffect(() => {
    if (scrollArea.current) {
      scrollArea.current.scrollTop = scrollArea.current.scrollHeight;
    }
  }, [activeId, active?.messages, pending, activeView]);

  function changeChat(id) {
    setActiveId(id);
    setNavOpen(false);
    composer.current?.focus();
  }

  function updateSession(id, changes) {
    setSessions(previous => ({ ...previous, [id]: { ...previous[id], ...changes } }));
  }

  function schedulePatchChat(id, patch) {
    if (!postgresConnected) return;
    const existing = patchTimers.current.get(id);
    if (existing) clearTimeout(existing);
    patchTimers.current.set(id, setTimeout(() => {
      patchTimers.current.delete(id);
      patchPersistedChat(id, patch).catch(() => {});
    }, 250));
  }

  function deleteChat(chat) {
    setChatToDelete(null);
    requests.current.get(chat.id)?.abort();
    requests.current.delete(chat.id);
    const remaining = chats.filter(item => item.id !== chat.id);
    setChats(items => items.filter(item => item.id !== chat.id));
    setSessions(previous => {
      const next = { ...previous };
      delete next[chat.id];
      return next;
    });
    if (activeId === chat.id) changeChat(remaining[0]?.id ?? null);
    if (postgresConnected) deletePersistedChat(chat.id).catch(() => {});
  }

  function updateField(field, value) {
    if (active) {
      setChats(items => items.map(chat => chat.id === activeId ? { ...chat, [field]: value } : chat));
      if (field === "name" || field === "context" || field === "settings") {
        schedulePatchChat(activeId, { [field]: value });
      }
    } else {
      setDraft(previous => ({ ...previous, [field]: value }));
    }
  }

  function renameChat(id, name) {
    setChats(items => items.map(chat => chat.id === id ? { ...chat, name } : chat));
    if (postgresConnected) patchPersistedChat(id, { name }).catch(() => {});
  }

  function togglePinChat(id) {
    const target = chats.find(chat => chat.id === id);
    if (!target) return;
    const nextPinned = !target.pinned;
    setChats(items => items.map(chat => chat.id === id ? { ...chat, pinned: nextPinned } : chat));
    if (postgresConnected) patchPersistedChat(id, { pinned: nextPinned }).catch(() => {});
  }

  function clearMemory() {
    if (!active) return;
    setChats(items => items.map(chat => chat.id === activeId ? { ...chat, memory: null } : chat));
    if (postgresConnected) patchPersistedChat(activeId, { clearMemory: true }).catch(() => {});
  }

  function saveDefaults() {
    try {
      localStorage.setItem(defaultsKey, JSON.stringify({ context: current.context, settings: currentSettings }));
    } catch { /* Ignore storage quota failures. */ }
  }

  function resetDefaults() {
    try { localStorage.removeItem(defaultsKey); } catch { /* Ignore storage errors. */ }
    updateField("settings", normalizeSettings(defaultChatSettings));
  }

  async function send(event) {
    event.preventDefault();
    await sendMessage(input);
  }

  async function sendMessage(rawText, { fromVoice = false, detectedLanguage } = {}) {
    const text = String(rawText ?? "").trim();
    const activeAttachment = fromVoice ? null : attachment;
    if (!text && !activeAttachment) return;
    unlockMusicAudioContext();
    if (!fromVoice) unlockMediaElement(chatAudioPlayerRef.current);
    const micDuckActive = fromVoice && voiceChatRef.current && (!voiceMutedRef.current || chatPttTempUnmuteRef.current);
    const sendDuckRatio = micDuckActive ? MUSIC_DUCK_SPEAKING : 1;
    chatMusicDuckRatioRef.current = sendDuckRatio;
    applyMusicDucking(chatAudioPlayerRef.current, sendDuckRatio, chatMusicBaseVolRef.current);
    if (requests.current.has(sessionKey)) {
      if (!fromVoice) return;
      requests.current.get(sessionKey)?.abort();
    }
    const quoteDraft = !fromVoice && active && quoteDraftFromMessage(text, active.messages);
    if (quoteDraft) {
      const photo = activeAttachment ?? active.messages.findLast(message => message.role === "user" && message.thumbnail)?.thumbnail;
      setQuote({ ...quoteDraft, photo, trigger: composer.current, sessionKey });
      updateSession(sessionKey, { status: "", interrupted: null });
      return;
    }
    let user = { role: "user", text: text || "Ảnh đã dán", sentAt: new Date().toISOString() };
    const chat = active ?? {
      id: crypto.randomUUID(),
      name: draft.name.trim() || user.text.slice(0, 48),
      context: draft.context,
      settings: normalizeSettings(draft.settings),
      updatedAt: user.sentAt,
      messages: []
    };

    if (!active) {
      setChats(items => [chat, ...items]);
      setActiveId(chat.id);
      setDraft(loadDefaults());
    }
    voiceSessionRef.current = chat.id;
    if (fromVoice) {
      setVoicePhase("thinking");
      setVoiceCaption({ user: text, assistant: "" });
      setVoiceExtras({ sources: [], products: [] });
    }
    const controller = new AbortController();
    requests.current.set(chat.id, controller);
    const isCurrentRequest = () => requests.current.get(chat.id) === controller;
    setSessions(previous => {
      const next = {
        ...previous,
        [chat.id]: {
          input: fromVoice ? previous[chat.id]?.input ?? "" : "",
          attachment: fromVoice ? previous[chat.id]?.attachment ?? null : null,
          pending: { user, reply: "", activity: "Đang xử lý yêu cầu…" },
          status: "Đang xử lý yêu cầu…"
        }
      };
      if (!active) delete next[newChatKey];
      return next;
    });
    let reply = "";
    let reasoningText = "";
    let activity = "Đang xử lý yêu cầu…";
    let spokenOffset = 0;
    const chatSettings = normalizeSettings(chat.settings);
    const preferredSttLang = chatSettings.sttLanguage;
    const ttsModel = chatSettings.ttsModel || undefined;
    const requestChat = fromVoice
      ? { ...chat, settings: { ...chatSettings, channel: "robot", thinkingEnabled: false, reasoningEffort: "none" } }
      : chat;
    const resolveTtsLang = sampleText => inferSpeechLanguage(sampleText, preferredSttLang)
      ?? (detectedLanguage && detectedLanguage !== "auto" ? detectedLanguage : undefined);
    try {
      const imageData = activeAttachment ? await readImage(activeAttachment) : undefined;
      if (activeAttachment) {
        const thumbnail = await createImageThumbnail(activeAttachment);
        controller.signal.throwIfAborted();
        if (thumbnail) {
          user = { ...user, thumbnail, imageOnly: !text };
          if (isCurrentRequest()) updateSession(chat.id, { pending: { user, reply, reasoning: reasoningText, activity } });
        }
      }
      const { memory, images, products, sources, actions, elapsedMs } = await streamReply(requestChat, { role: "user", text }, delta => {
        reply += delta;
        const visible = visibleAssistantText(reply);
        if (visible.trim()) activity = "";
        if (isCurrentRequest()) {
          updateSession(chat.id, {
            pending: { user, reply, reasoning: reasoningText, activity },
            status: activity || "Đang trả lời…"
          });
        }
        if (fromVoice && voiceChatRef.current && isCurrentRequest()) {
          setVoiceCaption({ user: text, assistant: visible });
          const { chunks, nextOffset } = extractReadySpeechChunks(visible, spokenOffset, {
            earlyFirstChunk: spokenOffset === 0
          });
          spokenOffset = nextOffset;
          for (const chunk of chunks) {
            enqueueTts(chunk, resolveTtsLang(chunk), chat.id, ttsModel);
          }
        }
      }, controller.signal, imageData, statusText => {
        activity = statusText;
        if (isCurrentRequest()) {
          updateSession(chat.id, { pending: { user, reply, reasoning: reasoningText, activity }, status: statusText });
        }
      }, reasoningChunk => {
        if (fromVoice || chatSettings.channel === "robot" || !isCurrentRequest()) return;
        reasoningText += reasoningChunk;
        if (!visibleAssistantText(reply).trim()) activity = "Đang suy nghĩ…";
        updateSession(chat.id, {
          pending: { user, reply, reasoning: reasoningText, activity },
          status: activity || "Đang trả lời…"
        });
      });
      controller.signal.throwIfAborted();
      if (!isCurrentRequest()) return;
      const finalVisible = visibleAssistantText(reply);
      if (!finalVisible.trim()) throw new Error("Mô hình trả về phản hồi trống. Hãy thử lại.");
      if (fromVoice && voiceChatRef.current) {
        const { chunks } = extractReadySpeechChunks(finalVisible, spokenOffset, { flush: true });
        for (const chunk of chunks) {
          enqueueTts(chunk, resolveTtsLang(chunk), chat.id, ttsModel);
        }
      }
      if (Array.isArray(actions) && actions.length > 0) {
        for (const act of actions) {
          const p = act?.parameters ?? {};
          if (act.type === "play_music") {
            const parsed = parseMusicAction(p);
            chatMusicAutoSkipRef.current = 0;
            chatMusicQueueRef.current = parsed.queue;
            chatMusicIndexRef.current = 0;
            setChatMusicQueue(parsed.queue);
            setChatMusicIndex(0);
            setChatMusicNote("");
            setChatMusic(parsed.track);
          } else if (act.type === "pause_music") {
            chatAudioPlayerRef.current?.pause();
          } else if (act.type === "resume_music") {
            chatAudioPlayerRef.current?.play()?.catch(() => {});
          } else if (act.type === "next_track") {
            playNextChatTrack();
          } else if (act.type === "prev_track") {
            playPrevChatTrack();
          } else if (act.type === "stop_media") {
            stopChatMusic();
          } else if (act.type === "set_reminder") {
            const sec = Math.max(5, Math.min(86400, Number(p.afterSeconds) || (Number(p.afterMinutes) || 1) * 60));
            const id = typeof crypto !== "undefined" && crypto.randomUUID ? crypto.randomUUID() : `rem-${Date.now()}-${Math.random()}`;
            setChatReminders(prev => [
              ...prev,
              { id, label: p.label || "Nhắc nhở", totalSeconds: sec, dueAt: Date.now() + sec * 1000, fired: false }
            ]);
          }
        }
      }
      const assistantMessage = {
        role: "assistant",
        text: finalVisible,
        ...(reasoningText.trim() && !fromVoice ? { reasoning: reasoningText } : {}),
        images,
        products,
        sources,
        elapsedMs,
        sentAt: new Date().toISOString()
      };
      if (fromVoice && voiceChatRef.current) {
        setVoiceExtras({ sources: sources ?? [], products: products ?? [] });
      }
      const persistedChat = {
        ...chat,
        updatedAt: user.sentAt,
        memory,
        messages: [...chat.messages, user, assistantMessage]
      };
      setChats(items => items.map(item => item.id === chat.id ? persistedChat : item));
      if (postgresConnected) savePersistedChat(persistedChat).catch(() => {});
      updateSession(chat.id, { status: fromVoice && voiceChatRef.current ? "Đang nói… (nói chen để ngắt)" : "Đã nhận phản hồi." });
    } catch (error) {
      if (isCurrentRequest()) {
        const nextStatus = controller.signal.aborted
          ? (fromVoice && voiceChatRef.current ? "Đã ngắt giọng — đang nghe bạn nói…" : "Đã dừng phản hồi.")
          : error.name === "TimeoutError" ? "Phản hồi quá thời gian. Hãy thử lại." : error.message;
        const cleanReply = visibleAssistantText(reply);
        updateSession(chat.id, {
          input: fromVoice ? input : rawText,
          attachment: activeAttachment,
          status: nextStatus,
          interrupted: cleanReply.trim() ? { user, reply: cleanReply } : null
        });
      }
    } finally {
      if (isCurrentRequest()) {
        requests.current.delete(chat.id);
        updateSession(chat.id, { pending: null });
      }
    }
  }
  sendMessageRef.current = sendMessage;

  function attachImageFile(file) {
    if (!file || requests.current.has(sessionKey)) return;
    if (!isSupportedImage(file)) {
      updateSession(sessionKey, { status: "Hãy chọn ảnh PNG, JPEG hoặc WebP có dung lượng tối đa 4 MB." });
      return;
    }
    updateSession(sessionKey, { attachment: file, status: "" });
  }

  function pasteImage(event) {
    if (requests.current.has(sessionKey)) return;
    const image = Array.from(event.clipboardData.files).find(file => file.type.startsWith("image/"));
    if (!image) return;
    event.preventDefault();
    attachImageFile(image);
  }

  function stopChatMusic() {
    clearTimeout(chatMusicRetryTimerRef.current);
    chatMusicRetryTimerRef.current = null;
    chatMusicQueueRef.current = [];
    chatMusicIndexRef.current = 0;
    setChatMusic(null);
    setChatMusicQueue([]);
    setChatMusicIndex(0);
    setChatMusicNote("");
  }

  function playNextChatTrack() {
    const queue = chatMusicQueueRef.current;
    if (queue.length === 0) return;
    const nextIdx = chatMusicIndexRef.current + 1;
    if (nextIdx >= queue.length) {
      setChatMusicNote("Đã phát hết danh sách nhạc.");
      return;
    }
    chatMusicIndexRef.current = nextIdx;
    setChatMusicIndex(nextIdx);
    setChatMusicNote("");
    setChatMusic(queue[nextIdx]);
  }

  function playPrevChatTrack() {
    const queue = chatMusicQueueRef.current;
    if (queue.length === 0) return;
    const prevIdx = chatMusicIndexRef.current - 1;
    if (prevIdx < 0) {
      const el = chatAudioPlayerRef.current;
      if (el && Number.isFinite(el.currentTime)) {
        el.currentTime = 0;
        el.play?.().catch(() => {});
      }
      return;
    }
    chatMusicIndexRef.current = prevIdx;
    setChatMusicIndex(prevIdx);
    setChatMusicNote("");
    setChatMusic(queue[prevIdx]);
  }

  function prefetchNextChatTrack() {
    const queue = chatMusicQueueRef.current;
    const nextTrack = queue[chatMusicIndexRef.current + 1];
    if (nextTrack?.videoId) prefetchYouTubeAudio(nextTrack.videoId);
  }

  async function toggleRecording() {
    if (requests.current.has(sessionKey) || transcribing || micStarting) return;
    if (recording) {
      recorderRef.current?.stop();
      return;
    }
    if (!navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === "undefined") {
      updateSession(sessionKey, { status: "Trình duyệt chưa hỗ trợ ghi âm micro." });
      return;
    }

    const targetSession = sessionKey;
    const targetLanguage = currentSettings.sttLanguage;
    unlockMusicAudioContext();
    unlockMediaElement(chatAudioPlayerRef.current);
    warmupVoiceEngine();
    setMicStarting(true);
    applyMusicDucking(chatAudioPlayerRef.current, MUSIC_DUCK_RECORDING, chatMusicBaseVolRef.current);
    try {
      const stream = await navigator.mediaDevices.getUserMedia(PTT_MIC_CONSTRAINTS);
      const mimeType = ["audio/webm;codecs=opus", "audio/webm", "audio/mp4"]
        .find(type => MediaRecorder.isTypeSupported(type));
      const recorder = mimeType ? new MediaRecorder(stream, { mimeType }) : new MediaRecorder(stream);
      const chunks = [];
      recorderRef.current = recorder;

      recorder.ondataavailable = event => {
        if (event.data && event.data.size > 0) chunks.push(event.data);
      };

      recorder.onstop = async () => {
        stream.getTracks().forEach(track => track.stop());
        recorderRef.current = null;
        setRecording(false);
        if (!unmountedRef.current) playRecordingCue("end");
        const type = recorder.mimeType || "audio/webm";
        const ext = type.includes("mp4") ? "m4a" : type.includes("ogg") ? "ogg" : "webm";
        const blob = new Blob(chunks, { type });
        if (blob.size === 0) {
          updateSession(targetSession, { status: "Chưa thu được âm thanh." });
          return;
        }
        setTranscribing(true);
        updateSession(targetSession, { status: "Đang chuyển giọng nói thành văn bản…" });
        try {
          const file = new File([blob], `voice-${Date.now()}.${ext}`, { type });
          const result = await transcribeAudio(file, { language: targetLanguage });
          const spoken = (result.text ?? "").trim();
          const shouldAutoSend = chatPttSendRef.current;
          chatPttSendRef.current = false;
          if (!spoken) {
            updateSession(targetSession, { status: "Không nghe rõ nội dung. Hãy thử nói lại." });
            return;
          }
          if (shouldAutoSend) {
            await sendMessageRef.current?.(spoken, { detectedLanguage: result.language });
            return;
          }
          setSessions(previous => {
            const prevInput = previous[targetSession]?.input ?? "";
            const nextInput = prevInput.trim() ? `${prevInput.trimEnd()} ${spoken}` : spoken;
            return { ...previous, [targetSession]: { ...previous[targetSession], input: nextInput, status: "Đã chép giọng nói vào ô nhập." } };
          });
          composer.current?.focus();
        } catch (error) {
          updateSession(targetSession, { status: error.message });
        } finally {
          setTranscribing(false);
        }
      };

      recorder.start();
      playRecordingCue("start");
      setRecording(true);
      setMicStarting(false);
      updateSession(targetSession, { status: "Đang ghi âm… Nhấn lại nút Nói để dừng." });
    } catch (error) {
      setMicStarting(false);
      setRecording(false);
      updateSession(targetSession, { status: error?.name === "NotAllowedError" ? "Bạn chưa cấp quyền dùng micro." : "Không mở được micro." });
    }
  }

  function stopTtsPlayback() {
    ttsPausedRef.current = false;
    const resolveWaiter = ttsResumeWaiterRef.current;
    ttsResumeWaiterRef.current = null;
    resolveWaiter?.();
    ttsGenRef.current += 1;
    ttsAbortRef.current?.abort();
    ttsAbortRef.current = null;
    ttsQueueRef.current = [];
    const player = voiceAudioElRef.current ?? voicePlayerRef.current;
    if (player) {
      try {
        player.onended = null;
        player.onerror = null;
        player.onpause = null;
        player.pause();
        player.currentTime = 0;
        if (player.src?.startsWith("blob:")) URL.revokeObjectURL(player.src);
      } catch { /* Ignore audio stop errors. */ }
    }
    voiceAudioElRef.current = null;
    ttsDrainingRef.current = false;
  }

  function pauseTtsPlayback() {
    ttsPausedRef.current = true;
    const player = voiceAudioElRef.current;
    if (player && !player.paused) {
      try {
        player.pause();
      } catch { /* Ignore pause errors. */ }
    }
  }

  function resumeTtsPlayback(targetSession) {
    if (!ttsPausedRef.current) return false;
    ttsPausedRef.current = false;
    const resolveWaiter = ttsResumeWaiterRef.current;
    ttsResumeWaiterRef.current = null;
    resolveWaiter?.();

    const activeTarget = targetSession ?? voiceSessionRef.current ?? sessionKey;
    const activeAudio = voiceAudioElRef.current;
    if (activeAudio && activeAudio.paused && !activeAudio.ended) {
      activeAudio.volume = 1;
      voicePlayStartedAtRef.current = performance.now();
      setVoicePhase("speaking");
      const micActive = voiceChatRef.current && (!voiceMutedRef.current || chatPttTempUnmuteRef.current);
      const resumeDuckRatio = micActive ? MUSIC_DUCK_SPEAKING : 1;
      applyMusicDucking(chatAudioPlayerRef.current, resumeDuckRatio, chatMusicBaseVolRef.current);
      updateSession(activeTarget, { status: "Đang nói… (nói chen để ngắt)" });
      activeAudio.play().catch(() => {});
      return true;
    }

    if (ttsDrainingRef.current || ttsQueueRef.current.length > 0 || requests.current.has(activeTarget)) {
      setVoicePhase("thinking");
      updateSession(activeTarget, { status: "Đang tạo giọng nói…" });
      if (!ttsDrainingRef.current && ttsQueueRef.current.length > 0) {
        drainTtsQueue(activeTarget);
      }
      return true;
    }

    return false;
  }

  function interruptVoiceReply() {
    stopTtsPlayback();
    const activeReqKey = voiceSessionRef.current ?? sessionKey;
    requests.current.get(activeReqKey)?.abort();
  }

  async function drainTtsQueue(targetSession) {
    if (ttsDrainingRef.current) return;
    ttsDrainingRef.current = true;
    const gen = ttsGenRef.current;
    try {
      while (voiceChatRef.current && ttsGenRef.current === gen && ttsQueueRef.current.length > 0) {
        const item = ttsQueueRef.current.shift();
        if (!item || item.gen !== gen) continue;
        if (!voiceAudioElRef.current && !ttsPausedRef.current) {
          updateSession(targetSession, { status: "Đang tạo giọng nói…" });
        }
        const blob = await item.promise;
        if (!voiceChatRef.current || ttsGenRef.current !== gen) break;
        const url = URL.createObjectURL(blob);
        await new Promise((resolve, reject) => {
          const audio = voicePlayerRef.current ?? new Audio();
          voicePlayerRef.current = audio;
          voiceAudioElRef.current = audio;
          let settled = false;
          const finish = err => {
            if (settled) return;
            settled = true;
            audio.onended = null;
            audio.onerror = null;
            audio.onpause = null;
            if (voiceAudioElRef.current === audio) voiceAudioElRef.current = null;
            URL.revokeObjectURL(url);
            if (err) reject(err);
            else resolve();
          };
          audio.onended = () => finish();
          audio.onerror = () => finish(new Error("Không phát được audio TTS trên trình duyệt."));
          audio.onpause = () => { if (audio.ended || ttsGenRef.current !== gen) finish(); };
          audio.src = url;
          audio.volume = 1;

          const startChunkPlayback = () => {
            if (!voiceChatRef.current || ttsGenRef.current !== gen) {
              finish();
              return;
            }
            voicePlayStartedAtRef.current = performance.now();
            setVoicePhase("speaking");
            const micActive = voiceChatRef.current && (!voiceMutedRef.current || chatPttTempUnmuteRef.current);
            const speakDuckRatio = micActive ? MUSIC_DUCK_SPEAKING : 1;
            applyMusicDucking(chatAudioPlayerRef.current, speakDuckRatio, chatMusicBaseVolRef.current);
            updateSession(targetSession, { status: "Đang nói… (nói chen để ngắt)" });
            audio.play().catch(err => finish(err));
          };

          if (ttsPausedRef.current) {
            new Promise(waitResolve => {
              ttsResumeWaiterRef.current = waitResolve;
            }).then(startChunkPlayback);
          } else {
            startChunkPlayback();
          }
        });
      }
    } catch (error) {
      if (ttsGenRef.current === gen && error?.name !== "AbortError" && voiceChatRef.current) {
        updateSession(targetSession, { status: error?.message || "Lỗi phát giọng nói." });
      }
    } finally {
      if (ttsGenRef.current === gen) {
        ttsDrainingRef.current = false;
        if (ttsQueueRef.current.length === 0) ttsAbortRef.current = null;
        if (voiceChatRef.current && !ttsPausedRef.current && !sttAbortRef.current && !requests.current.has(targetSession)) {
          setVoicePhase("listening");
          updateSession(targetSession, { status: "Đang lắng nghe… Nói để trò chuyện" });
        }
      }
    }
  }

  function enqueueTts(text, language, targetSession, model) {
    const clean = stripMarkdownForSpeech(text);
    if (!clean) return;
    if (!ttsAbortRef.current || ttsAbortRef.current.signal.aborted) {
      ttsAbortRef.current = new AbortController();
    }
    const gen = ttsGenRef.current;
    const promise = synthesizeSpeech(clean, {
      model,
      language,
      signal: ttsAbortRef.current.signal
    });
    promise.catch(() => {});
    ttsQueueRef.current.push({ promise, gen });
    drainTtsQueue(targetSession);
  }

  function stopVoiceChat() {
    voiceChatRef.current = false;
    voiceMutedRef.current = false;
    setChatPttDucking(false);
    setVoiceChatActive(false);
    setVoiceMuted(false);
    setVoicePhase("listening");
    voiceLevelRef.current = 0;
    setVoiceCaption({ user: "", assistant: "" });
    setVoiceExtras({ sources: [], products: [] });
    voiceTurnSeqRef.current += 1;
    sttAbortRef.current?.abort();
    sttAbortRef.current = null;
    if (geminiLiveSessionRef.current) {
      const live = geminiLiveSessionRef.current;
      geminiLiveSessionRef.current = null;
      geminiLiveActiveRef.current = false;
      live.dispose?.();
    }
    if (voiceVadSessionRef.current) {
      const session = voiceVadSessionRef.current;
      voiceVadSessionRef.current = null;
      session.dispose?.().catch(() => {});
    }
    if (voiceStreamRef.current) {
      voiceStreamRef.current.getTracks().forEach(track => track.stop());
      voiceStreamRef.current = null;
    }
    if (voiceAudioCtxRef.current) {
      if (voiceAudioCtxRef.current.state !== "closed") {
        voiceAudioCtxRef.current.close().catch(() => {});
      }
      voiceAudioCtxRef.current = null;
    }
    if (voicePlayerRef.current) {
      voicePlayerRef.current.volume = 1;
    }
    interruptVoiceReply();
    const el = chatAudioPlayerRef.current;
    if (el) {
      applyMusicDucking(el, 1, chatMusicBaseVolRef.current);
      if (!chatMusicPausedRef.current) {
        setTimeout(() => {
          if (chatAudioPlayerRef.current && chatAudioPlayerRef.current.paused && !chatMusicPausedRef.current) {
            chatAudioPlayerRef.current.play().catch(() => {});
          }
        }, 80);
      }
    }
  }

  async function setChatVoiceMicMuted(next, { flush = false } = {}) {
    const activeTarget = voiceSessionRef.current ?? sessionKey;
    voiceMutedRef.current = next;
    setVoiceMuted(next);
    if (next) {
      if (!flush) {
        setVoicePhase(prev => (prev === "recording" ? "listening" : prev));
      }
      voiceLevelRef.current = 0;
      if (voiceAudioElRef.current) voiceAudioElRef.current.volume = 1;
      chatMusicDuckRatioRef.current = 1;
      applyMusicDucking(chatAudioPlayerRef.current, 1, chatMusicBaseVolRef.current);
      try {
        geminiLiveSessionRef.current?.setMuted?.(true);
        await voiceVadSessionRef.current?.setMuted?.(true, { flush });
      } catch { /* Ignore mute errors. */ }
      return;
    }

    const activeRatio = computeMusicDuckRatio({
      recording,
      micStarting,
      transcribing,
      aiBusy: Boolean(pending),
      aiSpeaking: voicePhase === "speaking",
      voiceOpen: voiceChatRef.current,
      voicePhase,
      voiceMuted: false,
      pttTempUnmute: chatPttTempUnmuteRef.current
    });
    chatMusicDuckRatioRef.current = activeRatio;
    applyMusicDucking(chatAudioPlayerRef.current, activeRatio, chatMusicBaseVolRef.current);
    try {
      if (geminiLiveSessionRef.current) {
        geminiLiveSessionRef.current.setMuted?.(false);
      } else {
        await voiceVadSessionRef.current?.setMuted?.(false);
      }
    } catch (error) {
      if (voiceChatRef.current && !voiceMutedRef.current) {
        voiceMutedRef.current = true;
        setVoiceMuted(true);
        chatPttTempUnmuteRef.current = false;
        setChatPttDucking(false);
        chatMusicDuckRatioRef.current = 1;
        applyMusicDucking(chatAudioPlayerRef.current, 1, chatMusicBaseVolRef.current);
        updateSession(activeTarget, {
          status: error?.name === "NotAllowedError" ? "Bạn chưa cấp quyền dùng micro." : "Không mở lại được micro."
        });
      }
    }
  }

  async function startGeminiLiveChat(liveConfig) {
    stopVoiceChat();
    const targetSession = sessionKey;
    voiceSessionRef.current = targetSession;
    unlockMusicAudioContext();
    unlockMediaElement(chatAudioPlayerRef.current);

    setVoiceMode("gemini-live");
    setActiveLiveConfig(liveConfig);
    voiceChatRef.current = true;
    geminiLiveActiveRef.current = true;
    voiceMutedRef.current = false;
    setVoiceMuted(false);
    setVoicePhase("connecting");
    setVoiceCaption({ user: "", assistant: "" });
    setVoiceExtras({ sources: [], products: [] });
    setVoiceChatActive(true);
    applyMusicDucking(chatAudioPlayerRef.current, MUSIC_DUCK_LISTENING, chatMusicBaseVolRef.current);
    updateSession(targetSession, { status: `Đang kết nối Gemini Live (${liveConfig.model})…` });

    const persistLiveTurn = ({ user: uText, assistant: aText }) => {
      const chatId = voiceSessionRef.current;
      if (!chatId || (!uText && !aText)) return;
      const nowIso = new Date().toISOString();
      const targetChat = chatsRef.current.find(c => c.id === chatId);
      if (!targetChat) return;
      const additions = [];
      if (uText) additions.push({ role: "user", text: uText, sentAt: nowIso });
      if (aText) additions.push({ role: "assistant", text: aText, sentAt: nowIso });
      if (additions.length === 0) return;
      const updated = {
        ...targetChat,
        updatedAt: nowIso,
        messages: [...targetChat.messages, ...additions]
      };
      setChats(items => items.map(item => item.id === chatId ? updated : item));
      if (postgresConnected) savePersistedChat(updated).catch(() => {});
    };

    try {
      const session = await createGeminiLiveSession(liveConfig, {
        channel: currentSettings.channel || "web",
        siteKey: currentSettings.siteKey || "",
        isMuted: () => voiceMutedRef.current,
        onPhase: nextPhase => {
          if (!voiceChatRef.current) return;
          setVoicePhase(nextPhase);
          if (!voiceMutedRef.current) {
            const ratio = nextPhase === "speaking" ? MUSIC_DUCK_SPEAKING : MUSIC_DUCK_LISTENING;
            applyMusicDucking(chatAudioPlayerRef.current, ratio, chatMusicBaseVolRef.current);
          }
        },
        onLevel: level => {
          voiceLevelRef.current = level;
        },
        onStatus: text => {
          if (voiceChatRef.current) updateSession(targetSession, { status: text });
        },
        onTranscript: caption => {
          if (voiceChatRef.current) setVoiceCaption(caption);
        },
        onTurnComplete: turn => {
          persistLiveTurn(turn);
        },
        onError: message => {
          if (voiceChatRef.current) {
            updateSession(targetSession, { status: message });
          }
        },
        onClose: () => {
          if (geminiLiveActiveRef.current) {
            stopVoiceChat();
            updateSession(targetSession, { status: "Phiên Gemini Live đã kết thúc." });
          }
        }
      });
      if (!voiceChatRef.current || !geminiLiveActiveRef.current) {
        session.dispose();
        return;
      }
      geminiLiveSessionRef.current = session;
    } catch (error) {
      stopVoiceChat();
      updateSession(targetSession, {
        status: error?.name === "NotAllowedError"
          ? "Bạn chưa cấp quyền dùng micro."
          : (error?.message || "Không khởi động được Gemini Live.")
      });
    }
  }

  async function toggleVoiceChat() {
    if (voiceChatRef.current) {
      stopVoiceChat();
      updateSession(sessionKey, { status: "Đã tắt chế độ nói chuyện." });
      return;
    }
    setVoiceMode("standard");
    if (recording) recorderRef.current?.stop();
    if (!navigator.mediaDevices?.getUserMedia || !(window.AudioContext || window.webkitAudioContext)) {
      updateSession(sessionKey, { status: "Trình duyệt chưa hỗ trợ ghi âm micro." });
      return;
    }

    const targetSession = sessionKey;
    voiceSessionRef.current = targetSession;
    unlockMusicAudioContext();
    unlockMediaElement(chatAudioPlayerRef.current);
    warmupVoiceEngine({ force: true });
    preloadVoiceVad();
    // Unlock a reusable Audio element synchronously inside the user gesture for mobile/browser autoplay.
    if (!voicePlayerRef.current) voicePlayerRef.current = new Audio();
    try {
      voicePlayerRef.current.src = "data:audio/wav;base64,UklGRigAAABXQVZFZm10IBIAAAABAAEARKwAAIhYAQACABAAAABkYXRhAgAAAAEA";
      voicePlayerRef.current.play().then(() => voicePlayerRef.current?.pause()).catch(() => {});
    } catch { /* Ignore autoplay unlock probe errors. */ }

    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    const audioCtx = AudioCtx ? new AudioCtx() : null;
    if (audioCtx) {
      voiceAudioCtxRef.current = audioCtx;
      if (audioCtx.state === "suspended") audioCtx.resume().catch(() => {});
    }

    try {
      const stream = await navigator.mediaDevices.getUserMedia(FULL_DUPLEX_MIC_CONSTRAINTS);
      voiceStreamRef.current = stream;
      voiceChatRef.current = true;
      voiceMutedRef.current = false;
      setVoiceMuted(false);
      setVoicePhase("thinking");
      setVoiceCaption({ user: "", assistant: "" });
      setVoiceExtras({ sources: [], products: [] });
      setVoiceChatActive(true);
      applyMusicDucking(chatAudioPlayerRef.current, MUSIC_DUCK_LISTENING, chatMusicBaseVolRef.current);
      updateSession(targetSession, { status: "Đang khởi động bộ nhận diện giọng nói…" });

      if (!audioCtx) throw new Error("AudioContext unavailable");
      if (audioCtx.state === "suspended") audioCtx.resume().catch(() => {});

      let cueEchoGraceUntil = 0;

      const vadSession = await createVoiceSession(stream, {
        audioContext: audioCtx,
        acquireStream: () => navigator.mediaDevices.getUserMedia(FULL_DUPLEX_MIC_CONSTRAINTS),
        onStreamChange: nextStream => {
          voiceStreamRef.current = nextStream;
        },
        getAudioState: () => ({
          isAssistantPlaying: !ttsPausedRef.current && (Boolean(voiceAudioElRef.current) || ttsDrainingRef.current),
          playStartedAt: voicePlayStartedAtRef.current,
          cueEchoGraceUntil
        }),
        isMuted: () => voiceMutedRef.current,
        onLevel: level => {
          voiceLevelRef.current = level;
        },
        onSoftDuck: () => {
          if (voiceMutedRef.current && !chatPttTempUnmuteRef.current) return;
          if (voiceAudioElRef.current) voiceAudioElRef.current.volume = 0.15;
          applyMusicDucking(chatAudioPlayerRef.current, MUSIC_DUCK_RECORDING, chatMusicBaseVolRef.current);
        },
        onDuckRestore: () => {
          if (voiceAudioElRef.current) voiceAudioElRef.current.volume = 1;
          const micActive = voiceChatRef.current && (!voiceMutedRef.current || chatPttTempUnmuteRef.current);
          const targetRatio = micActive
            ? (voiceAudioElRef.current ? MUSIC_DUCK_SPEAKING : chatMusicDuckRatioRef.current)
            : 1;
          applyMusicDucking(chatAudioPlayerRef.current, targetRatio, chatMusicBaseVolRef.current);
        },
        onHardInterrupt: () => {
          if (voiceAudioElRef.current) voiceAudioElRef.current.volume = 1;
          sttAbortRef.current?.abort();
          pauseTtsPlayback();
        },
        onSpeechStart: () => {
          if (!voiceChatRef.current || (voiceMutedRef.current && !chatPttTempUnmuteRef.current)) return;
          voiceTurnSeqRef.current += 1;
          applyMusicDucking(chatAudioPlayerRef.current, MUSIC_DUCK_RECORDING, chatMusicBaseVolRef.current);
          playRecordingCue("start");
          setVoicePhase("recording");
          updateSession(voiceSessionRef.current ?? targetSession, { status: "Đang nghe bạn nói…" });
        },
        onSpeechMisfire: () => {
          if (!voiceChatRef.current) return;
          const activeTarget = voiceSessionRef.current ?? targetSession;
          if (resumeTtsPlayback(activeTarget)) return;
          const isBusy = Boolean(voiceAudioElRef.current) || ttsDrainingRef.current
            || requests.current.has(activeTarget) || Boolean(sttAbortRef.current);
          if (!isBusy) {
            setVoicePhase("listening");
            const micActive = !voiceMutedRef.current || chatPttTempUnmuteRef.current;
            applyMusicDucking(chatAudioPlayerRef.current, micActive ? chatMusicDuckRatioRef.current : 1, chatMusicBaseVolRef.current);
            updateSession(activeTarget, { status: "Đang lắng nghe… Nói để trò chuyện" });
          }
        },
        onSpeechEnd: async wavBlob => {
          const turnSeq = voiceTurnSeqRef.current;
          if (!voiceChatRef.current) return;
          playRecordingCue("end");
          cueEchoGraceUntil = performance.now() + VOICE_CUE_ECHO_GRACE_MS;
          setVoicePhase("thinking");
          const sttAc = new AbortController();
          sttAbortRef.current = sttAc;
          const activeTarget = voiceSessionRef.current ?? targetSession;
          updateSession(activeTarget, { status: "Đang nhận diện giọng nói…" });
          try {
            warmupVoiceEngine();
            const file = new File([wavBlob], `voice-${Date.now()}.wav`, { type: "audio/wav" });
            const res = await transcribeAudio(file, { language: voiceSettingsRef.current.sttLanguage, signal: sttAc.signal });
            if (!voiceChatRef.current || turnSeq !== voiceTurnSeqRef.current) return;
            const spoken = (res.text ?? "").trim();
            if (spoken) {
              interruptVoiceReply();
              await sendMessageRef.current?.(spoken, { fromVoice: true, detectedLanguage: res.language });
            } else {
              if (resumeTtsPlayback(activeTarget)) return;
              setVoicePhase("listening");
              updateSession(activeTarget, { status: "Không nghe rõ chữ — mời bạn nói lại…" });
            }
          } catch (err) {
            if (err?.name !== "AbortError" && voiceChatRef.current && turnSeq === voiceTurnSeqRef.current) {
              if (resumeTtsPlayback(activeTarget)) return;
              setVoicePhase("listening");
              updateSession(activeTarget, { status: err.message });
            }
          } finally {
            if (sttAbortRef.current === sttAc) sttAbortRef.current = null;
          }
        },
        onDeviceLost: () => {
          if (!voiceChatRef.current) return;
          stopVoiceChat();
          updateSession(voiceSessionRef.current ?? targetSession, { status: "Micro đã bị ngắt kết nối." });
        }
      });

      if (!voiceChatRef.current) {
        await vadSession.dispose();
        return;
      }
      voiceVadSessionRef.current = vadSession;
      setVoicePhase("listening");
      if (voiceMutedRef.current) {
        vadSession.setMuted?.(true).catch(() => {});
      }
      updateSession(voiceSessionRef.current ?? targetSession, { status: "Đang lắng nghe… Nói để trò chuyện" });
    } catch (error) {
      stopVoiceChat();
      updateSession(targetSession, {
        status: error?.name === "NotAllowedError" ? "Bạn chưa cấp quyền dùng micro." : "Không mở được micro."
      });
    }
  }

  const messages = active?.messages ?? [];
  const enabledAddOnsCount = activeAddOns(currentSettings.addOns).length;
  const topbarBadges = [];
  if (currentSettings.channel === "robot") topbarBadges.push("Robot");
  else if (currentSettings.channel === "api") topbarBadges.push("API");
  if (currentSettings.domain.trim()) topbarBadges.push(currentSettings.domain.trim());
  if (currentSettings.siteKey) topbarBadges.push(`Shop: ${currentSettings.siteKey}`);
  if (!currentSettings.useCatalog) topbarBadges.push("Catalog tắt");
  else if (currentSettings.catalogKinds.length < 3) {
    const labels = { product: "SP", service: "DV", knowledge: "KT" };
    topbarBadges.push(currentSettings.catalogKinds.map(kind => labels[kind] ?? kind).join(" · "));
  }
  if (currentSettings.useWebSearch) topbarBadges.push("Web Search");
  if (currentSettings.channel !== "robot") {
    if (!currentSettings.thinkingEnabled) topbarBadges.push("Thinking tắt");
    else {
      const effLabel = REASONING_EFFORTS.find(e => e.value === currentSettings.reasoningEffort)?.label ?? currentSettings.reasoningEffort;
      topbarBadges.push(`Thinking · ${effLabel}`);
    }
  }
  if (!currentSettings.visionEnabled) topbarBadges.push("Vision tắt");
  if (enabledAddOnsCount > 0) topbarBadges.push(`+${enabledAddOnsCount} add-on`);

  const normalizedQuery = historyQuery.trim().toLowerCase();
  const filteredChats = normalizedQuery
    ? chats.filter(chat => chat.name.toLowerCase().includes(normalizedQuery)
      || chat.messages.some(message => (message.text ?? "").toLowerCase().includes(normalizedQuery)))
    : chats;
  const sortedChats = [...filteredChats].sort((a, b) => {
    const timeA = chatTimestamp(a)?.getTime() ?? 0;
    const timeB = chatTimestamp(b)?.getTime() ?? 0;
    return timeB - timeA;
  });
  const groupOrder = ["Đã ghim", "Hôm nay", "Hôm qua", "7 ngày trước", "Cũ hơn"];
  const groupedChats = new Map(groupOrder.map(label => [label, []]));
  for (const chat of sortedChats) {
    groupedChats.get(historyGroupLabel(chat)).push(chat);
  }
  const historyGroups = groupOrder
    .map(label => ({ label, items: groupedChats.get(label) }))
    .filter(group => group.items.length > 0);

  if (!adminSession.loading && adminSession.enabled && !adminSession.authenticated) {
    return <AdminLoginDialog
      hasUsers={adminSession.hasUsers}
      hasAdminKey={adminSession.hasAdminKey}
      onAuthenticated={user => {
        setAdminSession(prev => ({ ...prev, loading: false, enabled: true, authenticated: true, user }));
        loadAdminAndCapabilities();
      }} />;
  }

  return <div className="app">
    <aside className={`sidebar${navOpen ? " open" : ""}`} id="chat-history" aria-labelledby="history-heading">
      <div className="brand">
        <BrandMark size={34} />
        <div className="brand-copy">
          <div className="brand-name"><strong>{AI_NAME}</strong><span className="brand-tag">AI</span></div>
          <span className="brand-sub">Trợ lý AI &amp; Bán hàng</span>
        </div>
      </div>
      <nav className="studio-nav" aria-label="Menu chính">
        {STUDIO_VIEWS.map(item => (
          <button
            key={item.id}
            type="button"
            className={`studio-nav-item${activeView === item.id ? " active" : ""}`}
            aria-current={activeView === item.id ? "page" : undefined}
            onClick={() => navigateTo(item.id)}
          >
            <NavIcon name={item.id} />
            <span>{item.label}</span>
          </button>
        ))}
      </nav>
      {activeView === "playground" ? <>
        <button className="new-button" type="button" onClick={() => changeChat(null)}>
          <span aria-hidden="true">＋</span> Chat mới
        </button>
        <div className="history-head">
          <div className="history-head-title">
            <h2 id="history-heading">Lịch sử chat</h2>
            {chats.length > 0 && <span className="history-count">{chats.length}</span>}
          </div>
          {chats.length > 0 && (
            <button type="button" className={`history-search-toggle${historySearchOpen ? " active" : ""}`}
              aria-label={historySearchOpen ? "Đóng tìm kiếm lịch sử" : "Tìm kiếm lịch sử"}
              aria-expanded={historySearchOpen}
              title="Tìm cuộc trò chuyện"
              onClick={() => {
                setHistorySearchOpen(open => {
                  if (open) setHistoryQuery("");
                  return !open;
                });
              }}>
              <svg width="14" height="14" viewBox="0 0 16 16" fill="none" aria-hidden="true">
                <circle cx="7" cy="7" r="4.8" stroke="currentColor" strokeWidth="1.5" />
                <path d="m10.7 10.7 3 3" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
              </svg>
            </button>
          )}
        </div>
        {historySearchOpen && chats.length > 0 && (
          <div className="history-search-box">
            <input type="search" value={historyQuery} autoFocus maxLength={80}
              placeholder="Tìm theo tên hoặc nội dung…"
              aria-label="Tìm kiếm cuộc trò chuyện"
              onChange={event => setHistoryQuery(event.target.value)}
              onKeyDown={event => {
                if (event.key === "Escape") {
                  setHistoryQuery("");
                  setHistorySearchOpen(false);
                }
              }} />
            {historyQuery && (
              <button type="button" className="history-search-clear" aria-label="Xóa từ khóa" onClick={() => setHistoryQuery("")}>×</button>
            )}
          </div>
        )}
        {chats.length === 0 ? <p className="empty-history">Chưa có cuộc trò chuyện.</p>
          : historyGroups.length === 0 ? <p className="empty-history">Không tìm thấy cuộc trò chuyện nào.</p>
          : <nav className="history-list" aria-label="Cuộc trò chuyện đã lưu">
            {historyGroups.map(group => (
              <section className="history-group" key={group.label} aria-label={group.label}>
                <div className="history-group-label">{group.label}</div>
                {group.items.map(chat => (
                  <HistoryRow key={chat.id} chat={chat} selected={chat.id === activeId}
                    pending={Boolean(sessions[chat.id]?.pending)}
                    onOpen={() => changeChat(chat.id)}
                    onRename={name => renameChat(chat.id, name)}
                    onTogglePin={() => togglePinChat(chat.id)}
                    onDelete={() => setChatToDelete(chat)} />
                ))}
              </section>
            ))}
          </nav>}
      </> : (
        <div className="sidebar-mode-note">
          <h2 id="history-heading">{STUDIO_VIEWS.find(v => v.id === activeView)?.label}</h2>
          <p>
            {activeView === "shops"
              ? "Quản lý cửa hàng, cấu hình prompt theo ngành hàng và dataset CSV/JSON riêng trong PostgreSQL."
              : activeView === "chatbots"
                ? "Tùy biến giao diện khung chat nổi, lưu xuống PostgreSQL và lấy mã iframe gắn sang website ngoài."
                : "Kiểm thử luồng Robot nói (TTS) độc lập với Catalog bán hàng và xem trạng thái các module hệ thống."}
          </p>
        </div>
      )}
      <div className="sidebar-footer">
        <p className="local-note"><span aria-hidden="true" />{postgresConnected ? "Lưu trên PostgreSQL" : storageError ? "Không thể lưu trên trình duyệt" : "Lưu trên trình duyệt này"}</p>
        {adminSession.enabled && adminSession.authenticated && (
          <div className="admin-user-bar">
            {adminSession.user && (
              <span className="admin-user-pill" title={`Role: ${adminSession.user.role}`}>
                <strong>{adminSession.user.displayName || adminSession.user.username}</strong>
                <small>{adminSession.user.role === "shop_owner" ? "Shop" : "Super"}</small>
              </span>
            )}
            <button type="button" className="logout-link" onClick={async () => {
              await logoutAdmin();
              setAdminSession(prev => ({ ...prev, loading: false, enabled: true, authenticated: false, user: null }));
            }}>
              Đăng xuất
            </button>
          </div>
        )}
      </div>
    </aside>
    {navOpen && <button className="scrim" type="button" aria-label="Đóng menu" onClick={() => setNavOpen(false)} />}
    {activeView === "playground" ? <main className={`workspace${contextOpen ? " context-open" : ""}${contextOpen && contextExpanded ? " context-expanded" : ""}`}>
      <header className="topbar">
        <button type="button" className="icon-button mobile-menu" aria-label={navOpen ? "Đóng menu" : "Mở menu"}
          aria-controls="chat-history" aria-expanded={navOpen} onClick={() => setNavOpen(!navOpen)}>☰</button>
        <h1>{active?.name || "Playground Chat"}</h1>
        {topbarBadges.length > 0 && <div className="topbar-badges" aria-label="Cấu hình đang áp dụng">
          {topbarBadges.map(badge => <span className="topbar-badge" key={badge}>{badge}</span>)}
        </div>}
        <button type="button" className="icon-button theme-toggle" aria-label="Giao diện tối" aria-pressed={dark}
          title={dark ? "Chuyển sang giao diện sáng" : "Chuyển sang giao diện tối"} onClick={() => setDark(value => !value)}>
          <span aria-hidden="true">{dark ? "☀" : "☾"}</span>
        </button>
        <button type="button" className="context-toggle" ref={contextButton} aria-expanded={contextOpen} aria-controls={contextOpen ? "context-panel" : undefined} onClick={() => setContextOpen(!contextOpen)}>
          <span aria-hidden="true">✦</span> Tùy chỉnh
        </button>
      </header>
      <div className="conversation" ref={scrollArea} aria-label="Hội thoại">
        {messages.length === 0 && !visibleTurn && <div className="welcome">
          <div className="welcome-art" aria-hidden="true"><i /><i /><i /></div>
          <div className="welcome-copy">
            <div className="welcome-kicker"><BrandMark size={18} /><span>{AI_NAME} AI</span></div>
            <h2>Bạn muốn<br /><span>bắt đầu từ đâu?</span></h2>
            <p>Gửi tin nhắn đầu tiên hoặc mở bảng tùy chỉnh để chọn kênh, domain, prompt và thử catalog.</p>
            {!contextOpen && <button className="chip" type="button" onClick={() => setContextOpen(true)}>Mở Tùy chỉnh &amp; Playground <span aria-hidden="true">↗</span></button>}
          </div>
        </div>}
        {(messages.length > 0 || visibleTurn) && <div className="transcript">
          {messages.map((message, index) => <Turn message={message} key={index} onQuote={product => {
            const photo = messages.slice(0, index).findLast(turn => turn.role === "user" && turn.thumbnail)?.thumbnail;
            setQuote({ products: [product], photo, trigger: document.activeElement });
          }} />)}
          {visibleTurn && <>
            <Turn message={visibleTurn.user} />
            <Turn
              message={{ role: "assistant", text: visibleTurn.reply, reasoning: visibleTurn.reasoning }}
              streaming={Boolean(pending)}
              activity={pending ? (visibleTurn.activity || (visibleAssistantText(visibleTurn.reply).trim() ? "" : "Đang suy nghĩ…")) : ""}
            />
          </>}
        </div>}
      </div>
      <footer className="composer-wrap">
        {chatReminderAlert && (
          <div className="chat-music-bar">
            <div className="robot-reminder-alert" role="status">
              <span>🔔 <strong>Hết giờ nhắc nhở:</strong> {chatReminderAlert.label}</span>
              <button type="button" className="chip" onClick={() => setChatReminderAlert(null)}>Đã hiểu</button>
            </div>
          </div>
        )}
        {chatReminders.length > 0 && (
          <div className="chat-music-bar">
            <div className="robot-reminders-list">
              {chatReminders.map(rem => {
                const leftSec = Math.max(0, Math.ceil((rem.dueAt - chatReminderNow) / 1000));
                return (
                  <span key={rem.id} className={`robot-reminder-chip${rem.fired ? " fired" : ""}`}>
                    <span>{rem.fired ? "✅" : "⏳"} <strong>{rem.label}</strong></span>
                    <span className="robot-reminder-time">{rem.fired ? "Đã nhắc" : formatCountdown(leftSec)}</span>
                    <button
                      type="button"
                      className="robot-reminder-del"
                      title="Xóa"
                      onClick={() => setChatReminders(prev => prev.filter(x => x.id !== rem.id))}
                    >
                      ×
                    </button>
                  </span>
                );
              })}
            </div>
          </div>
        )}
        <div className="chat-music-bar" hidden={!chatMusic}>
          {chatMusic && <>
            <div className="chat-music-head">
              <span className="robot-music-badge">
                🎵 Đang phát ({chatMusicIndex + 1}/{Math.max(1, chatMusicQueue.length)})
              </span>
              <strong className="chat-music-title">{chatMusic.title}</strong>
              {chatMusicDuckRatio < 0.99 && (
                <span className="panel-muted">🔉 Nhạc nhỏ ({Math.round(chatMusicDuckRatio * 100)}%)</span>
              )}
              <div className="chat-music-actions">
                {chatMusicIndex > 0 && (
                  <button type="button" className="chip" onClick={playPrevChatTrack}>
                    ⏮ Bài trước
                  </button>
                )}
                {chatMusicQueue.length > 1 && chatMusicIndex + 1 < chatMusicQueue.length && (
                  <button type="button" className="chip" onClick={playNextChatTrack}>
                    Bài sau ⏭
                  </button>
                )}
                {chatMusic.youtubeUrl && (
                  <a className="chip" href={chatMusic.youtubeUrl} target="_blank" rel="noreferrer">YouTube</a>
                )}
                <button
                  type="button"
                  className="chip danger"
                  onClick={stopChatMusic}
                >
                  Dừng
                </button>
              </div>
            </div>
            {chatMusicNote && <p className="panel-muted">{chatMusicNote}</p>}
            {!chatMusic.videoId && (
              <p className="panel-muted">Chưa lấy được luồng audio trực tiếp; bấm “YouTube” để nghe ngay.</p>
            )}
          </>}
          <audio
            ref={chatAudioPlayerRef}
            className="robot-audio-player"
            controls
            hidden={!chatMusic?.videoId}
            onLoadStart={e => {
              if (e.currentTarget.dataset.musicActive !== "1") return;
              setChatMusicState("loading");
            }}
            onWaiting={e => {
              if (e.currentTarget.dataset.musicActive !== "1") return;
              setChatMusicState("loading");
            }}
            onCanPlay={e => {
              if (e.currentTarget.dataset.musicActive !== "1") return;
              if (e.currentTarget.paused && !chatMusicPausedRef.current) {
                e.currentTarget.play().catch(() => {});
              }
            }}
            onPlay={e => {
              if (e.currentTarget.dataset.musicActive !== "1") return;
              chatMusicPausedRef.current = false;
              setChatMusicState("playing");
              applyMusicDucking(e.currentTarget, chatMusicDuckRatioRef.current, chatMusicBaseVolRef.current);
            }}
            onPlaying={e => {
              if (e.currentTarget.dataset.musicActive !== "1") return;
              setChatMusicState("playing");
              applyMusicDucking(e.currentTarget, chatMusicDuckRatioRef.current, chatMusicBaseVolRef.current);
              prefetchNextChatTrack();
            }}
            onLoadedMetadata={e => {
              if (e.currentTarget.dataset.musicActive !== "1") return;
              const dur = Number.isFinite(e.currentTarget.duration) ? Math.floor(e.currentTarget.duration) : 0;
              if (dur > 0) {
                setChatMusicTime(prev => (prev.duration === dur ? prev : { current: prev.current, duration: dur }));
              }
              applyMusicDucking(e.currentTarget, chatMusicDuckRatioRef.current, chatMusicBaseVolRef.current);
            }}
            onTimeUpdate={e => {
              if (e.currentTarget.dataset.musicActive !== "1") return;
              const cur = Math.floor(e.currentTarget.currentTime || 0);
              const dur = Number.isFinite(e.currentTarget.duration) ? Math.floor(e.currentTarget.duration) : 0;
              setChatMusicTime(prev => (prev.current === cur && prev.duration === dur ? prev : { current: cur, duration: dur }));
            }}
            onPause={e => {
              if (e.currentTarget.dataset.musicActive !== "1") return;
              if (!e.currentTarget.ended) {
                chatMusicPausedRef.current = true;
                setChatMusicState("paused");
              }
            }}
            onEnded={e => {
              if (e.currentTarget.dataset.musicActive !== "1") return;
              playNextChatTrack();
            }}
            onVolumeChange={e => {
              if (e.currentTarget.dataset.musicActive !== "1") return;
              recordUserMusicVolume(e.currentTarget, chatMusicBaseVolRef, chatMusicDuckRatioRef.current);
            }}
            onError={e => {
              const el = e.currentTarget;
              if (el.dataset.musicActive !== "1") return;
              const videoId = chatMusic?.videoId;
              console.warn("[AIChat Audio] error", { videoId, code: el.error?.code, src: el.currentSrc });
              if (videoId && chatMusicRetryRef.current.videoId === videoId && chatMusicRetryRef.current.attempts < 1) {
                chatMusicRetryRef.current.attempts += 1;
                setChatMusicState("loading");
                setChatMusicNote("Đang thử tải lại luồng nhạc…");
                clearTimeout(chatMusicRetryTimerRef.current);
                chatMusicRetryTimerRef.current = setTimeout(() => {
                  if (el.dataset.musicActive !== "1") return;
                  if (!canRetryYouTubeAudio(chatMusicRetryRef.current, videoId)) return;
                  playAudioElementSrc(el, buildYouTubeAudioUrl(videoId, { retry: true }), {
                    duckRatio: chatMusicDuckRatioRef.current,
                    baseVolume: chatMusicBaseVolRef.current,
                    autoPlay: !chatMusicPausedRef.current,
                    onAutoplayBlocked: () => {
                      setChatMusicState("paused");
                      setChatMusicNote("Trình duyệt đang chặn tự phát — bấm ▶ để nghe ngay.");
                    }
                  });
                }, 1000);
                return;
              }
              const queue = chatMusicQueueRef.current;
              if (queue.length > 1 && chatMusicIndexRef.current + 1 < queue.length && chatMusicAutoSkipRef.current < 2) {
                chatMusicAutoSkipRef.current += 1;
                const nextIdx = chatMusicIndexRef.current + 1;
                chatMusicIndexRef.current = nextIdx;
                setChatMusicIndex(nextIdx);
                setChatMusicNote("Bài trước lỗi nguồn, đang chuyển sang bản khác…");
                setChatMusic(queue[nextIdx]);
                return;
              }
              setChatMusicState("error");
              setChatMusicNote("Không tải được audio từ VPS cho bài này — bấm ▶ thử lại, “Bài sau” hoặc mở YouTube.");
            }}
          />
        </div>
        <form className="composer" onSubmit={send} onPaste={pasteImage}>
          {attachment && <ImageAttachment file={attachment} disabled={Boolean(pending)} onRemove={() => updateSession(sessionKey, { attachment: null })} />}
          <label className="sr-only" htmlFor="message">Tin nhắn</label>
          <textarea id="message" ref={composer} value={input} rows={2} maxLength={24000} readOnly={Boolean(pending)}
            onChange={event => updateSession(sessionKey, { input: event.target.value })} placeholder="Nhập tin nhắn…"
            onKeyDown={event => {
              if (event.key === "Enter" && !event.shiftKey && !event.nativeEvent.isComposing) {
                event.preventDefault();
                event.currentTarget.form.requestSubmit();
              }
            }} />
          <div className="composer-row">
            <div className="composer-tools">
              <input ref={imageInputRef} className="sr-only" type="file" accept="image/png,image/jpeg,image/webp"
                disabled={Boolean(pending)}
                onChange={event => {
                  const file = event.target.files?.[0];
                  event.target.value = "";
                  attachImageFile(file);
                }} />
              <div className="tools-menu-wrap" ref={toolsMenuRef}>
                <button type="button" className="plus-button" aria-expanded={toolsOpen} aria-haspopup="menu"
                  aria-label="Mở tùy chọn" title="Thêm ảnh hoặc bật tìm web" disabled={Boolean(pending)}
                  onClick={() => setToolsOpen(open => !open)}>
                  <span aria-hidden="true">+</span>
                </button>
                {toolsOpen && <div className="tools-popover" role="menu" aria-label="Tùy chọn tin nhắn">
                  <button type="button" role="menuitem" className="tools-menu-item"
                    onClick={() => { setToolsOpen(false); imageInputRef.current?.click(); }}>
                    <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
                      <rect x="2" y="3" width="12" height="10" rx="2" stroke="currentColor" strokeWidth="1.4" />
                      <circle cx="5.5" cy="6.5" r="1" fill="currentColor" />
                      <path d="M3.5 11.5L7 8l2.5 2.5 1.5-1.5 2 2.5" stroke="currentColor" strokeWidth="1.3" strokeLinecap="round" strokeLinejoin="round" />
                    </svg>
                    <span>Đính kèm ảnh</span>
                  </button>
                  <button type="button" role="menuitemcheckbox" aria-checked={currentSettings.useWebSearch}
                    className="tools-menu-item"
                    disabled={capabilities !== null && !capabilities.webSearchAvailable}
                    onClick={() => {
                      updateField("settings", { ...currentSettings, useWebSearch: !currentSettings.useWebSearch });
                      setToolsOpen(false);
                    }}>
                    <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
                      <circle cx="8" cy="8" r="6" stroke="currentColor" strokeWidth="1.4" />
                      <path d="M2 8h12M8 2a8.5 8.5 0 0 1 0 12M8 2a8.5 8.5 0 0 0 0 12" stroke="currentColor" strokeWidth="1.2" />
                    </svg>
                    <span>Tìm web</span>
                    {currentSettings.useWebSearch && <span className="menu-check" aria-hidden="true">✓</span>}
                  </button>
                  {currentSettings.channel !== "robot" && <>
                    <button type="button" role="menuitemcheckbox" aria-checked={currentSettings.thinkingEnabled}
                      className="tools-menu-item"
                      onClick={() => {
                        updateField("settings", { ...currentSettings, thinkingEnabled: !currentSettings.thinkingEnabled });
                      }}>
                      <svg width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
                        <path d="M8 2a4.2 4.2 0 0 0-2.6 7.5c.4.3.7.8.8 1.3h3.6c.1-.5.4-1 .8-1.3A4.2 4.2 0 0 0 8 2Z" stroke="currentColor" strokeWidth="1.3" strokeLinejoin="round" />
                        <path d="M6.3 12.6h3.4M6.8 14.3h2.4" stroke="currentColor" strokeWidth="1.3" strokeLinecap="round" />
                      </svg>
                      <span>Suy nghĩ (Thinking)</span>
                      {currentSettings.thinkingEnabled && <span className="menu-check" aria-hidden="true">✓</span>}
                    </button>
                    {currentSettings.thinkingEnabled && (
                      <div className="tools-effort-row" role="group" aria-label="Mức độ suy nghĩ">
                        {REASONING_EFFORTS.map(opt => (
                          <button key={opt.value} type="button"
                            className={`tools-effort-btn${currentSettings.reasoningEffort === opt.value ? " active" : ""}`}
                            aria-pressed={currentSettings.reasoningEffort === opt.value}
                            onClick={() => {
                              updateField("settings", { ...currentSettings, reasoningEffort: opt.value });
                            }}>
                            {opt.label}
                          </button>
                        ))}
                      </div>
                    )}
                  </>}
                </div>}
              </div>
              {attachment && (
                <button type="button" className="tool-tag" disabled={Boolean(pending)}
                  title="Bỏ ảnh đính kèm" onClick={() => updateSession(sessionKey, { attachment: null })}>
                  <span>Ảnh</span>
                  <span aria-hidden="true">×</span>
                </button>
              )}
              {currentSettings.useWebSearch && (
                <button type="button" className="tool-tag" disabled={Boolean(pending)}
                  title="Tắt tìm kiếm web"
                  onClick={() => updateField("settings", { ...currentSettings, useWebSearch: false })}>
                  <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
                    <circle cx="8" cy="8" r="6" stroke="currentColor" strokeWidth="1.5" />
                    <path d="M2 8h12M8 2a8.5 8.5 0 0 1 0 12M8 2a8.5 8.5 0 0 0 0 12" stroke="currentColor" strokeWidth="1.2" />
                  </svg>
                  <span>Tìm web</span>
                  <span aria-hidden="true">×</span>
                </button>
              )}
              {currentSettings.channel !== "robot" && (
                <button type="button"
                  className={`tool-tag${currentSettings.thinkingEnabled ? "" : " off"}`}
                  disabled={Boolean(pending)}
                  title={currentSettings.thinkingEnabled
                    ? "Mở chọn mức độ Thinking hoặc tắt"
                    : "Bật lại chế độ Thinking"}
                  onClick={() => {
                    if (currentSettings.thinkingEnabled) {
                      setToolsOpen(open => !open);
                    } else {
                      updateField("settings", { ...currentSettings, thinkingEnabled: true });
                    }
                  }}>
                  <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
                    <path d="M8 2a4.2 4.2 0 0 0-2.6 7.5c.4.3.7.8.8 1.3h3.6c.1-.5.4-1 .8-1.3A4.2 4.2 0 0 0 8 2Z" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round" />
                    <path d="M6.5 13h3" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" />
                  </svg>
                  <span>
                    {currentSettings.thinkingEnabled
                      ? `Thinking · ${REASONING_EFFORTS.find(e => e.value === currentSettings.reasoningEffort)?.label ?? "Vừa"}`
                      : "Thinking tắt"}
                  </span>
                </button>
              )}
              {!attachment && !currentSettings.useWebSearch && (
                <span className="composer-context">Dán ảnh hoặc bật micro để nói chuyện</span>
              )}
            </div>
            <div className="composer-actions">
              <button type="button" className="mic-button" aria-pressed={recording}
                disabled={Boolean(pending) || transcribing || voiceChatActive || (capabilities !== null && !capabilities.sttAvailable)}
                aria-label={transcribing ? "Đang chuyển giọng nói" : recording ? "Dừng ghi âm" : "Nói bằng micro"}
                title={capabilities && !capabilities.sttAvailable ? "Backend chưa bật STT" : recording ? "Nhấn để dừng ghi âm" : "Nói bằng micro"}
                onClick={toggleRecording}>
                {transcribing ? <span className="mic-busy" aria-hidden="true">…</span>
                  : recording ? <span className="mic-dot" aria-hidden="true" />
                  : <svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true">
                    <rect x="5.5" y="1.8" width="5" height="8.2" rx="2.5" stroke="currentColor" strokeWidth="1.5" />
                    <path d="M3.2 7.8a4.8 4.8 0 0 0 9.6 0M8 12.6v2M5.8 14.6h4.4" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" />
                  </svg>}
              </button>
              <button type="button" className="voice-chat-button" aria-pressed={voiceChatActive}
                disabled={capabilities !== null && (!capabilities.sttAvailable || !capabilities.ttsAvailable)}
                aria-label={voiceChatActive ? "Tắt nói chuyện với AI" : "Nói chuyện với AI"}
                title={capabilities && (!capabilities.sttAvailable || !capabilities.ttsAvailable) ? "Cần bật STT và TTS trên backend" : voiceChatActive ? "Nhấn để kết thúc cuộc hội thoại" : "Nói chuyện với AI (chọn giọng & trò chuyện)"}
                onClick={() => {
                  const savedMode = loadVoiceMode();
                  if (voiceChatRef.current) {
                    toggleVoiceChat();
                  } else if (loadSkipVoicePicker() && (savedMode !== "gemini-live" || capabilities?.geminiLive?.available)) {
                    if (savedMode === "gemini-live") startGeminiLiveChat(loadGeminiLiveConfig());
                    else toggleVoiceChat();
                  } else {
                    unlockMusicAudioContext();
                    unlockMediaElement(chatAudioPlayerRef.current);
                    warmupVoiceEngine();
                    preloadVoiceVad();
                    setVoicePickerOpen(true);
                  }
                }}>
                <svg width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true">
                  <path d="M2.5 6.5v3M5.2 4.2v7.6M8 2.5v11M10.8 4.2v7.6M13.5 6.5v3" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" />
                </svg>
              </button>
              {pending ? <button type="button" className="send-button" aria-label="Dừng phản hồi" onClick={() => requests.current.get(sessionKey)?.abort()}>■</button>
                : <button type="submit" className="send-button" aria-label="Gửi tin nhắn" disabled={!input.trim() && !attachment}>↑</button>}
            </div>
          </div>
        </form>
        <p className="status" role="status">{status}</p>
      </footer>
      {contextOpen && <SettingsPanel
        name={current.name}
        context={current.context}
        settings={currentSettings}
        memory={active?.memory ?? null}
        capabilities={capabilities}
        disabled={Boolean(pending)}
        expanded={contextExpanded}
        onToggleExpand={() => setContextExpanded(value => !value)}
        onNavigate={navigateTo}
        onName={value => updateField("name", value)}
        onContext={value => updateField("context", value)}
        onSettings={value => updateField("settings", value)}
        onInsertMessage={textValue => {
          updateSession(sessionKey, { input: textValue });
          composer.current?.focus();
        }}
        onClearMemory={clearMemory}
        onSaveDefaults={saveDefaults}
        onResetDefaults={resetDefaults}
        onClose={() => { setContextOpen(false); contextButton.current?.focus(); }} />}
    </main> : (
      <main className="manage-workspace">
        <header className="topbar">
          <button type="button" className="icon-button mobile-menu" aria-label={navOpen ? "Đóng menu" : "Mở menu"}
            aria-controls="chat-history" aria-expanded={navOpen} onClick={() => setNavOpen(!navOpen)}>☰</button>
          <h1>{STUDIO_VIEWS.find(v => v.id === activeView)?.label}</h1>
          <button type="button" className="icon-button theme-toggle" aria-label="Giao diện tối" aria-pressed={dark}
            title={dark ? "Chuyển sang giao diện sáng" : "Chuyển sang giao diện tối"} onClick={() => setDark(value => !value)}>
            <span aria-hidden="true">{dark ? "☀" : "☾"}</span>
          </button>
          <button type="button" className="context-toggle" onClick={() => navigateTo("playground")}>
            Mở Playground →
          </button>
        </header>
        {activeView === "shops" && (
          <ShopsPage
            postgresConnected={postgresConnected}
            selectedSiteKey={selectedManageSiteKey || currentSettings.siteKey}
            onSelectSiteKey={setSelectedManageSiteKey}
            onTestInPlayground={testShopInPlayground}
            onOpenWidget={siteKey => navigateTo("chatbots", siteKey)}
          />
        )}
        {activeView === "chatbots" && (
          <ChatbotWidgetPage
            postgresConnected={postgresConnected}
            selectedSiteKey={selectedManageSiteKey || currentSettings.siteKey}
            onSelectSiteKey={setSelectedManageSiteKey}
            onGoToShops={siteKey => navigateTo("shops", siteKey)}
          />
        )}
        {activeView === "robot" && (
          <RobotSystemPage
            capabilities={capabilities}
            adminSession={adminSession}
            onSessionChanged={() => loadAdminAndCapabilities()}
            onOpenPlayground={() => navigateTo("playground")}
          />
        )}
      </main>
    )}
    {chatToDelete && <DeleteChatDialog chat={chatToDelete}
      onCancel={() => setChatToDelete(null)} onDelete={() => deleteChat(chatToDelete)} />}
    {quote && <QuoteDialog products={quote.products} initialPhoto={quote.photo} budget={quote.budget}
      initialContact={quote.initialContact} initialNotes={quote.initialNotes} siteKey={currentSettings.siteKey || undefined}
      trigger={quote.trigger}
      onSaved={() => {
        if (quote.sessionKey) updateSession(quote.sessionKey, { input: "", attachment: null, status: "Đã gửi yêu cầu báo giá." });
      }} onClose={() => setQuote(null)} />}
    <VoiceOrbOverlay
      open={voiceChatActive}
      phase={voicePhase}
      levelRef={voiceLevelRef}
      muted={voiceMuted}
      title={voiceMode === "gemini-live" ? "Gemini Live" : "Trò chuyện với AI"}
      badgeText={voiceMode === "gemini-live" ? `${activeLiveConfig.model} · ${activeLiveConfig.voice}` : ""}
      statusText={status}
      userText={voiceCaption.user}
      assistantText={voiceCaption.assistant}
      sources={voiceExtras.sources}
      products={voiceExtras.products}
      onSelectProduct={prod => {
        stopVoiceChat();
        setQuote({ products: [prod], trigger: document.activeElement });
      }}
      sttLanguage={currentSettings.sttLanguage}
      onChangeSttLanguage={lang => {
        voiceSettingsRef.current = { ...voiceSettingsRef.current, sttLanguage: lang };
        updateField("settings", { ...currentSettings, sttLanguage: lang });
      }}
      onOpenVoicePicker={() => {
        warmupVoiceEngine();
        preloadVoiceVad();
        setVoicePickerOpen(true);
      }}
      reminderAlert={chatReminderAlert}
      onDismissReminder={() => setChatReminderAlert(null)}
      music={chatMusic ? {
        title: chatMusic.title,
        state: chatMusicState,
        index: chatMusicIndex,
        queueLength: chatMusicQueue.length,
        currentTime: chatMusicTime.current,
        duration: chatMusicTime.duration,
        baseVolume: chatMusicBaseVolRef.current,
        duckRatio: chatMusicDuckRatio,
        note: chatMusicNote,
        hasAudio: Boolean(chatMusic.videoId),
        hasPrev: chatMusicIndex > 0,
        hasNext: chatMusicQueue.length > 1 && chatMusicIndex + 1 < chatMusicQueue.length,
        youtubeUrl: chatMusic.youtubeUrl || "",
        onTogglePlay: () => {
          const el = chatAudioPlayerRef.current;
          if (!el) return;
          if ((chatMusicState === "error" || el.error) && chatMusic?.videoId) {
            if (!canRetryYouTubeAudio(chatMusicRetryRef.current, chatMusic.videoId)) return;
            chatMusicPausedRef.current = false;
            chatMusicRetryRef.current.attempts = 1;
            setChatMusicState("loading");
            setChatMusicNote("");
            playAudioElementSrc(el, buildYouTubeAudioUrl(chatMusic.videoId, { retry: true }), {
              duckRatio: chatMusicDuckRatioRef.current,
              baseVolume: chatMusicBaseVolRef.current,
              onAutoplayBlocked: () => {
                setChatMusicState("paused");
                setChatMusicNote("Trình duyệt đang chặn tự phát — bấm ▶ để nghe ngay.");
              }
            });
            return;
          }
          if (el.paused) el.play().catch(() => {});
          else el.pause();
        },
        onPrev: playPrevChatTrack,
        onNext: playNextChatTrack,
        onStop: stopChatMusic
      } : null}
      onToggleMute={() => {
        setChatVoiceMicMuted(!voiceMutedRef.current);
      }}
      onInterrupt={() => {
        if (geminiLiveSessionRef.current) {
          geminiLiveSessionRef.current.interrupt();
        } else {
          interruptVoiceReply();
        }
        setVoicePhase("listening");
      }}
      onClose={() => {
        stopVoiceChat();
        updateSession(sessionKey, { status: "Đã tắt chế độ nói chuyện." });
      }}
    />
    <VoicePickerModal
      open={voicePickerOpen}
      capabilities={capabilities}
      currentModel={currentSettings.ttsModel}
      sttLanguage={currentSettings.sttLanguage}
      onCancel={() => setVoicePickerOpen(false)}
      onConfirm={(selectedModel, options) => {
        setVoicePickerOpen(false);
        unlockMusicAudioContext();
        unlockMediaElement(chatAudioPlayerRef.current);
        if (options?.mode === "gemini-live" && options?.geminiLiveConfig) {
          startGeminiLiveChat(options.geminiLiveConfig);
          return;
        }
        voiceSettingsRef.current = { ...voiceSettingsRef.current, ttsModel: selectedModel };
        updateField("settings", { ...currentSettings, ttsModel: selectedModel });
        if (!voiceChatRef.current || geminiLiveActiveRef.current) toggleVoiceChat();
      }}
    />
  </div>;
}

function NavIcon({ name }) {
  const props = { width: 15, height: 15, viewBox: "0 0 16 16", fill: "none", "aria-hidden": "true" };
  switch (name) {
    case "shops":
      return <svg {...props}><path d="M2.5 5.5 3.6 2.5h8.8l1.1 3M2.5 5.5v7.5a1 1 0 0 0 1 1h9a1 1 0 0 0 1-1V5.5M2.5 5.5h11" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round" /><path d="M6.2 14V9.5h3.6V14" stroke="currentColor" strokeWidth="1.3" /></svg>;
    case "chatbots":
      return <svg {...props}><rect x="2" y="2.8" width="12" height="9" rx="2.5" stroke="currentColor" strokeWidth="1.4" /><path d="M5 11.8 4 14l2.8-2.2" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round" /><circle cx="6" cy="7.3" r=".9" fill="currentColor" /><circle cx="10" cy="7.3" r=".9" fill="currentColor" /></svg>;
    case "robot":
      return <svg {...props}><path d="M8 2v2" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" /><rect x="3" y="4.2" width="10" height="8" rx="3" stroke="currentColor" strokeWidth="1.4" /><circle cx="6.2" cy="8" r=".9" fill="currentColor" /><circle cx="9.8" cy="8" r=".9" fill="currentColor" /><path d="M6 10.2h4" stroke="currentColor" strokeWidth="1.3" strokeLinecap="round" /></svg>;
    default:
      return <svg {...props}><path d="M3 4.2A2.2 2.2 0 0 1 5.2 2h5.6A2.2 2.2 0 0 1 13 4.2v4.6A2.2 2.2 0 0 1 10.8 11H6.6L3.5 13.5V11A2.2 2.2 0 0 1 3 8.8V4.2Z" stroke="currentColor" strokeWidth="1.4" strokeLinejoin="round" /></svg>;
  }
}

function DeleteChatDialog({ chat, onCancel, onDelete }) {
  const dialog = useRef(null);
  useEffect(() => { dialog.current.showModal(); }, []);

  return <dialog ref={dialog} className="delete-dialog" aria-labelledby="delete-chat-title" onCancel={onCancel}>
    <h2 id="delete-chat-title">Xóa cuộc trò chuyện?</h2>
    <p>“{chat.name || "Chat chưa đặt tên"}” sẽ bị xóa khỏi lịch sử trên trình duyệt này.</p>
    <div className="delete-dialog-actions">
      <button type="button" autoFocus onClick={onCancel}>Hủy</button>
      <button type="button" onClick={onDelete}>Xóa chat</button>
    </div>
  </dialog>;
}

async function createImageThumbnail(file) {
  try {
    const image = await createImageBitmap(file);
    try {
      const scale = Math.min(1, 384 / Math.max(image.width, image.height));
      const canvas = document.createElement("canvas");
      canvas.width = Math.max(1, Math.round(image.width * scale));
      canvas.height = Math.max(1, Math.round(image.height * scale));
      const context = canvas.getContext("2d");
      if (!context) return null;
      context.drawImage(image, 0, 0, canvas.width, canvas.height);
      return canvas.toDataURL("image/webp", 0.8);
    } finally {
      image.close();
    }
  } catch {
    return null;
  }
}

function ImageAttachment({ file, disabled, onRemove }) {
  const [url, setUrl] = useState("");
  useEffect(() => {
    const preview = URL.createObjectURL(file);
    setUrl(preview);
    return () => URL.revokeObjectURL(preview);
  }, [file]);
  return <div className="image-attachment">
    {url && <img src={url} alt="Ảnh đã dán" />}
    <button type="button" className="icon-button" aria-label="Bỏ ảnh đã dán" disabled={disabled} onClick={onRemove}>×</button>
  </div>;
}

function PastedImage({ src }) {
  const preview = useRef(null);
  return <>
    <button type="button" className="pasted-chat-image" aria-label="Xem ảnh bạn đã gửi" onClick={() => preview.current.showModal()}>
      <img src={src} alt="" />
    </button>
    <dialog ref={preview} className="photo-preview" aria-label="Ảnh bạn đã gửi">
      <img src={src} alt="Ảnh bạn đã gửi" />
      <button type="button" className="icon-button" aria-label="Đóng ảnh" onClick={() => preview.current.close()}>×</button>
    </dialog>
  </>;
}

function MessageTime({ sentAt }) {
  const sent = parseMessageDate(sentAt);
  if (!sent) return null;
  return <time className="message-time" dateTime={sentAt}>{relativeDay(sent)} {messageClock.format(sent)}</time>;
}

function sourceHost(url) {
  try {
    return new URL(url).hostname.replace(/^www\./i, "");
  } catch {
    return "";
  }
}

function formatElapsed(ms) {
  if (!Number.isFinite(ms) || ms < 500) return "";
  return ms < 1000 ? "1s" : `${Math.round(ms / 1000)}s`;
}

function ImageBentoGallery({ images }) {
  const [failed, setFailed] = useState(() => new Set());
  const [lightboxIndex, setLightboxIndex] = useState(null);
  const dialog = useRef(null);

  const validImages = images.filter(image => !failed.has(image.url));

  useEffect(() => {
    if (lightboxIndex === null) return;
    const node = dialog.current;
    if (node && !node.open) node.showModal();
  }, [lightboxIndex]);

  if (validImages.length === 0) return null;

  const preview = validImages.slice(0, 3);
  const safeIndex = lightboxIndex === null ? 0 : Math.min(lightboxIndex, validImages.length - 1);
  const current = validImages[safeIndex];
  const currentSource = current?.sourceUrl || current?.url;

  return <section className="bento-gallery" aria-label="Hình ảnh tham khảo">
    <div className={`bento-grid count-${preview.length}`}>
      {preview.map((image, index) => (
        <button key={image.url} type="button" className="bento-tile"
          aria-label={`Xem ảnh ${image.title}`} onClick={() => setLightboxIndex(index)}>
          <img src={image.url} alt={image.title} loading="lazy" referrerPolicy="no-referrer"
            onError={() => setFailed(prev => {
              const next = new Set(prev);
              next.add(image.url);
              return next;
            })} />
          {index === 2 && validImages.length > 3 && (
            <span className="bento-count-badge" aria-label={`${validImages.length} ảnh`}>
              <svg width="13" height="13" viewBox="0 0 16 16" fill="none" aria-hidden="true">
                <rect x="2" y="3" width="12" height="10" rx="2" stroke="currentColor" strokeWidth="1.5" />
                <circle cx="5.5" cy="6.5" r="1" fill="currentColor" />
                <path d="M3.5 11.5L7 8l2.5 2.5 1.5-1.5 2 2.5" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" strokeLinejoin="round" />
              </svg>
              {validImages.length}
            </span>
          )}
        </button>
      ))}
    </div>
    {lightboxIndex !== null && current && (
      <dialog ref={dialog} className="gallery-lightbox" aria-label={current.title}
        onCancel={() => setLightboxIndex(null)}
        onClick={event => { if (event.target === dialog.current) setLightboxIndex(null); }}>
        <div className="lightbox-stage">
          <button type="button" className="icon-button lightbox-close" aria-label="Đóng xem ảnh"
            onClick={() => setLightboxIndex(null)}>×</button>
          {validImages.length > 1 && <>
            <button type="button" className="lightbox-nav prev" aria-label="Ảnh trước"
              onClick={() => setLightboxIndex((safeIndex - 1 + validImages.length) % validImages.length)}>‹</button>
            <button type="button" className="lightbox-nav next" aria-label="Ảnh sau"
              onClick={() => setLightboxIndex((safeIndex + 1) % validImages.length)}>›</button>
          </>}
          <img src={current.url} alt={current.title} referrerPolicy="no-referrer" />
        </div>
        <div className="lightbox-meta">
          <strong title={current.title}>{current.title}</strong>
          {/^https?:\/\//i.test(currentSource ?? "") && (
            <a href={currentSource} target="_blank" rel="noreferrer">
              {sourceHost(currentSource) || "Mở nguồn"} ↗
            </a>
          )}
        </div>
        {validImages.length > 1 && <div className="lightbox-thumbs" aria-label="Danh sách ảnh">
          {validImages.map((image, index) => (
            <button key={image.url} type="button" className="lightbox-thumb"
              aria-current={index === safeIndex ? "true" : undefined}
              aria-label={`Chọn ảnh ${index + 1}`} onClick={() => setLightboxIndex(index)}>
              <img src={image.url} alt="" referrerPolicy="no-referrer" />
            </button>
          ))}
        </div>}
      </dialog>
    )}
  </section>;
}

function ThinkingBlock({ reasoning, thinkingLive = false }) {
  const [open, setOpen] = useState(thinkingLive);
  const manualRef = useRef(false);

  useEffect(() => {
    if (!manualRef.current) setOpen(thinkingLive);
  }, [thinkingLive]);

  return (
    <details
      className="turn-thinking"
      open={open}
      onToggle={event => {
        const next = event.currentTarget.open;
        if (next !== thinkingLive) manualRef.current = true;
        setOpen(next);
      }}
    >
      <summary>
        {thinkingLive && <span className="activity-dot" aria-hidden="true" />}
        <span>{thinkingLive ? "Đang suy nghĩ…" : "Quá trình suy nghĩ"}</span>
        <span className="turn-thinking-meta">{reasoning.length.toLocaleString("vi-VN")} ký tự</span>
      </summary>
      <div className="turn-thinking-body">{reasoning}</div>
    </details>
  );
}

function Turn({ message, onQuote, activity, streaming = false }) {
  if (message.role === "user") {
    return <>
      <MessageTime sentAt={message.sentAt} />
      <article className="turn user" aria-label="Bạn">
        {message.thumbnail && <PastedImage src={message.thumbnail} />}
        {(!message.thumbnail || !message.imageOnly) && <p>{message.text}</p>}
      </article>
    </>;
  }
  const products = message.products ?? [];
  const sources = (message.sources ?? []).filter(source => source.kind !== "product"
    || (source.url && !products.some(product => product.productUrl === source.url)));
  const images = message.images?.filter(image => !products.some(product => product.imageUrl === image.url)) ?? [];
  const visibleText = visibleAssistantText(message.text);
  const reasoning = typeof message.reasoning === "string" ? message.reasoning.trim() : "";
  const thinkingLive = Boolean(streaming && reasoning && !visibleText.trim());
  const elapsedLabel = formatElapsed(message.elapsedMs);
  return <article className="turn assistant" aria-label={AI_NAME}>
    <div className="turn-head">
      <div className="turn-author"><BrandMark size={20} /><span>{AI_NAME}</span></div>
      {elapsedLabel && <span className="turn-elapsed">Đã xử lý trong {elapsedLabel}</span>}
    </div>
    {reasoning && <ThinkingBlock reasoning={reasoning} thinkingLive={thinkingLive} />}
    {images.length > 0 && <ImageBentoGallery images={images} />}
    {visibleText.trim() && <ChatMarkdown text={visibleText} />}
    {activity && !thinkingLive && <div className="turn-activity" role="status" aria-live="polite">
      <span className="activity-dot" aria-hidden="true" />
      <span>{activity}</span>
    </div>}
    {products.length > 0 && <ProductCards products={products} onAction={onQuote} />}
    {sources.length > 0 && <div className="source-pills" aria-label="Nguồn tham khảo">
      {sources.map(source => {
        const isHttp = /^https?:\/\//i.test(source.url ?? "");
        const label = (isHttp && sourceHost(source.url)) || source.title;
        return isHttp ? (
          <a key={source.id} className="source-pill" href={source.url} target="_blank" rel="noreferrer" title={source.title}>
            <svg width="12" height="12" viewBox="0 0 16 16" fill="none" aria-hidden="true">
              <circle cx="8" cy="8" r="6" stroke="currentColor" strokeWidth="1.4" />
              <path d="M2 8h12M8 2a8.5 8.5 0 0 1 0 12M8 2a8.5 8.5 0 0 0 0 12" stroke="currentColor" strokeWidth="1.2" />
            </svg>
            <span>{label}</span>
          </a>
        ) : (
          <span key={source.id} className="source-pill" title={source.title}><span>{label}</span></span>
        );
      })}
    </div>}
  </article>;
}

createRoot(document.getElementById("root")).render(<App />);
