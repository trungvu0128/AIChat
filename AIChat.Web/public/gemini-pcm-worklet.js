class GeminiPcmProcessor extends AudioWorkletProcessor {
  constructor() {
    super();
    this.targetRate = 16000;
    this.chunkSamples = 1024; // 64ms @ 16kHz
    this.ratio = sampleRate / this.targetRate;
    this.readIndex = 0;
    this.buffer = new Int16Array(this.chunkSamples);
    this.writeIndex = 0;
    this.rmsSum = 0;
    this.rmsCount = 0;
  }

  process(inputs) {
    const input = inputs[0]?.[0];
    if (!input || input.length === 0) return true;

    const len = input.length;
    while (this.readIndex < len) {
      const idx = Math.floor(this.readIndex);
      const frac = this.readIndex - idx;
      const s0 = input[idx] || 0;
      const s1 = idx + 1 < len ? input[idx + 1] : s0;
      const sample = Math.max(-1, Math.min(1, s0 + (s1 - s0) * frac));

      this.buffer[this.writeIndex++] = sample < 0
        ? Math.round(sample * 0x8000)
        : Math.round(sample * 0x7fff);
      this.rmsSum += sample * sample;
      this.rmsCount += 1;

      if (this.writeIndex >= this.chunkSamples) {
        const out = this.buffer.slice();
        const rms = this.rmsCount > 0 ? Math.sqrt(this.rmsSum / this.rmsCount) : 0;
        this.port.postMessage({ pcm: out.buffer, rms }, [out.buffer]);
        this.writeIndex = 0;
        this.rmsSum = 0;
        this.rmsCount = 0;
      }

      this.readIndex += this.ratio;
    }

    this.readIndex -= len;
    return true;
  }
}

registerProcessor("gemini-pcm-processor", GeminiPcmProcessor);
