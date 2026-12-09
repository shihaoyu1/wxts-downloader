// 验证首页「更新日志」是个固定高度、能滚动的框
// 用法：node changelog-box-test.mjs <访问令牌>
import { spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { ck, exitIfFailed } from "./assert.mjs";

const CHROME = process.env.CHROME_PATH || "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe";
const PORT = Number(process.env.CDP_PORT || 9341);
const BASE = process.env.PV_BASE || "http://127.0.0.1:8000";
const TOKEN = process.argv[2] || "";
const OUT = path.join(os.tmpdir(), "changelog-shot");
fs.mkdirSync(OUT, { recursive: true });

const profile = fs.mkdtempSync(path.join(os.tmpdir(), "clbox-"));
const sleep = (ms) => new Promise(r => setTimeout(r, ms));
const chrome = spawn(CHROME, [
  "--headless=new", "--remote-debugging-port=" + PORT, "--user-data-dir=" + profile,
  "--disable-gpu", "--no-first-run", "--no-default-browser-check",
  "--ignore-certificate-errors", "--window-size=1200,900", "about:blank",
], { stdio: "ignore" });

async function j(url, opts) { const r = await fetch(url, opts); const t = await r.text(); try { return JSON.parse(t); } catch { return { raw: t }; } }
let ver = null;
for (let i = 0; i < 60; i++) { try { ver = await j(`http://127.0.0.1:${PORT}/json/version`); break; } catch { await sleep(250); } }
const tab = await j(`http://127.0.0.1:${PORT}/json/new?about:blank`, { method: "PUT" });
const ws = new WebSocket(tab.webSocketDebuggerUrl);
await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
const waiters = new Map(); let id = 0;
ws.onmessage = (ev) => {
  const m = JSON.parse(ev.data);
  if (m.id && waiters.has(m.id)) { const w = waiters.get(m.id); waiters.delete(m.id); m.error ? w.rej(new Error(JSON.stringify(m.error))) : w.res(m.result); }
};
const send = (method, params = {}) => new Promise((res, rej) => {
  const mid = ++id; waiters.set(mid, { res, rej });
  ws.send(JSON.stringify({ id: mid, method, params }));
  setTimeout(() => { if (waiters.has(mid)) { waiters.delete(mid); rej(new Error("timeout " + method)); } }, 60000);
});
const evaluate = async (expr, awaitPromise = true) => {
  const r = await send("Runtime.evaluate", { expression: expr, awaitPromise, returnByValue: true });
  if (r.exceptionDetails) throw new Error("JS: " + (r.exceptionDetails.exception?.description || r.exceptionDetails.text));
  return r.result.value;
};
const shot = async (name) => {
  const r = await send("Page.captureScreenshot", { format: "png" });
  const p = path.join(OUT, name + ".png");
  fs.writeFileSync(p, Buffer.from(r.data, "base64"));
  return p;
};

await send("Page.enable"); await send("Runtime.enable");
await send("Emulation.setDeviceMetricsOverride", { width: 1200, height: 900, deviceScaleFactor: 1, mobile: false });
await send("Network.setCookie", { name: "nb_access", value: TOKEN, url: BASE + "/" });
await send("Page.navigate", { url: BASE + "/" });
await sleep(3000);

console.log("日志框尺寸:", await evaluate(`(function(){
  var el = document.getElementById('changelogList');
  if (!el) return '没有 #changelogList';
  var r = el.getBoundingClientRect();
  var cs = getComputedStyle(el);
  return '高=' + Math.round(r.height) + 'px 内容高=' + el.scrollHeight + 'px 可滚动=' +
    (el.scrollHeight > el.clientHeight) + ' overflow=' + cs.overflowY + ' 条目=' + el.querySelectorAll('.log-item').length;
})()`));
console.log("提示文字:", await evaluate(`(function(){ var h=document.getElementById('changelogHint'); return h?h.textContent:'（无）'; })()`));
console.log("页面总高:", await evaluate(`document.body.scrollHeight`));

// 滚一下这个框，确认是它自己滚而不是整页滚
const before = await evaluate(`({page: window.scrollY, box: document.getElementById('changelogList').scrollTop})`);
await evaluate(`(function(){
  var el = document.getElementById('changelogList');
  el.scrollTop = 200;
  return el.scrollTop;
})()`);
await sleep(300);
const after = await evaluate(`({page: window.scrollY, box: document.getElementById('changelogList').scrollTop})`);
console.log("滚动前后:", JSON.stringify(before), "→", JSON.stringify(after));
await evaluate(`(function(){ var el=document.getElementById('changelogList'); el.scrollIntoView({block:'center'}); return 1; })()`);
await sleep(500);
const box = await evaluate(`(function(){
  var el = document.getElementById('changelogList').closest('.changelog-panel') || document.getElementById('changelogList');
  var r = el.getBoundingClientRect();
  return { x: Math.max(0, r.x + window.scrollX - 8), y: Math.max(0, r.y + window.scrollY - 8), width: Math.min(1200, r.width + 16), height: Math.min(1400, r.height + 16) };
})()`);
const cap = await send("Page.captureScreenshot", { format: "png", clip: { x: box.x, y: box.y, width: box.width, height: box.height, scale: 1 } });
const p2 = path.join(OUT, "changelog-box2.png");
fs.writeFileSync(p2, Buffer.from(cap.data, "base64"));
console.log("截图:", p2);

ws.close();
try { chrome.kill(); } catch {}

exitIfFailed("changelog-box-test");
