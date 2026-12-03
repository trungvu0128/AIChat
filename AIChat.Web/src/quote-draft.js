export function quoteDraftFromMessage(text, messages) {
  const normalized = text.normalize("NFC").toLowerCase();
  if (!/^\s*(?:(?:tôi|mình|em|anh|chị|bạn|cho|muốn|đang)\s+){0,4}(?:(?:cần|xin|yêu cầu|gửi(?: yêu cầu)?) báo giá|báo giá giúp)/u.test(normalized)) return null;

  const knownProducts = new Map(messages.flatMap(message => message.products ?? []).map(product => [product.sku, product]));
  const words = new Set(normalized.split(/[^\p{L}\p{N}-]+/u));
  const products = [...knownProducts.values()].filter(product => words.has(product.sku.toLowerCase())
    || normalized.includes(product.title.normalize("NFC").toLowerCase()));
  if (products.length === 0 || products.length > 3) return null;

  const email = text.includes("@") ? text.match(/[\w.+-]+@[a-z\d-]+(?:\.[a-z\d-]+)+/i)?.[0] : undefined;
  const phone = text.match(/(?:liên hệ|sđt|điện thoại)\s*:\s*(\+?\d[\d ().-]{6,20}\d)/iu)?.[1];
  const amount = text.match(/ngân sách[^\d\n]{0,30}(\d{1,3}(?:[.,]\d{3})+|\d+)\s*(?:₫|đồng|đ|vnd)(?!\p{L})/iu)?.[1];
  const budget = amount ? Number(amount.replace(/[.,]/g, "")) : undefined;
  const quantity = products.length === 1 ? text.match(/\b([1-9]\d{0,5})\s+(?:cái|chiếc|bộ)\s+/iu)?.[1] : undefined;
  return {
    products,
    initialContact: email ?? phone,
    budget: budget > 0 && budget <= 2_147_483_647 ? budget : undefined,
    initialNotes: quantity ? `Số lượng cần báo giá: ${quantity}.` : undefined
  };
}
