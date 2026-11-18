export async function streamReply(chat, userMessage, onDelta, signal, imageData) {
  const saved = chat.memory;
  const covered = typeof saved?.summary === "string" && saved.summary.trim()
    && Number.isInteger(saved.covered) && saved.covered > 0
    && saved.covered % 2 === 0 && saved.covered <= chat.messages.length ? saved.covered : 0;
  const messages = [...chat.messages.slice(covered), userMessage].map(({ role, text, images }) => {
    if (role !== "assistant") return { role, text };
    const gallery = images?.map(image => image.title).filter(Boolean).join(", ");
    return { role, text: (visibleAssistantText(text) || text) + (gallery ? `\n[Ảnh catalog đã hiển thị: ${gallery}]` : "") };
  });
  const imageReference = imageData ? undefined : previousImage(chat.messages, covered);
  const response = await fetch("/api/chat", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ context: chat.context, summary: covered ? saved.summary : null, messages, imageData, imageReference }),
    signal: AbortSignal.any([signal, AbortSignal.timeout(180000)])
  });
  if (!response.ok || !response.body) {
    throw new Error(response.status === 400 ? "Lịch sử hoặc ngữ cảnh gửi lên không hợp lệ."
      : `Không thể kết nối API chat (HTTP ${response.status}). Kiểm tra ứng dụng .NET.`);
  }

  let buffer = "";
  let completion;
  for await (const chunk of response.body.pipeThrough(new TextDecoderStream())) {
    const lines = (buffer + chunk).split("\n");
    buffer = lines.pop();
    for (const line of lines) {
      if (!line) continue;
      const event = JSON.parse(line);
      if (event.error) throw new Error(event.error);
      if (event.delta) onDelta(event.delta);
      if (event.done) completion = event;
    }
  }
  if (!completion) throw new Error("Phản hồi bị gián đoạn. Bạn có thể gửi lại tin nhắn.");
  const memory = completion.summarizedMessages > 0
    ? { summary: completion.summary, covered: covered + completion.summarizedMessages }
    : (covered ? saved : null);
  return { memory, images: completion.images ?? [] };
}

function previousImage(messages, covered) {
  for (let i = messages.length - 1; i >= 0; i--) {
    const message = messages[i];
    if (message.thumbnail) return { thumbnail: message.thumbnail, messageIndex: i - covered };
    // When a pasted photo produced a gallery, retain the user's original for follow-up comparisons.
    if (message.images?.length && !messages[i - 1]?.thumbnail) {
      if (message.images.length === 1) return { catalogUrl: message.images[0].url, messageIndex: i - covered };
      return undefined;
    }
  }
}
export function visibleAssistantText(text) {
  return text.replace(/^(?:\s*Tool called successfully with no output\.\s*)+/i, "");
}

