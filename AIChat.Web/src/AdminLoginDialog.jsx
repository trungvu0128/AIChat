import { useState } from "react";
import BrandMark, { AI_NAME } from "./BrandMark";
import { loginAdmin } from "./chat-api";

export default function AdminLoginDialog({ hasUsers = false, hasAdminKey = false, onAuthenticated }) {
  const [mode, setMode] = useState(() => (hasUsers ? "user" : "key"));
  const [username, setUsername] = useState("");
  const [password, setPassword] = useState("");
  const [key, setKey] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");

  async function handleSubmit(event) {
    event.preventDefault();
    if (busy) return;
    if (mode === "user" && (!username.trim() || !password)) return;
    if (mode === "key" && !key.trim()) return;

    setError("");
    setBusy(true);
    try {
      const res = await loginAdmin(
        mode === "user" ? { username: username.trim(), password } : { key: key.trim() }
      );
      setPassword("");
      setKey("");
      onAuthenticated?.(res?.user ?? null);
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="admin-login-screen">
      <form className="admin-login-card" onSubmit={handleSubmit}>
        <div className="brand">
          <BrandMark size={40} />
          <div className="brand-copy">
            <div className="brand-name"><strong>{AI_NAME}</strong><span className="brand-tag">ADMIN</span></div>
            <span className="brand-sub">Đăng nhập khu vực quản trị Studio</span>
          </div>
        </div>

        {hasUsers && hasAdminKey && (
          <div className="settings-tabs" role="tablist">
            <button type="button" role="tab" aria-selected={mode === "user"}
              className={`settings-tab${mode === "user" ? " active" : ""}`}
              onClick={() => { setMode("user"); setError(""); }}>
              Tài khoản
            </button>
            <button type="button" role="tab" aria-selected={mode === "key"}
              className={`settings-tab${mode === "key" ? " active" : ""}`}
              onClick={() => { setMode("key"); setError(""); }}>
              Admin Key
            </button>
          </div>
        )}

        {mode === "user" ? (
          <>
            <div className="manage-field">
              <label htmlFor="admin-username-input">Tên đăng nhập</label>
              <input
                id="admin-username-input"
                type="text"
                autoFocus
                required
                autoComplete="username"
                value={username}
                placeholder="admin"
                onChange={e => { setUsername(e.target.value); if (error) setError(""); }}
              />
            </div>
            <div className="manage-field">
              <label htmlFor="admin-password-input">Mật khẩu</label>
              <input
                id="admin-password-input"
                type="password"
                required
                autoComplete="current-password"
                value={password}
                placeholder="Nhập mật khẩu…"
                onChange={e => { setPassword(e.target.value); if (error) setError(""); }}
              />
            </div>
          </>
        ) : (
          <div className="manage-field">
            <label htmlFor="admin-key-input">Khóa quản trị (`Admin Key`)</label>
            <input
              id="admin-key-input"
              type="password"
              autoFocus
              required
              value={key}
              placeholder="Nhập Admin Key…"
              onChange={e => { setKey(e.target.value); if (error) setError(""); }}
            />
          </div>
        )}

        {error && <p className="panel-error" role="alert">{error}</p>}

        <button
          type="submit"
          className="chip primary admin-login-submit"
          disabled={busy || (mode === "user" ? (!username.trim() || !password) : !key.trim())}
        >
          {busy ? "Đang xác thực…" : "Đăng nhập Studio"}
        </button>
      </form>
    </div>
  );
}
