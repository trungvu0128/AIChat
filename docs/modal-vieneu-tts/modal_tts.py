import json
import os
import re
import subprocess
import tempfile
import threading
import modal

app = modal.App("vieneu-tts")

hf_cache = modal.Volume.from_name("vieneu-hf-cache", create_if_missing=True)
CLONE_DIR = "/cache/hf/cloned_voices"

image = (
    modal.Image.from_registry("nvidia/cuda:12.4.1-cudnn-runtime-ubuntu22.04", add_python="3.11")
    .apt_install("ffmpeg", "git", "build-essential", "espeak-ng")
    .pip_install(
        "vieneu",
        "kokoro>=0.9.4",
        "soundfile",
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
    scaledown_window=30,
    min_containers=0,
    volumes={"/cache/hf": hf_cache},
)
@modal.concurrent(max_inputs=4)
class VieNeuService:
    @modal.enter()
    def load(self):
        from faster_whisper import WhisperModel
        from vieneu import Vieneu

        os.makedirs(CLONE_DIR, exist_ok=True)
        self.tts = Vieneu()
        self.tts_lock = threading.Lock()
        self.preset_voices = self.tts.list_preset_voices()
        self.preset_voice_ids = {vid for _, vid in self.preset_voices}
        self.voice_cache = {}
        self.cloned_voices = self._load_cloned_voices()

        self.stt_model_id = os.environ.get("WHISPER_MODEL", "large-v3")
        self.stt = WhisperModel(self.stt_model_id, device="cuda", compute_type="float16")
        self.stt_lock = threading.Lock()

        from kokoro import KPipeline
        self.kokoro_en = KPipeline(lang_code="a")
        self.kokoro_lock = threading.Lock()
        self.kokoro_voices = [
            ("af_heart", "Kokoro Heart — Nữ (Tiếng Anh Mỹ)"),
            ("af_bella", "Kokoro Bella — Nữ (Tiếng Anh Mỹ)"),
            ("af_sarah", "Kokoro Sarah — Nữ (Tiếng Anh Mỹ)"),
            ("am_adam", "Kokoro Adam — Nam (Tiếng Anh Mỹ)"),
            ("am_michael", "Kokoro Michael — Nam (Tiếng Anh Mỹ)"),
            ("bf_emma", "Kokoro Emma — Nữ (Tiếng Anh Anh)"),
            ("bm_george", "Kokoro George — Nam (Tiếng Anh Anh)"),
        ]

        hf_cache.commit()

    def _load_cloned_voices(self):
        cloned = {}
        if not os.path.isdir(CLONE_DIR):
            return cloned
        for entry in os.listdir(CLONE_DIR):
            if not entry.endswith(".json"):
                continue
            try:
                with open(os.path.join(CLONE_DIR, entry), "r", encoding="utf-8") as f:
                    meta = json.load(f)
                vid = meta.get("id")
                wav_path = meta.get("wav_path")
                if vid and wav_path and os.path.isfile(wav_path):
                    cloned[vid] = meta
            except Exception:
                pass
        return cloned

    def _get_preset_voice(self, voice_id: str):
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
                "tts": "vieneu-tts + kokoro-82m",
                "stt": f"faster-whisper/{self.stt_model_id}",
                "voices": len(self.preset_voices) + len(self.cloned_voices) + len(self.kokoro_voices),
            }

        @api.get("/v1/audio/voices")
        def list_voices():
            cloned_list = [
                {
                    "id": vid,
                    "description": f"Clone — {vid}",
                    "model": f"selfhosted-tts/vieneu-tts/{vid}",
                    "cloned": True,
                }
                for vid in sorted(self.cloned_voices.keys())
            ]
            preset_list = [
                {
                    "id": vid,
                    "description": desc,
                    "model": f"selfhosted-tts/vieneu-tts/{vid}",
                }
                for desc, vid in self.preset_voices
            ]
            kokoro_list = [
                {
                    "id": vid,
                    "description": desc,
                    "model": f"selfhosted-tts/kokoro/{vid}",
                }
                for vid, desc in self.kokoro_voices
            ]
            return {"voices": cloned_list + preset_list + kokoro_list}

        @api.post("/v1/audio/voices/clone")
        async def clone_voice(
            name: str = Form(...),
            file: UploadFile = File(...),
            ref_text: str = Form(default=""),
            authorization: str | None = Header(default=None),
        ):
            check_auth(authorization)
            clean_name = re.sub(r"[^a-zA-Z0-9_\-\u00C0-\u1EF9 ]+", "", (name or "").strip())[:48].strip()
            if not clean_name:
                raise HTTPException(status_code=400, detail="Invalid voice name")
            data = await file.read()
            if not data or len(data) > 15 * 1024 * 1024:
                raise HTTPException(status_code=400, detail="Invalid audio file (max 15MB)")

            slug = re.sub(r"\s+", "_", clean_name)
            wav_path = os.path.join(CLONE_DIR, f"{slug}.wav")
            meta_path = os.path.join(CLONE_DIR, f"{slug}.json")
            suffix = os.path.splitext(file.filename or "ref.wav")[1] or ".wav"

            with tempfile.NamedTemporaryFile(suffix=suffix) as raw_tmp:
                raw_tmp.write(data)
                raw_tmp.flush()
                subprocess.run(
                    ["ffmpeg", "-y", "-i", raw_tmp.name, "-ac", "1", "-ar", "24000", "-t", "15", wav_path],
                    check=True,
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.DEVNULL,
                )

            ref_txt = (ref_text or "").strip()
            if not ref_txt:
                with self.stt_lock:
                    segments, _ = self.stt.transcribe(wav_path, language="vi", beam_size=5, vad_filter=True)
                    ref_txt = " ".join(seg.text.strip() for seg in segments if seg.text).strip()

            with self.tts_lock:
                if hasattr(self.tts, "encode_reference"):
                    self.voice_cache[f"clone:{clean_name}"] = self.tts.encode_reference(wav_path)

            meta = {"id": clean_name, "wav_path": wav_path, "ref_text": ref_txt}
            with open(meta_path, "w", encoding="utf-8") as f:
                json.dump(meta, f, ensure_ascii=False)
            self.cloned_voices[clean_name] = meta
            hf_cache.commit()

            return {
                "ok": True,
                "id": clean_name,
                "ref_text": ref_txt,
                "model": f"selfhosted-tts/vieneu-tts/{clean_name}",
            }

        @api.post("/v1/audio/speech")
        def speech(req: SpeechRequest, authorization: str | None = Header(default=None)):
            check_auth(authorization)
            text = (req.input or "").strip()
            if not text:
                raise HTTPException(status_code=400, detail="Missing input")
            fmt = (req.response_format or "mp3").lower()
            model_name = (req.model or "").strip().lower()
            voice_id = (req.voice or "").strip()
            is_kokoro = "kokoro" in model_name or voice_id in {vid for vid, _ in self.kokoro_voices}

            with tempfile.TemporaryDirectory() as tmpdir:
                wav_path = os.path.join(tmpdir, "out.wav")
                if is_kokoro:
                    import numpy as np
                    import soundfile as sf

                    k_voice = voice_id if voice_id and voice_id != "default" else "af_heart"
                    chunks = []
                    with self.kokoro_lock:
                        for _, _, audio_chunk in self.kokoro_en(text, voice=k_voice):
                            if audio_chunk is not None and len(audio_chunk) > 0:
                                chunks.append(audio_chunk)
                    if not chunks:
                        raise HTTPException(status_code=500, detail="Kokoro returned empty audio")
                    combined = np.concatenate(chunks)
                    sf.write(wav_path, combined, 24000)
                else:
                    cloned_meta = self.cloned_voices.get(voice_id)
                    voice_data = self._get_preset_voice(voice_id) if cloned_meta is None else None
                    with self.tts_lock:
                        if cloned_meta is not None:
                            cache_key = f"clone:{voice_id}"
                            ref_codes = self.voice_cache.get(cache_key)
                            if ref_codes is not None:
                                audio = self.tts.infer(text=text, voice=ref_codes)
                            else:
                                try:
                                    audio = self.tts.infer(
                                        text=text,
                                        ref_audio=cloned_meta["wav_path"],
                                        ref_text=cloned_meta.get("ref_text") or None,
                                    )
                                except TypeError:
                                    audio = self.tts.infer(text=text, ref_audio=cloned_meta["wav_path"])
                        elif voice_data is not None:
                            audio = self.tts.infer(text=text, voice=voice_data)
                        else:
                            audio = self.tts.infer(text=text)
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
