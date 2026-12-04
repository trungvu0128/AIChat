import { useEffect, useRef, useState } from "react";
import { readImage, isSupportedImage } from "./image-file";
import { showroomRequest } from "./showroom-api";
import "./showroom.css";

const money = new Intl.NumberFormat("vi-VN", { style: "currency", currency: "VND" });
const maxPrice = 2_147_483_647;
const imageAccept = "image/png,image/jpeg,image/webp";
const imageError = "Chọn ảnh PNG, JPEG hoặc WebP tối đa 4 MB.";
const availabilityLabels = {
  in_stock: "Còn hàng", out_of_stock: "Hết hàng",
  available: "Có sẵn", unavailable: "Chưa có sẵn", on_request: "Liên hệ để xác nhận"
};

function displayPrice(product) {
  if (Number.isFinite(product.price?.amount) && /^[A-Z]{3}$/.test(product.price.currency)) {
    return new Intl.NumberFormat("vi-VN", { style: "currency", currency: product.price.currency }).format(product.price.amount);
  }
  return product.priceVnd ? money.format(product.priceVnd) : "Liên hệ báo giá";
}

function PhotoPicker({ label, file, onChange }) {
  return <label>
    {label}
    <span className="shop-file-caption">
      <span>Chọn ảnh</span><span>{file?.name ?? "Chưa chọn ảnh"}</span>
    </span>
    <input className="sr-only shop-file-input" type="file" accept={imageAccept} onChange={onChange} />
  </label>;
}

export function ProductCards({ products, onAction, selectedSkus, demo = false }) {
  return <div className="product-grid">
    {products.map(product => {
      const selected = selectedSkus?.includes(product.sku);
      return <article className="product-card" key={product.sku}>
        {product.imageUrl && <div className="product-photo"><img src={product.imageUrl} alt={product.title} loading="lazy"
          referrerPolicy="no-referrer" onError={event => { event.currentTarget.hidden = true; }} /></div>}
        <div className="product-info">
          <div className="product-spec">{product.sku}{product.dimensions && ` · ${product.dimensions}`}</div>
          <h3>{product.title}</h3>
          <p className="product-price">{displayPrice(product)}</p>
          {Object.hasOwn(availabilityLabels, product.availability)
            && <p className="product-spec">{availabilityLabels[product.availability]}</p>}
          {product.description && <p className="product-description">{product.description}</p>}
          <div className="product-actions">
            <button type="button" className="shop-button secondary" aria-pressed={selected}
              disabled={!selected && selectedSkus?.length >= 3} onClick={() => onAction(product)}>
              {selectedSkus ? (selected ? "Đã chọn" : "Chọn mẫu") : "Yêu cầu báo giá"}
            </button>
            {product.productUrl && !demo && <a href={product.productUrl} target="_blank" rel="noreferrer">Chi tiết ↗</a>}
          </div>
        </div>
      </article>;
    })}
  </div>;
}

export function QuoteDialog({ products, budget, initialContact, initialNotes, initialPhoto, siteKey, trigger, onSaved, onClose }) {
  const dialog = useRef(null);
  const submitting = useRef(false);
  const [requestId] = useState(() => crypto.randomUUID());
  const [photo, setPhoto] = useState(initialPhoto ?? null);
  const [state, setState] = useState({});

  useEffect(() => {
    dialog.current.showModal();
    return () => { if (trigger?.isConnected) trigger.focus(); };
  }, [trigger]);

  async function submit(event) {
    event.preventDefault();
    if (submitting.current) return;
    submitting.current = true;
    const form = new FormData(event.currentTarget);
    setState({ busy: true });
    try {
      const imageData = photo instanceof File ? await readImage(photo) : photo;
      const { id } = await showroomRequest("quotes", { signal: AbortSignal.timeout(25_000), body: {
        requestId, skus: products.map(product => product.sku), name: form.get("name"), contact: form.get("contact"),
        budgetVnd: form.get("budget") ? Number(form.get("budget")) : null, notes: form.get("notes"), imageData,
        siteKey: siteKey || null
      } });
      setState({ id });
      onSaved?.();
    } catch (error) {
      setState({ error: error.name === "TimeoutError" ? "Chưa nhận được xác nhận. Hãy thử gửi lại." : error.message });
    } finally {
      submitting.current = false;
    }
  }

  return <dialog className="shop-dialog" ref={dialog} aria-labelledby="quote-title" onCancel={event => {
    event.preventDefault();
    if (!submitting.current) onClose();
  }}>
    <h2 id="quote-title">{state.id ? "Đã gửi yêu cầu báo giá" : "Yêu cầu báo giá"}</h2>
    {state.id ? <div className="shop-form">
      <p role="status">Yêu cầu đã vào hộp thư. Mã theo dõi <strong>{state.id.slice(0, 8).toUpperCase()}</strong>.</p>
      <button type="button" className="shop-button" autoFocus onClick={onClose}>Xong</button>
    </div> : <form className="shop-form" onSubmit={submit}>
      <ul className="shop-quote-products">{products.map(product => <li key={product.sku}>{product.title} <span>{product.sku}</span></li>)}</ul>
      <fieldset disabled={state.busy}>
        <label>Tên của bạn<input name="name" required autoFocus maxLength={80} autoComplete="name" /></label>
        <label>Số điện thoại hoặc email<input name="contact" required minLength={5} maxLength={120} defaultValue={initialContact} /></label>
        <label>Ngân sách tối đa (đ)<input type="number" name="budget" min="1" max={maxPrice} step="1" defaultValue={budget} /></label>
        <label>Ghi chú<textarea name="notes" maxLength={1000} rows={2} defaultValue={initialNotes} /></label>
        {photo ? <div className="shop-photo-file">
          <span>{photo instanceof File ? photo.name : "Ảnh tham khảo đã đính kèm"}</span>
          <button type="button" className="shop-button secondary" onClick={() => setPhoto(null)}>Bỏ ảnh</button>
        </div> : <PhotoPicker label="Ảnh tham khảo (tùy chọn)" onChange={event => {
          const file = event.target.files[0];
          if (!file) return;
          if (isSupportedImage(file)) { setPhoto(file); setState({}); }
          else { event.target.value = ""; setState({ error: imageError }); }
        }} />}
      </fieldset>
      {state.error && <p className="shop-error" role="alert">{state.error}</p>}
      <div className="shop-form-actions">
        <button type="button" className="shop-button secondary" onClick={onClose} disabled={state.busy}>Hủy</button>
        <button type="submit" className="shop-button" disabled={state.busy}>{state.busy ? "Đang gửi…" : "Gửi yêu cầu"}</button>
      </div>
    </form>}
  </dialog>;
}
