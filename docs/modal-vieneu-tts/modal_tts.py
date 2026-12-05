import os
import subprocess
import tempfile
import threading
import modal

app = modal.App("vieneu-tts")

hf_cache = modal.Volume.from_name("vieneu-hf-cache", create_if_missing=True)

image = (
    modal.Image.from_registry("nvidia/cuda:12.4.1-cudnn-runtime-ubuntu22.04", add_python="3.11")
    .apt_install("ffmpeg", "git", "build-essential")
    .pip_install(
        "vieneu",
        "faster-whisper",
        "fastapi[standard]",
        "pydantic",
        "python-multipart",
    )
    .env({"HF_HOME": "/cache/hf"})
)


@app.cls(
    image=image,
    gpu="T4",
    scaledown_window=90,
    min_containers=0,
    volumes={"/cache/hf": hf_cache},
)
@modal.concurrent(max_inputs=4)
class VieNeuService:
    @modal.enter()
    def load(self):
        from faster_whisper import WhisperModel
        from vieneu import Vieneu

        self.tts = Vieneu()
        self.tts_lock = threading.Lock()
        self.preset_voices = self.tts.list_preset_voices()
        self.preset_voice_ids = {vid for _, vid in self.preset_voices}
        self.voice_cache = {}

        self.stt_model_id = os.environ.get("WHISPER_MODEL", "large-v3")
        self.stt = WhisperModel(self.stt_model_id, device="cuda", compute_type="float16")
        self.stt_lock = threading.Lock()

        hf_cache.commit()

    def _get_voice(self, voice_id: str):
        if voice_id not in self.preset_voice_ids:
            return None
        if voice_id not in self.voice_cache:
            self.voice_cache[voice_id] = self.tts.get_preset_voice(voice_id)
        return self.voice_cache[voice_id]

    @modal.asgi_app()
    def web(self):
        from fastapi import FastAPI, File, Form, Header, HTTPException, UploadFile
        from fastapi.responses import Response
        from pydantic import BaseModel

        api = FastAPI(title="VieNeu-TTS + Faster-Whisper STT on Modal")
        expected_key = (os.environ.get("TTS_API_KEY") or "").strip()

        class SpeechRequest(BaseModel):
            model: str = "vieneu-tts"
            voice: str = "default"
            input: str
            response_format: str = "mp3"

        def check_auth(authorization: str | None):
            if not expected_key:
                return
            token = (authorization or "").removeprefix("Bearer ").strip()
            if token != expected_key:
                raise HTTPException(status_code=401, detail="Unauthorized")

        @api.get("/health")
        def health():
            return {
                "ok": True,
                "model": "vieneu-tts",
                "tts": "vieneu-tts",
                "stt": f"faster-whisper/{self.stt_model_id}",
                "voices": len(self.preset_voices),
            }

        @api.get("/v1/audio/voices")
        def list_voices():
            return {
                "voices": [
                    {
                        "id": vid,
                        "description": desc,
                        "model": f"selfhosted-tts/vieneu-tts/{vid}",
                    }
                    for desc, vid in self.preset_voices
                ]
            }

        @api.post("/v1/audio/speech")
        def speech(req: SpeechRequest, authorization: str | None = Header(default=None)):
            check_auth(authorization)
            text = (req.input or "").strip()
            if not text:
                raise HTTPException(status_code=400, detail="Missing input")
            fmt = (req.response_format or "mp3").lower()
            voice_data = self._get_voice((req.voice or "").strip())

            with tempfile.TemporaryDirectory() as tmpdir:
                wav_path = os.path.join(tmpdir, "out.wav")
                with self.tts_lock:
                    audio = (
                        self.tts.infer(text=text, voice=voice_data)
                        if voice_data is not None
                        else self.tts.infer(text=text)
                    )
                    self.tts.save(audio, wav_path)

                if fmt == "wav":
                    with open(wav_path, "rb") as f:
                        return Response(content=f.read(), media_type="audio/wav")

                mp3_path = os.path.join(tmpdir, "out.mp3")
                subprocess.run(
                    ["ffmpeg", "-y", "-i", wav_path, "-codec:a", "libmp3lame", "-b:a", "128k", mp3_path],
                    check=True,
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                )
                with open(mp3_path, "rb") as f:
                    return Response(content=f.read(), media_type="audio/mpeg")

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
                with self.stt_lock:
                    segments, info = self.stt.transcribe(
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
                "model": f"faster-whisper/{self.stt_model_id}",
            }

        return api
