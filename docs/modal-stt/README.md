# Deploy Faster-Whisper large-v3 STT lên Modal (GPU T4, $30 free/tháng)

- Model: `faster-whisper` `large-v3` (`float16` trên GPU `T4`), chính xác hơn `whisper-large-v3-turbo`, hỗ trợ đa ngôn ngữ (Việt, Anh, Hàn, Nhật...).
- Bật sẵn **`vad_filter=True`** (Silero VAD) để loại bỏ đoạn im lặng trước khi nhận diện, tránh lỗi ảo giác khi mic im lặng.
- Endpoint chuẩn OpenAI `POST /v1/audio/transcriptions`.

## Deploy

```powershell
modal deploy docs/modal-stt/modal_stt.py
```

Sau khi deploy xong, bạn sẽ nhận được URL dạng:
`https://<workspace>--whisper-stt-whispersttservice-web.modal.run`

Kiểm tra nhanh:
- `GET https://<url>/health` → `{"ok":true,"model":"faster-whisper/large-v3"}`
