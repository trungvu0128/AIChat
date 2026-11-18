import { useEffect, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import { streamReply, visibleAssistantText } from "./chat-api";
import ChatMarkdown from "./ChatMarkdown";
import "./studio.css";

const storageKey = "aichat.studio.chats.v1";
const newChatKey = "new-chat";
const messageClock = new Intl.DateTimeFormat("vi-VN", { hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
const messageDate = new Intl.DateTimeFormat("vi-VN", { year: "numeric", month: "2-digit", day: "2-digit" });
const imageTypes = new Set(["image/png", "image/jpeg", "image/webp"]);
const presets = {
  "Viết nội dung": "Hãy giúp tôi viết và chỉnh sửa nội dung. Hỏi đối tượng đọc và mục tiêu trước khi góp ý. Giữ giọng văn của tôi.",
  "Review mã": "Hãy review mã nguồn, ưu tiên tính đúng, trường hợp biên và độ dễ đọc. Giải thích vấn đề và đề xuất cách sửa cụ thể.",
  "Lên kế hoạch": "Hãy giúp tôi xây dựng kế hoạch thực tế. Hỏi mục tiêu, thời hạn và nguồn lực, sau đó đề xuất các bước theo thứ tự ưu tiên."
};

function loadChats() {
  try {
    const chats = JSON.parse(localStorage.getItem(storageKey) ?? "[]");
    if (Array.isArray(chats)) {
      return chats.filter(chat => typeof chat?.name === "string" && Array.isArray(chat.messages))
        .map(chat => ({ ...chat, context: typeof chat.context === "string" ? chat.context : "", id: chat.id ?? crypto.randomUUID() }));
    }
  } catch {
    // The workspace still works when browser storage is unavailable.
  }
  return [];
}

function ContextPanel({ name, context, onName, onContext, onClose, disabled }) {
  return <aside className="context-panel" id="context-panel" aria-labelledby="context-heading">
    <header className="context-head">
      <div className="context-mark" aria-hidden="true">✦</div>
      <div><h2 id="context-heading">Ngữ cảnh</h2><p>Hướng dẫn AI trong cuộc trò chuyện này.</p></div>
      <button type="button" className="icon-button" onClick={onClose} aria-label="Đóng ngữ cảnh">×</button>
    </header>
    <fieldset disabled={disabled}>
      <label htmlFor="chat-name">Tên cuộc trò chuyện</label>
      <input id="chat-name" value={name} maxLength={80} onChange={event => onName(event.target.value)} placeholder="Ví dụ: Kế hoạch sản phẩm" />
      <label htmlFor="chat-context">Hướng dẫn cho AI</label>
      <textarea id="chat-context" value={context} maxLength={8000} rows={6} onChange={event => onContext(event.target.value)} placeholder="Mô tả vai trò, mục tiêu hoặc cách AI nên trả lời…" aria-describedby="context-count" />
      <div className="count" id="context-count">{context.length.toLocaleString("vi-VN")} / 8.000</div>
      <div className="presets" aria-label="Mẫu ngữ cảnh">
        {Object.entries(presets).map(([label, value]) =>
          <button className="chip" key={label} type="button" onClick={() => onContext(value)} aria-pressed={context === value}>{label}</button>)}
      </div>
    </fieldset>
  </aside>;
}

function App() {
  const [chats, setChats] = useState(loadChats);
  const [dark, setDark] = useState(() => {
    try { return localStorage.getItem("aichat.studio.theme") === "dark"; } catch { return false; }
  });
  const [activeId, setActiveId] = useState(null);
  const [draft, setDraft] = useState({ name: "", context: "" });
  const [sessions, setSessions] = useState({});
  const [contextOpen, setContextOpen] = useState(false);
  const [navOpen, setNavOpen] = useState(false);
  const [chatToDelete, setChatToDelete] = useState(null);
  const [storageError, setStorageError] = useState(false);
  const requests = useRef(new Map());
  const composer = useRef(null);
  const scrollArea = useRef(null);
  const contextButton = useRef(null);
  const active = chats.find(chat => chat.id === activeId);
  const current = active ?? draft;
  const sessionKey = active?.id ?? newChatKey;
  const { input = "", attachment = null, pending = null, interrupted = null, status = "" } = sessions[sessionKey] ?? {};
  const visibleTurn = pending ?? interrupted;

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
    scrollArea.current.scrollTop = scrollArea.current.scrollHeight;
  }, [activeId, active?.messages, pending]);

  function changeChat(id) {
    setActiveId(id);
    setNavOpen(false);
    composer.current.focus();
  }

  function updateSession(id, changes) {
    setSessions(previous => ({ ...previous, [id]: { ...previous[id], ...changes } }));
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
  }

  function updateField(field, value) {
    if (active) {
      setChats(items => items.map(chat => chat.id === activeId ? { ...chat, [field]: value } : chat));
    } else {
      setDraft(previous => ({ ...previous, [field]: value }));
    }
  }

  async function send(event) {
    event.preventDefault();
    const text = input.trim();
    if ((!text && !attachment) || requests.current.has(sessionKey)) return;
    let user = { role: "user", text: text || "Ảnh đã dán", sentAt: new Date().toISOString() };
    const chat = active ?? {
      id: crypto.randomUUID(),
      name: draft.name.trim() || user.text.slice(0, 48),
      context: draft.context,
      messages: []
    };

    if (!active) {
      setChats(items => [chat, ...items]);
      setActiveId(chat.id);
      setDraft({ name: "", context: "" });
    }
    const controller = new AbortController();
    requests.current.set(chat.id, controller);
    const isCurrentRequest = () => requests.current.get(chat.id) === controller;
    setSessions(previous => {
      const next = { ...previous, [chat.id]: { input: "", attachment: null, pending: { user, reply: "" }, status: "Đang chờ phản hồi…" } };
      if (!active) delete next[newChatKey];
      return next;
    });
    let reply = "";
    try {
      const imageData = attachment ? await readImage(attachment) : undefined;
      if (attachment) {
        const thumbnail = await createImageThumbnail(attachment);
        controller.signal.throwIfAborted();
        if (thumbnail) {
          user = { ...user, thumbnail, imageOnly: !text };
          if (isCurrentRequest()) updateSession(chat.id, { pending: { user, reply } });
        }
      }
      const { memory, images } = await streamReply(chat, { role: "user", text }, delta => {
        reply += delta;
        if (isCurrentRequest()) updateSession(chat.id, { pending: { user, reply } });
      }, controller.signal, imageData);
      controller.signal.throwIfAborted();
      if (!isCurrentRequest()) return;
      if (!reply.trim()) throw new Error("Mô hình trả về phản hồi trống. Hãy thử lại.");
      setChats(items => items.map(item => item.id === chat.id
        ? { ...item, memory, messages: [...item.messages, user, { role: "assistant", text: reply, images }] } : item));
      updateSession(chat.id, { status: "Đã nhận phản hồi." });
    } catch (error) {
      if (isCurrentRequest()) {
        const status = controller.signal.aborted ? "Đã dừng phản hồi." :
          error.name === "TimeoutError" ? "Phản hồi quá thời gian. Hãy thử lại." : error.message;
        updateSession(chat.id, { input, attachment, status, interrupted: reply.trim() ? { user, reply } : null });
      }
    } finally {
      if (isCurrentRequest()) {
        requests.current.delete(chat.id);
        updateSession(chat.id, { pending: null });
      }
    }
  }

  function pasteImage(event) {
    if (requests.current.has(sessionKey)) return;
    const image = Array.from(event.clipboardData.files).find(file => file.type.startsWith("image/"));
    if (!image) return;
    event.preventDefault();
    if (!imageTypes.has(image.type) || image.size === 0 || image.size > 4 * 1024 * 1024) {
      updateSession(sessionKey, { status: "Hãy dán ảnh PNG, JPEG hoặc WebP có dung lượng tối đa 4 MB." });
      return;
    }
    updateSession(sessionKey, { attachment: image, status: "" });
  }

  const messages = active?.messages ?? [];
  return <div className="app">
    <aside className={`sidebar${navOpen ? " open" : ""}`} aria-label="Lịch sử chat">
      <div className="brand"><span className="brand-icon" aria-hidden="true">✦</span><div>AIChat <span>Studio</span></div></div>
      <button className="new-button" type="button" onClick={() => changeChat(null)}>
        <span aria-hidden="true">＋</span> Chat mới
      </button>
      <h2>Lịch sử chat</h2>
      {chats.length === 0 && <p className="empty-history">Chưa có cuộc trò chuyện.</p>}
      <nav className="history-list" aria-label="Cuộc trò chuyện đã lưu">
        {chats.map(chat => <div className="history-row" key={chat.id}>
          <button type="button" className="history-item" aria-current={chat.id === activeId ? "true" : undefined}
            onClick={() => changeChat(chat.id)} title={chat.name}>
            <span className="bubble-icon" aria-hidden="true" /><span>{chat.name || "Chat chưa đặt tên"}</span>
          </button>
          {sessions[chat.id]?.pending && <span className="history-progress" role="status" aria-label="Đang trả lời" />}
          <button type="button" className="history-delete" onClick={() => setChatToDelete(chat)}
            aria-label={`Xóa ${chat.name || "chat chưa đặt tên"}`} title="Xóa cuộc trò chuyện">×</button>
        </div>)}
      </nav>
      <p className="local-note"><span aria-hidden="true" />{storageError ? "Không thể lưu trên trình duyệt" : "Lưu trên trình duyệt này"}</p>
    </aside>
    {navOpen && <button className="scrim" type="button" aria-label="Đóng lịch sử" onClick={() => setNavOpen(false)} />}
    <main className={`workspace${contextOpen ? " context-open" : ""}`}>
      <header className="topbar">
        <button type="button" className="icon-button mobile-menu" aria-label={navOpen ? "Đóng lịch sử" : "Mở lịch sử"} aria-expanded={navOpen} onClick={() => setNavOpen(!navOpen)}>☰</button>
        <h1>{active?.name || "Chat mới"}</h1>
        <button type="button" className="icon-button theme-toggle" aria-label="Giao diện tối" aria-pressed={dark}
          title={dark ? "Chuyển sang giao diện sáng" : "Chuyển sang giao diện tối"} onClick={() => setDark(value => !value)}>
          <span aria-hidden="true">{dark ? "☀" : "☾"}</span>
        </button>
        <button type="button" className="context-toggle" ref={contextButton} aria-expanded={contextOpen} aria-controls={contextOpen ? "context-panel" : undefined} onClick={() => setContextOpen(!contextOpen)}>
          <span aria-hidden="true">✦</span> Ngữ cảnh
        </button>
      </header>
      <div className="conversation" ref={scrollArea} aria-label="Hội thoại">
        {messages.length === 0 && !visibleTurn && <div className="welcome">
          <div className="welcome-art" aria-hidden="true"><i /><i /><i /></div>
          <div className="welcome-copy">
            <h2>Bạn muốn<br /><span>bắt đầu từ đâu?</span></h2>
            <p>Gửi tin nhắn đầu tiên hoặc thêm ngữ cảnh để AI hiểu mục tiêu của bạn.</p>
            {!contextOpen && <button className="chip" type="button" onClick={() => setContextOpen(true)}>Thiết lập ngữ cảnh <span aria-hidden="true">↗</span></button>}
          </div>
        </div>}
        {(messages.length > 0 || visibleTurn) && <div className="transcript">
          {messages.map((message, index) => <Turn message={message} key={index} />)}
          {visibleTurn && <><Turn message={visibleTurn.user} /><Turn message={{ role: "assistant", text: visibleTurn.reply || "Đang suy nghĩ…" }} /></>}
        </div>}
      </div>
      <footer className="composer-wrap">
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
            <span className="composer-context">{attachment ? "Thêm câu hỏi hoặc yêu cầu tìm ảnh nếu cần" : "Có thể dán ảnh vào tin nhắn"}</span>
            {pending ? <button type="button" className="send-button" aria-label="Dừng phản hồi" onClick={() => requests.current.get(sessionKey)?.abort()}>■</button>
              : <button type="submit" className="send-button" aria-label="Gửi tin nhắn" disabled={!input.trim() && !attachment}>↑</button>}
          </div>
        </form>
        <p className="status" role="status">{status}</p>
      </footer>
      {contextOpen && <ContextPanel name={current.name} context={current.context} disabled={Boolean(pending)}
        onName={value => updateField("name", value)} onContext={value => updateField("context", value)}
        onClose={() => { setContextOpen(false); contextButton.current.focus(); }} />}
    </main>
    {chatToDelete && <DeleteChatDialog chat={chatToDelete}
      onCancel={() => setChatToDelete(null)} onDelete={() => deleteChat(chatToDelete)} />}
  </div>;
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

function readImage(file) {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(reader.result);
    reader.onerror = () => reject(new Error("Không đọc được ảnh đã dán."));
    reader.readAsDataURL(file);
  });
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
  if (!sentAt) return null;
  const sent = new Date(sentAt);
  if (Number.isNaN(sent.getTime())) return null;
  const today = new Date();
  const yesterday = new Date(today);
  yesterday.setDate(today.getDate() - 1);
  const day = sent.toDateString();
  const label = day === today.toDateString() ? "Hôm nay"
    : day === yesterday.toDateString() ? "Hôm qua" : messageDate.format(sent);
  return <time className="message-time" dateTime={sentAt}>{label} {messageClock.format(sent)}</time>;
}

function Turn({ message }) {
  if (message.role === "user") {
    return <>
      <MessageTime sentAt={message.sentAt} />
      <article className="turn user" aria-label="Bạn">
        {message.thumbnail && <PastedImage src={message.thumbnail} />}
        {(!message.thumbnail || !message.imageOnly) && <p>{message.text}</p>}
      </article>
    </>;
  }
  const hasImages = Boolean(message.images?.length);
  return <article className="turn assistant" aria-label="AIChat">
    {!hasImages && <strong className="turn-author">✦ AIChat</strong>}
    {hasImages && <section className="catalog-gallery" aria-label="Ảnh từ catalog">
      {message.images.map(image => <figure key={image.url}>
        <a href={image.url} target="_blank" rel="noreferrer" aria-label={`Mở ảnh ${image.title} trong thẻ mới`}>
          <img src={image.url} alt={image.title} loading="lazy" referrerPolicy="no-referrer" />
          <span className="photo-open" aria-hidden="true">Mở ảnh ↗</span>
        </a>
        <figcaption>{image.title}</figcaption>
      </figure>)}
    </section>}
    <ChatMarkdown text={visibleAssistantText(message.text)} />
  </article>;
}

createRoot(document.getElementById("root")).render(<App />);
