import os
import tempfile
import threading
import modal

app = modal.App("whisper-stt")

hf_cache = modal.Volume.from_name("whisper-hf-cache", create_if_missing=True)

image = (
    modal.Image.debian_slim(python_version="3.11")
    .apt_install("ffmpeg")
    .pip_install("faster-whisper", "fastapi[standard]", "python-multipart")
    .env({"HF_HOME": "/cache/hf"})
)


@app.cls(
    image=image,
    gpu="T4",
    scaledown_window=120,
    min_containers=0,
    volumes={"/cache/hf": hf_cache},
)
@modal.concurrent(max_inputs=4)
class WhisperSttService:
    @modal.enter()
    def load(self):
        from faster_whisper import WhisperModel

        model_id = os.environ.get("WHISPER_MODEL", "large-v3")
        self.model_id = model_id
        self.model = WhisperModel(model_id, device="cuda", compute_type="float16")
        self.lock = threading.Lock()
        hf_cache.commit()

    @modal.asgi_app()
    def web(self):
        from fastapi import FastAPI, File, Form, Header, HTTPException, UploadFile

        api = FastAPI(title="Faster-Whisper large-v3 STT on Modal")
        expected_key = (os.environ.get("STT_API_KEY") or "").strip()

        def check_auth(authorization: str | None):
            if not expected_key:
                return
            token = (authorization or "").removeprefix("Bearer ").strip()
            if token != expected_key:
                raise HTTPException(status_code=401, detail="Unauthorized")

        @api.get("/health")
        def health():
            return {"ok": True, "model": f"faster-whisper/{self.model_id}"}

        @api.post("/v1/audio/transcriptions")
        async def transcribe(
            file: UploadFile = File(...),
            model: str = Form(default="large-v3"),
            language: str | None = Form(default=None),
            prompt: str | None = Form(default=None),
            authorization: str | None = Header(default=None),
        ):
            check_auth(authorization)
            data = await file.read()
            if not data:
                raise HTTPException(status_code=400, detail="Empty audio file")

            lang = (language or "").strip().lower() or None
            if lang == "auto":
                lang = None
            suffix = os.path.splitext(file.filename or "audio.webm")[1] or ".webm"

            with tempfile.NamedTemporaryFile(suffix=suffix) as tmp:
                tmp.write(data)
                tmp.flush()
                with self.lock:
                    segments, info = self.model.transcribe(
                        tmp.name,
                        language=lang,
                        initial_prompt=(prompt or "").strip() or None,
                        beam_size=5,
                        vad_filter=True,
                        vad_parameters={"min_silence_duration_ms": 350},
                    )
                    text = " ".join(seg.text.strip() for seg in segments if seg.text).strip()

            return {
                "text": text,
                "language": getattr(info, "language", lang),
                "model": self.model_id,
            }

        return api
