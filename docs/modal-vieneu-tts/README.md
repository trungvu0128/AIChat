# Deploy VieNeu-TTS + Faster-Whisper large-v3 STT chung 1 GPU T4 trên Modal

Gộp cả **VieNeu-TTS** (~2–3 GB VRAM) và **Faster-Whisper `large-v3`** (~3.5 GB VRAM) vào cùng 1 container GPU `T4` (16 GB VRAM) để không tốn gấp đôi credit giữ ấm (`scaledown_window=30`).

## Deploy / Cập nhật

```powershell
modal deploy docs/modal-vieneu-tts/modal_tts.py
```

Sau khi deploy xong, cùng 1 URL `https://<workspace>--vieneu-tts-vieneuservice-web.modal.run` sẽ phục vụ cả:
- `POST /v1/audio/speech` — VieNeu-TTS (25 giọng tiếng Việt)
- `POST /v1/audio/transcriptions` — Faster-Whisper `large-v3` (`vad_filter=True`)
- `GET /v1/audio/voices` — Danh sách giọng preset
- `GET /health` — Kiểm tra trạng thái cả TTS và STT
