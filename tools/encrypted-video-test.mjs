// 加密包里的视频能不能真的播起来：输密码 → 点视频 → 看 <video> 是否在走
// 用法：node encrypted-video-test.mjs <访问令牌> <压缩包名> <密码> [条目关键字]
import { spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { ck, exitIfFailed } from "./assert.mjs";

const CHROME = process.env.CHROME_PATH || "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe";
const PORT = Number(process.env.CDP_PORT || 9345);
const BASE = process.env.PV_BASE || "http://127.0.0.1:8000";
const [TOKEN, ZIP, PWD, NEEDLE] = process.argv.slice(2);
const OUT = path.join(os.tmpdir(), "enc-video-shot");
fs.mkdirSync(OUT, { recursive: true });

const profile = fs.mkdtempSync(path.join(os.tmpdir(), "encvid-"));
const sleep = (ms) => new Promise(r => setTimeout(r, ms));
const chrome = spawn(CHROME, [
  "--headless=new", "--remote-debugging-port=" + PORT, "--user-data-dir=" + profile,
  "--disable-gpu", "--no-first-run", "--no-default-browser-check",
  "--ignore-certificate-errors", "--autoplay-policy=no-user-gesture-required",
  "--window-size=1100,900", "about:blank",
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
  setTimeout(() => { if (waiters.has(mid)) { waiters.delete(mid); rej(new Error("timeout " + method)); } }, 120000);
});
const evaluate = async (expr, awaitPromise = true) => {
  const r = await send("Runtime.evaluate", { expression: expr, awaitPromise, returnByValue: true });
  if (r.exceptionDetails) throw new Error("JS: " + (r.exceptionDetails.exception?.description || r.exceptionDetails.text));
  return r.result.value;
};

await send("Page.enable"); await send("Runtime.enable");
await send("Emulation.setDeviceMetricsOverride", { width: 1100, height: 900, deviceScaleFactor: 1, mobile: false });
await send("Network.setCookie", { name: "nb_access", value: TOKEN, url: BASE + "/" });
await send("Page.navigate", { url: BASE + "/" });
await sleep(2600);
await evaluate(`(function(){ var e=document.querySelector('.entry-download'); if(e) e.click(); return 1; })()`);
await sleep(1500);

console.log("打开预览:", await evaluate(`(function(){
  var rows = document.querySelectorAll('#zipList > *');
  for (var i=0;i<rows.length;i++){
    var n = rows[i].querySelector && rows[i].querySelector('.zip-name');
    if (n && n.textContent.trim() === ${JSON.stringify(ZIP)}) {
      var b = rows[i].querySelector('.btn-preview'); if (b) { b.click(); return 'ok'; }
    }
  }
  return 'not found';
})()`));
await sleep(1500);

console.log("锁面板:", await evaluate(`(function(){ var t=document.querySelector('.pv-lock-title'); return t?t.textContent:'（没有锁，直接列表）'; })()`));
await evaluate(`(function(){
  var i = document.querySelector('.pv-lock-input'); if (i) i.value = ${JSON.stringify(PWD)};
  var b = document.querySelector('.pv-lock-btn'); if (b) b.click();
  return 1;
})()`);
await sleep(2000);

console.log("点视频:", await evaluate(`(function(){
  var btns = document.querySelectorAll('.pv-item');
  for (var i=0;i<btns.length;i++){
    var nm = btns[i].querySelector('.pv-name');
    if (nm && nm.textContent.indexOf(${JSON.stringify(NEEDLE || "")}) >= 0) { btns[i].click(); return nm.textContent; }
  }
  return 'not found';
})()`));

let state = null;
for (let i = 0; i < 90; i++) {
  await sleep(1000);
  state = await evaluate(`(function(){
    var v = document.querySelector('.pv-stage video');
    var note = document.querySelector('.pv-note');
    return {
      hasVideo: !!v,
      srcHead: v ? String(v.currentSrc || v.src || '').slice(0, 40) : '',
      cur: v ? Math.round((v.currentTime || 0) * 100) / 100 : null,
      dur: v ? (isFinite(v.duration) ? Math.round(v.duration * 10) / 10 : String(v.duration)) : null,
      ready: v ? v.readyState : null,
      paused: v ? v.paused : null,
      note: note ? note.textContent.slice(0, 60) : ''
    };
  })()`);
  if (state.hasVideo && state.cur !== null && state.cur > 1) break;
}
console.log("播放状态:", JSON.stringify(state));
await sleep(2500);
const later = await evaluate(`(function(){
  var v = document.querySelector('.pv-stage video');
  return v ? { cur: Math.round((v.currentTime||0)*100)/100, ready: v.readyState, err: v.error ? v.error.code : 0 } : null;
})()`);
console.log("2.5 秒后:", JSON.stringify(later));

const r = await send("Page.captureScreenshot", { format: "png" });
const p = path.join(OUT, "encrypted-video.png");
fs.writeFileSync(p, Buffer.from(r.data, "base64"));
console.log("截图:", p);

ws.close();
try { chrome.kill(); } catch {}

exitIfFailed("encrypted-video-test");
