import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import http from "node:http";
import { once } from "node:events";
import { spawn, execFileSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import { setTimeout as delay } from "node:timers/promises";
import { streamReply } from "../AIChat.Web/src/chat-api.js";

const root = fileURLToPath(new URL("../", import.meta.url));
const mock = http.createServer();
const calls = [];
let url, app, logs = "";
const user = text => ({ role: "user", text });
const assistant = text => ({ role: "assistant", text });
const tower = "Tower photograph";
const jpeg = "data:image/jpeg;base64,/9j/2Q==";
async function listen(server) {
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  return server.address().port;
}
function stream(res, delta, finish = "stop") {
  res.writeHead(200, { "Content-Type": "text/event-stream" });
  for (const [d, reason] of [[{ role: "assistant", ...delta }, null], [{}, finish]]) {
    const body = { id: "test", object: "chat.completion.chunk", created: 1, model: "mock",
      choices: [{ index: 0, delta: d, finish_reason: reason }] };
    res.write("data: " + JSON.stringify(body) + "\n\n");
  }
  res.end("data: [DONE]\n\n");
}
function invoke(res, payload, operation, args) {
  const name = payload.tools.map(tool => tool.function.name).find(name => name.endsWith(operation));
  if (!name) throw new Error("Missing tool " + operation);
  stream(res, { tool_calls: [{ index: 0, id: "call1", type: "function",
    function: { name, arguments: JSON.stringify(args) } }] }, "tool_calls");
}
before(async () => {
  execFileSync("dotnet", ["build", "AIChat/AIChat.csproj", "--no-restore", "-o", "AIChat/bin/ChatReview"], { cwd: root });
  const port = await listen(mock);
  mock.on("request", async (req, res) => {
    let body = "";
    for await (const chunk of req) body += chunk;
    const payload = JSON.parse(body);
    calls.push(payload);
    if (!payload.stream) {
      res.writeHead(200, { "Content-Type": "application/json" });
      return res.end(JSON.stringify({ id: "summary", object: "chat.completion", created: 1, model: "mock",
        choices: [{ index: 0, finish_reason: "stop", message: { role: "assistant", content: "Notes from earlier turns." } }] }));
    }
    const last = payload.messages.at(-1);
    const question = payload.messages.findLast(m => m.role === "user")?.content;
    if (question === "gateway auth failure") {
      res.writeHead(401, { "Content-Type": "application/json" });
      return res.end(JSON.stringify({ error: { message: "secret from upstream response" } }));
    }
    if (question === "gateway disconnected") return req.socket.destroy();
    if (Array.isArray(question) && JSON.stringify(question).includes("reject these pixels") && question.some(part => part.type === "image_url")) {
      res.writeHead(415, { "Content-Type": "application/json" });
      return res.end(JSON.stringify({ error: { message: "Unsupported image" } }));
    }
    if (last.role === "tool") {
      if (question === "timeout after lookup") return;
      return stream(res, { content: "Đã nhận kết quả công cụ." });
    }
    if (question === "inspect it again") return invoke(res, payload, "ViewPreviousImage", {});
    if (question === "is that image in the catalog?") return invoke(res, payload, "FindRelatedImages", {});
    if (question === "what else is there?" || question === "timeout after lookup")
      return invoke(res, payload, "ReadCatalog", { excludeTitles: ["Coastal walk", "Forest hike"], showImages: true });
    stream(res, { content: "Một câu trả lời bình thường." });
  });
  const probe = http.createServer();
  const appPort = await listen(probe);
  await new Promise(resolve => probe.close(resolve));
  url = "http://127.0.0.1:" + appPort;
  app = spawn("dotnet", ["AIChat/bin/ChatReview/AIChat.dll"], { cwd: root, windowsHide: true, env: {
    ...process.env, Kestrel__Endpoints__Test__Url: url, AICHAT_ENDPOINT: "http://127.0.0.1:" + port + "/v1",
    AICHAT_MODEL: "mock", AICHAT_API_KEY: "test", AICHAT_CATALOG_PATH: root + "AIChat/catalog.example.json",
    ARK_API_KEY: "", AICHAT_VISION_ENABLED: "true", AICHAT_NETWORK_TIMEOUT_SECONDS: "2"
  } });
  app.stdout.on("data", chunk => { logs += chunk; });
  app.stderr.on("data", chunk => { logs += chunk; });
  for (let i = 0; i < 100; i++) {
    if (app.exitCode !== null) throw Error(logs);
    try { if ((await fetch(url)).status === 404) return; } catch { }
    await delay(100);
  }
  throw Error(logs);
});
after(async () => {
  if (app && app.exitCode === null) { const exited = once(app, "exit"); app.kill(); await exited; }
  mock.closeAllConnections();
  mock.close();
});
async function chat(messages, extra = {}) {
  const res = await fetch(url + "/api/chat", { method: "POST", headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ messages, ...extra }) });
  assert.equal(res.status, 200);
  return (await res.text()).trim().split("\n").map(line => JSON.parse(line));
}
test("exact title works in a fresh chat without model or image", async () => {
  const count = calls.length;
  const reply = await chat([user("Forest hike")]);
  assert.match(reply[0].delta, /woodland/);
  assert.deepEqual(reply.at(-1).images, []);
  assert.equal(calls.length, count);
});
test("gateway HTTP errors and connection failures are distinguishable without exposing the upstream body", async () => {
  const auth = await chat([user("gateway auth failure")]);
  assert.match(auth.at(-1).error, /HTTP 401/);
  assert.doesNotMatch(auth.at(-1).error, /secret from upstream/);
  const disconnected = await chat([user("gateway disconnected")]);
  assert.match(disconnected.at(-1).error, /gateway 127\.0\.0\.1:/i);
  assert.match(logs, /HTTP=401/);
  assert.doesNotMatch(logs, /secret from upstream/);
});
test("the SK tool computes a set difference without an embedding key", async () => {
  const reply = await chat([user("Coastal walk and Forest hike"), assistant("Two entries."), user("what else is there?")]);
  const tool = calls.at(-1).messages.find(m => m.role === "tool");
  assert.match(tool.content, /Tower photograph/);
  assert.doesNotMatch(tool.content, /Forest hike/);
  assert.deepEqual(reply.at(-1).images.map(i => i.title), [tower]);
});
test("past pixels are loaded on demand on the original turn", async () => {
  const start = calls.length;
  await chat([user("my picture"), assistant("OK"), user("inspect it again")], { imageReference: { thumbnail: jpeg, messageIndex: 0 } });
  assert.equal(calls.length - start, 2);
  assert.ok(!JSON.stringify(calls[start].messages).includes(jpeg));
  const history = calls.at(-1).messages;
  assert.ok(JSON.stringify(history.find(m => JSON.stringify(m.content).includes("my picture"))).includes(jpeg));
  assert.equal(history.findLast(m => m.role === "user").content, "inspect it again");
});
test("new pixels are immediately visible without a search", async () => {
  const start = calls.length;
  const reply = await chat([user("describe")], { imageData: jpeg });
  assert.equal(calls.length - start, 1);
  assert.ok(JSON.stringify(calls[start].messages.at(-1)).includes(jpeg));
  assert.deepEqual(reply.at(-1).images, []);
});
test("a gateway that rejects pixels is retried with explicit metadata once", async () => {
  const start = calls.length;
  const reply = await chat([user("reject these pixels")], { imageData: jpeg });
  assert.ok(reply.at(-1).done);
  assert.equal(calls.length - start, 2);
  assert.ok(!JSON.stringify(calls.at(-1).messages).includes(jpeg));
  assert.match(JSON.stringify(calls.at(-1).messages), /rejected the pixels/);
});
test("a long history rolls into a summary without attaching older pixels to the new question", async () => {
  const messages = [user("old ".repeat(1800)), assistant("reply ".repeat(900)), user("hello again")];
  const reply = await chat(messages, { imageReference: { thumbnail: jpeg, messageIndex: 0 } });
  assert.equal(reply.at(-1).summarizedMessages, 2);
  assert.equal(reply.at(-1).summary, "Notes from earlier turns.");
  const history = calls.at(-1).messages;
  assert.equal(history.at(-1).content, "hello again");
  assert.ok(!JSON.stringify(history).includes(jpeg));
});
test("missing embedder gives the tool an explicit error", async () => {
  await chat([user("my photo"), assistant("OK"), user("is that image in the catalog?")],
    { imageReference: { thumbnail: jpeg, messageIndex: 0 } });
  assert.match(calls.at(-1).messages.at(-1).content, /BytePlus/);
});
test("parallel chats isolate galleries and preserve a completed lookup across a model timeout", async () => {
  const [slow, ordinary] = await Promise.all([chat([user("timeout after lookup")]), chat([user("hello")])]);
  assert.match(slow.map(e => e.delta).join(""), /Tower photograph/);
  assert.deepEqual(slow.at(-1).images.map(i => i.title), [tower]);
  assert.deepEqual(ordinary.at(-1).images, []);
  const simple = calls.findLast(call => call.messages.at(-1).content === "hello");
  assert.ok(!simple.tools.some(tool => tool.function.name.endsWith("FindRelatedImages")));
});
test("React keeps summary offsets and the pasted image after displaying related results", async () => {
  let body;
  const original = globalThis.fetch;
  globalThis.fetch = async (_url, init) => {
    body = JSON.parse(init.body);
    return new Response('{"delta":"ok"}\n{"done":true}\n');
  };
  try {
    const memory = { covered: 2, summary: "previous notes" };
    const old = { role: "user", text: "my image", thumbnail: jpeg };
    const gallery = { role: "assistant", text: "matches", images: [{ title: tower, url: "https://example.com/image" }] };
    const reply = await streamReply({ memory, messages: [old, gallery] }, user("tell me more"), () => {}, new AbortController().signal);
    assert.deepEqual(body.messages, [user("tell me more")]);
    assert.equal(body.imageReference.thumbnail, jpeg);
    assert.equal(body.imageReference.messageIndex, -2);
    assert.deepEqual(reply.memory, memory);
  } finally { globalThis.fetch = original; }
});
