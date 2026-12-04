import { useEffect, useState } from "react";
import {
  createShop,
  deleteShop,
  fetchShopCatalog,
  fetchShops,
  importShopCatalog,
  seedDemoShops
} from "./chat-api";
import { downloadSampleCsv } from "./csv-sample";

const KIND_LABELS = {
  product: "Sản phẩm",
  service: "Dịch vụ",
  knowledge: "Kiến thức"
};

const AVAILABILITY_LABELS = {
  in_stock: "Còn hàng",
  out_of_stock: "Hết hàng",
  available: "Có sẵn",
  unavailable: "Tạm ngừng",
  on_request: "Liên hệ"
};

const moneyFormatter = new Intl.NumberFormat("vi-VN", { style: "currency", currency: "VND" });

function formatItemPrice(price) {
  if (!price || !Number.isFinite(Number(price.amount))) return "—";
  if (price.currency && /^[A-Z]{3}$/.test(price.currency)) {
    try {
      return new Intl.NumberFormat("vi-VN", { style: "currency", currency: price.currency }).format(price.amount);
    } catch { /* Fall back to VND formatting. */ }
  }
  return moneyFormatter.format(price.amount);
}

export default function ShopsPage({
  postgresConnected,
  selectedSiteKey,
  onSelectSiteKey,
  onTestInPlayground,
  onOpenWidget
}) {
  const [shops, setShops] = useState([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [note, setNote] = useState("");

  const [creating, setCreating] = useState(false);
  const [newSiteKey, setNewSiteKey] = useState("");
  const [newName, setNewName] = useState("");
  const [newIndustry, setNewIndustry] = useState("");
  const [newPrompt, setNewPrompt] = useState("");
  const [newOrigins, setNewOrigins] = useState("");

  const [editName, setEditName] = useState("");
  const [editIndustry, setEditIndustry] = useState("");
  const [editPrompt, setEditPrompt] = useState("");
  const [editOrigins, setEditOrigins] = useState("");
  const [savingShop, setSavingShop] = useState(false);

  const [importFile, setImportFile] = useState(null);
  const [importReplace, setImportReplace] = useState(true);
  const [importBusy, setImportBusy] = useState(false);

  const [catalogKind, setCatalogKind] = useState("");
  const [catalogQuery, setCatalogQuery] = useState("");
  const [catalogItems, setCatalogItems] = useState([]);
  const [catalogTotal, setCatalogTotal] = useState(0);
  const [catalogBusy, setCatalogBusy] = useState(false);

  async function reloadShops(preferSiteKey) {
    if (!postgresConnected) return;
    setBusy(true);
    try {
      const list = await fetchShops();
      setShops(list);
      const targetKey = preferSiteKey ?? selectedSiteKey;
      if (list.length > 0 && (!targetKey || !list.some(s => s.siteKey === targetKey))) {
        onSelectSiteKey?.(list[0].siteKey);
      } else if (preferSiteKey) {
        onSelectSiteKey?.(preferSiteKey);
      }
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  useEffect(() => {
    reloadShops();
  }, [postgresConnected]);

  const activeShop = shops.find(shop => shop.siteKey === selectedSiteKey) ?? shops[0] ?? null;

  useEffect(() => {
    if (!activeShop) {
      setEditName("");
      setEditIndustry("");
      setEditPrompt("");
      setEditOrigins("");
      setCatalogItems([]);
      setCatalogTotal(0);
      return;
    }
    setEditName(activeShop.name ?? "");
    setEditIndustry(activeShop.industry ?? "");
    setEditPrompt(activeShop.domainPrompt ?? "");
    setEditOrigins((activeShop.allowedOrigins ?? []).join("\n"));
  }, [activeShop?.siteKey, activeShop?.updatedAt]);

  useEffect(() => {
    if (!postgresConnected || !activeShop?.siteKey) return;
    const controller = new AbortController();
    setCatalogBusy(true);
    fetchShopCatalog(activeShop.siteKey, { kind: catalogKind, q: catalogQuery }, controller.signal)
      .then(data => {
        setCatalogItems(data.items ?? []);
        setCatalogTotal(data.total ?? 0);
      })
      .catch(err => {
        if (err?.name !== "AbortError") setError(err.message);
      })
      .finally(() => setCatalogBusy(false));
    return () => controller.abort();
  }, [postgresConnected, activeShop?.siteKey, activeShop?.updatedAt, catalogKind, catalogQuery]);

  async function handleSeedDemos() {
    setError("");
    setNote("");
    setBusy(true);
    try {
      const list = await seedDemoShops();
      setShops(list);
      if (list.length > 0 && !list.some(s => s.siteKey === selectedSiteKey)) {
        onSelectSiteKey?.(list[0].siteKey);
      }
      setNote("Đã nạp 2 shop mẫu (Thời trang & Tech) cùng dataset vào PostgreSQL.");
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  async function handleCreateShop(event) {
    event.preventDefault();
    setError("");
    setNote("");
    setBusy(true);
    try {
      const created = await createShop({
        siteKey: newSiteKey.trim().toLowerCase(),
        name: newName.trim(),
        industry: newIndustry.trim() || "general",
        domainPrompt: newPrompt.trim(),
        allowedOrigins: newOrigins.split(/[\n,]+/).map(s => s.trim()).filter(Boolean)
      });
      await reloadShops(created.siteKey);
      setCreating(false);
      setNewSiteKey("");
      setNewName("");
      setNewIndustry("");
      setNewPrompt("");
      setNewOrigins("");
      setNote(`Đã tạo shop "${created.name}" (${created.siteKey}).`);
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  async function handleSaveShop(event) {
    event.preventDefault();
    if (!activeShop) return;
    setError("");
    setNote("");
    setSavingShop(true);
    try {
      const updated = await createShop({
        siteKey: activeShop.siteKey,
        name: editName.trim(),
        industry: editIndustry.trim() || "general",
        domainPrompt: editPrompt.trim(),
        allowedOrigins: editOrigins.split(/[\n,]+/).map(s => s.trim()).filter(Boolean)
      });
      await reloadShops(updated.siteKey);
      setNote(`Đã lưu thông tin shop "${updated.name}".`);
    } catch (err) {
      setError(err.message);
    } finally {
      setSavingShop(false);
    }
  }

  async function handleDeleteShop(siteKey) {
    setError("");
    setNote("");
    setBusy(true);
    try {
      await deleteShop(siteKey);
      const list = await fetchShops();
      setShops(list);
      onSelectSiteKey?.(list[0]?.siteKey ?? "");
      setNote(`Đã xóa shop "${siteKey}".`);
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  async function handleImport(event) {
    event.preventDefault();
    if (!activeShop || !importFile) return;
    setError("");
    setNote("");
    setImportBusy(true);
    try {
      const res = await importShopCatalog(activeShop.siteKey, importFile, { replaceAll: importReplace });
      await reloadShops(activeShop.siteKey);
      setImportFile(null);
      event.target.reset();
      setNote(`Import thành công vào ${activeShop.siteKey}: thêm/cập nhật ${res.imported} mục, giữ nguyên ${res.skippedUnchanged}, xóa ${res.removed}.`);
    } catch (err) {
      setError(err.message);
    } finally {
      setImportBusy(false);
    }
  }

  if (!postgresConnected) {
    return (
      <div className="manage-scroll">
        <div className="manage-container">
          <section className="manage-card">
            <h2>PostgreSQL chưa sẵn sàng</h2>
            <p className="panel-muted">
              Tính năng quản lý nhiều shop, lưu dataset riêng theo ngành hàng và chỉnh sửa catalog yêu cầu kết nối PostgreSQL (`pgvector`).
              Kiểm tra cấu hình kết nối trong `UserSecrets` / biến môi trường rồi tải lại trang.
            </p>
            <div className="panel-actions">
              <button type="button" className="chip" onClick={() => downloadSampleCsv(null)}>
                Tải file CSV mẫu
              </button>
            </div>
          </section>
        </div>
      </div>
    );
  }

  return (
    <div className="manage-scroll">
      <div className="manage-container">
        <div className="manage-header-row">
        <div>
          <h2>Quản lý Shop &amp; Dataset</h2>
          <p className="panel-muted">Tạo cửa hàng (`siteKey`), cấu hình prompt theo ngành hàng, import CSV/JSON và kiểm tra toàn bộ dữ liệu đã nạp.</p>
        </div>
        <div className="panel-actions">
          <button type="button" className="chip" disabled={busy} onClick={handleSeedDemos}>
            {busy ? "Đang nạp…" : "Nạp 2 shop mẫu"}
          </button>
          <button type="button" className="chip primary" onClick={() => { setCreating(v => !v); setError(""); }}>
            {creating ? "Đóng form tạo shop" : "+ Tạo shop mới"}
          </button>
        </div>
      </div>

      {error && <p className="panel-error" role="alert">{error}</p>}
      {note && <p className="panel-note" role="status">{note}</p>}

      {creating && (
        <form className="manage-card" onSubmit={handleCreateShop}>
          <h3>Tạo shop / ngành hàng mới</h3>
          <div className="manage-form-grid">
            <div>
              <label htmlFor="ms-new-key">Mã siteKey</label>
              <input id="ms-new-key" value={newSiteKey} maxLength={63} required
                placeholder="VD: aura-spa-01" onChange={e => setNewSiteKey(e.target.value)} />
            </div>
            <div>
              <label htmlFor="ms-new-name">Tên hiển thị</label>
              <input id="ms-new-name" value={newName} maxLength={120} required
                placeholder="VD: Aura Beauty Spa" onChange={e => setNewName(e.target.value)} />
            </div>
            <div>
              <label htmlFor="ms-new-industry">Ngành hàng</label>
              <input id="ms-new-industry" value={newIndustry} maxLength={64}
                placeholder="VD: Thời trang, Điện tử, Spa" onChange={e => setNewIndustry(e.target.value)} />
            </div>
          </div>
          <div className="manage-field">
            <label htmlFor="ms-new-prompt">Hướng dẫn tư vấn ngành (`domainPrompt`)</label>
            <textarea id="ms-new-prompt" rows={2} maxLength={2000} value={newPrompt}
              placeholder="VD: Xưng em, tư vấn liệu trình phù hợp loại da và hỏi tình trạng da hiện tại…"
              onChange={e => setNewPrompt(e.target.value)} />
          </div>
          <div className="manage-field">
            <label htmlFor="ms-new-origins">Tên miền được phép nhúng Widget (`allowedOrigins` — để trống = cho phép mọi nơi)</label>
            <textarea id="ms-new-origins" rows={2} value={newOrigins}
              placeholder={"https://knott.vn\nhttps://*.knott.vn"}
              onChange={e => setNewOrigins(e.target.value)} />
          </div>
          <div className="panel-actions">
            <button type="submit" className="chip primary" disabled={busy}>Lưu &amp; Tạo shop</button>
            <button type="button" className="chip" onClick={() => setCreating(false)}>Hủy</button>
          </div>
        </form>
      )}

      <div className="manage-split">
        <aside className="manage-list-col" aria-label="Danh sách shop">
          {shops.length === 0 ? (
            <div className="manage-card">
              <p className="panel-muted">Chưa có shop nào trong PostgreSQL. Bấm <strong>Nạp 2 shop mẫu</strong> hoặc <strong>+ Tạo shop mới</strong> ở trên.</p>
            </div>
          ) : shops.map(shop => {
            const active = activeShop?.siteKey === shop.siteKey;
            return (
              <button
                key={shop.siteKey}
                type="button"
                className={`shop-list-card${active ? " active" : ""}`}
                onClick={() => { onSelectSiteKey?.(shop.siteKey); setNote(""); setError(""); }}
              >
                <div className="shop-list-head">
                  <strong>{shop.name}</strong>
                  <span className="cap-badge">{shop.industry}</span>
                </div>
                <code>{shop.siteKey}</code>
                <div className="shop-list-stats">
                  <span>{shop.productCount} SP</span>
                  <span>· {shop.serviceCount} DV</span>
                  <span>· {shop.knowledgeCount} KT</span>
                </div>
              </button>
            );
          })}
        </aside>

        <section className="manage-detail-col">
          {!activeShop ? (
            <div className="manage-card"><p className="panel-muted">Chọn một shop ở cột bên trái để chỉnh sửa và xem catalog.</p></div>
          ) : (
            <>
              <form className="manage-card" onSubmit={handleSaveShop}>
                <div className="manage-card-head">
                  <div>
                    <h3>{activeShop.name}</h3>
                    <code>siteKey: {activeShop.siteKey}</code>
                  </div>
                  <div className="panel-actions">
                    <button type="button" className="chip" onClick={() => onTestInPlayground?.(activeShop.siteKey)}>
                      Test ở Playground →
                    </button>
                    <button type="button" className="chip" onClick={() => onOpenWidget?.(activeShop.siteKey)}>
                      Cấu hình Widget →
                    </button>
                  </div>
                </div>

                <div className="manage-form-grid">
                  <div>
                    <label htmlFor="ms-edit-name">Tên shop</label>
                    <input id="ms-edit-name" value={editName} maxLength={120} required onChange={e => setEditName(e.target.value)} />
                  </div>
                  <div>
                    <label htmlFor="ms-edit-industry">Ngành hàng</label>
                    <input id="ms-edit-industry" value={editIndustry} maxLength={64} onChange={e => setEditIndustry(e.target.value)} />
                  </div>
                </div>

                <div className="manage-field">
                  <label htmlFor="ms-edit-prompt">Hướng dẫn tư vấn của shop (`domainPrompt`)</label>
                  <textarea id="ms-edit-prompt" rows={3} maxLength={2000} value={editPrompt}
                    onChange={e => setEditPrompt(e.target.value)} />
                </div>

                <div className="manage-field">
                  <label htmlFor="ms-edit-origins">Tên miền được phép nhúng Widget (`allowedOrigins` — mỗi dòng 1 domain, để trống = mở)</label>
                  <textarea id="ms-edit-origins" rows={2} value={editOrigins}
                    placeholder={"https://knott.vn\nhttps://*.knott.vn"}
                    onChange={e => setEditOrigins(e.target.value)} />
                  {activeShop.allowedOrigins?.length > 0 && (
                    <div className="shop-attr-chips">
                      <span className="panel-muted">Đang khóa cho:</span>
                      {activeShop.allowedOrigins.map(origin => <span className="cap-badge ok" key={origin}>{origin}</span>)}
                    </div>
                  )}
                </div>

                {activeShop.attributeKeys?.length > 0 && (
                  <div className="shop-attr-chips" aria-label="Thuộc tính lọc JSONB của shop">
                    <span className="panel-muted">Thuộc tính lọc:</span>
                    {activeShop.attributeKeys.map(attr => <span className="cap-badge ok" key={attr}>{attr}</span>)}
                  </div>
                )}

                <div className="manage-card-foot">
                  <button type="submit" className="chip primary" disabled={savingShop}>
                    {savingShop ? "Đang lưu…" : "Lưu thay đổi shop"}
                  </button>
                  <button type="button" className="chip danger" disabled={busy} onClick={() => handleDeleteShop(activeShop.siteKey)}>
                    Xóa shop
                  </button>
                </div>
              </form>

              <form className="manage-card" onSubmit={handleImport}>
                <div className="manage-card-head">
                  <div>
                    <h3>Import Dataset (.csv / .json)</h3>
                    <p className="panel-muted">Các cột ngoài chuẩn (`size`, `color`, `ram`, `warranty`…) tự động lưu vào `attributes` JSONB và tạo vector tìm kiếm.</p>
                  </div>
                  <button type="button" className="chip" onClick={() => downloadSampleCsv(activeShop)}>
                    Tải file CSV mẫu
                  </button>
                </div>

                <input
                  type="file"
                  accept=".csv,.json,text/csv,application/json"
                  disabled={importBusy}
                  onChange={e => { setImportFile(e.target.files?.[0] ?? null); setError(""); }}
                />

                <label className="setting-toggle">
                  <input type="checkbox" checked={importReplace} onChange={e => setImportReplace(e.target.checked)} />
                  <span>
                    <strong>Thay thế toàn bộ catalog cũ của shop</strong>
                    <small>Bỏ tick nếu bạn chỉ muốn thêm/cập nhật thêm sản phẩm mới mà giữ lại mục cũ.</small>
                  </span>
                </label>

                <div className="panel-actions">
                  <button type="submit" className="chip primary" disabled={!importFile || importBusy}>
                    {importBusy ? "Đang import & sinh vector…" : `Import vào ${activeShop.siteKey}`}
                  </button>
                </div>
              </form>

              <section className="manage-card">
                <div className="manage-card-head">
                  <div>
                    <h3>Dữ liệu Catalog đã nạp ({catalogTotal} mục)</h3>
                    <p className="panel-muted">Hiển thị tối đa 200 bản ghi khớp bộ lọc.</p>
                  </div>
                  <div className="catalog-filters">
                    <select aria-label="Lọc theo loại" value={catalogKind} onChange={e => setCatalogKind(e.target.value)}>
                      <option value="">Tất cả loại</option>
                      <option value="product">Sản phẩm (product)</option>
                      <option value="service">Dịch vụ (service)</option>
                      <option value="knowledge">Kiến thức (knowledge)</option>
                    </select>
                    <input type="search" value={catalogQuery} placeholder="Tìm tên, SKU, danh mục…"
                      onChange={e => setCatalogQuery(e.target.value)} />
                  </div>
                </div>

                {catalogBusy ? (
                  <p className="panel-muted">Đang tải catalog…</p>
                ) : catalogItems.length === 0 ? (
                  <p className="panel-muted">Chưa có bản ghi nào khớp điều kiện.</p>
                ) : (
                  <div className="catalog-table-wrap">
                    <table className="catalog-table">
                      <thead>
                        <tr>
                          <th>SKU / Mã</th>
                          <th>Tên &amp; mô tả</th>
                          <th>Loại</th>
                          <th>Danh mục</th>
                          <th>Giá</th>
                          <th>Thuộc tính JSONB</th>
                        </tr>
                      </thead>
                      <tbody>
                        {catalogItems.map(item => {
                          const attrs = item.attributes ? Object.entries(item.attributes) : [];
                          return (
                            <tr key={item.id}>
                              <td><code>{item.sku || item.id}</code></td>
                              <td>
                                <strong>{item.title}</strong>
                                {item.text && <div className="table-desc">{item.text}</div>}
                              </td>
                              <td className="col-nowrap"><span className="cap-badge">{KIND_LABELS[item.kind] ?? item.kind}</span></td>
                              <td className="col-nowrap">{item.category || "—"}</td>
                              <td className="col-nowrap">
                                <div>{formatItemPrice(item.price)}</div>
                                {item.availability && <small className="table-muted">{AVAILABILITY_LABELS[item.availability] ?? item.availability}</small>}
                              </td>
                              <td>
                                {attrs.length > 0 ? (
                                  <div className="shop-attr-chips">
                                    {attrs.map(([k, v]) => <span className="cap-badge ok" key={k}>{k}: {v}</span>)}
                                  </div>
                                ) : "—"}
                              </td>
                            </tr>
                          );
                        })}
                      </tbody>
                    </table>
                  </div>
                )}
              </section>
            </>
          )}
        </section>
      </div>
      </div>
    </div>
  );
}
