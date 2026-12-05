# Deploy VieNeu-TTS lên Modal (Free $30/tháng, GPU T4 scale-to-zero)

## 1. Cài đặt & đăng nhập Modal (chỉ làm 1 lần)

```bash
pip install -U modal
modal setup
```

*(Nên vào trang **Usage & billing** trên Modal → bấm **Set spend limit** đặt `$0` để đảm bảo không bị trừ tiền thẻ nếu vượt quá `$30` credit miễn phí/tháng.)*

## 2. Deploy lên Modal

```bash
modal deploy docs/modal-vieneu-tts/modal_tts.py
```

Sau khi deploy xong, Modal sẽ in ra URL dạng:
`https://<workspace>--vieneu-tts-vieneuservice-web.modal.run`

Kiểm tra thử:
- `GET https://<url-cua-ban>/health`
- `GET https://<url-cua-ban>/v1/audio/voices`

## 3. Gắn vào `9router` & `AIChat`

1. Mở **`https://9router.trungvudev.xyz/dashboard/media-providers/tts/selfhosted-tts`**, đổi **Base URL** của connection `tts` sang `https://<url-cua-ban>` (không có `/v1` ở cuối).
2. Trên **`https://chatbot.trungvudev.xyz`**, mở **Cài đặt → Giọng đọc AI (TTS)** chọn `selfhosted-tts/vieneu-tts` (hoặc bất kỳ giọng preset nào từ `/v1/audio/voices`).
3. Nếu Modal đang ngủ (cold start lần đầu mất vài giây) hoặc hết credit `$30`, `AIChat` tự động fallback sang `edge-tts/vi-VN-HoaiMyNeural`.
