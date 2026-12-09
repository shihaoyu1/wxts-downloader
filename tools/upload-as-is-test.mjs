// 验证：原样保存的压缩包（加密 zip / 7z）在列表里的表现 + 加密 zip 能否直接预览
// 用法：node upload-as-is-test.mjs <访问令牌>
import { spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { ck, exitIfFailed } from "./assert.mjs";

const CHROME = process.env.CHROME_PATH || "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe";
const PORT = Number(process.env.CDP_PORT || 9339);
const BASE = process.env.PV_BASE || "http://127.0.0.1:8000";
const TOKEN = process.argv[2] || "";
const OUT = path.join(os.tmpdir(), "uptest-shots");
fs.mkdirSync(OUT, { recursive: true });

const profile = fs.mkdtempSync(path.join(os.tmpdir(), "uptest-"));
const sleep = (ms) => new Promise(r => setTimeout(r, ms));
const chrome = spawn(CHROME, [
  "--headless=new", "--remote-debugging-port=" + PORT, "--user-data-dir=" + profile,
  "--disable-gpu", "--no-first-run", "--no-default-browser-check",
  "--ignore-certificate-errors", "--window-size=1100,860", "about:blank",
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
const shot = async (name) => {
  const r = await send("Page.captureScreenshot", { format: "png" });
  const p = path.join(OUT, name + ".png");
  fs.writeFileSync(p, Buffer.from(r.data, "base64"));
  return p;
};

await send("Page.enable"); await send("Runtime.enable");
await send("Emulation.setDeviceMetricsOverride", { width: 1100, height: 860, deviceScaleFactor: 1, mobile: false });
await send("Network.setCookie", { name: "nb_access", value: TOKEN, url: BASE + "/" });
await send("Page.navigate", { url: BASE + "/" });
await sleep(2600);
await evaluate(`(function(){ var e=document.querySelector('.entry-download'); if(e) e.click(); return 1; })()`);
await sleep(1800);

console.log("列表里的相关行:", await evaluate(`(function(){
  var rows = document.querySelectorAll('#zipList > *'); var out = [];
  for (var i=0;i<rows.length;i++){
    var n = rows[i].querySelector && rows[i].querySelector('.zip-name');
    if (!n) continue;
    var name = n.textContent.trim();
    if (name.indexOf('我的加密包') < 0 && name.indexOf('测试包') < 0) continue;
    out.push(name + ' → 预览按钮:' + (rows[i].querySelector('.btn-preview') ? '有' : '无'));
  }
  return out.join(' | ');
})()`));
console.log("截图1:", await shot("1-list"));

// 打开加密 zip 的预览
console.log("点 预览:", await evaluate(`(function(){
  var rows = document.querySelectorAll('#zipList > *');
  for (var i=0;i<rows.length;i++){
    var n = rows[i].querySelector && rows[i].querySelector('.zip-name');
    if (n && n.textContent.trim() === '我的加密包.zip') {
      var b = rows[i].querySelector('.btn-preview');
      if (!b) return '没有预览按钮';
      b.click(); return 'ok';
    }
  }
  return 'not found';
})()`));
await sleep(1800);
console.log("锁面板:", await evaluate(`(function(){ var t=document.querySelector('.pv-lock-title'); return t ? t.textContent : '没有锁面板'; })()`));
console.log("截图2:", await shot("2-locked"));

await evaluate(`(function(){
  var i = document.querySelector('.pv-lock-input'); if(i) i.value='1234';
  var b = document.querySelector('.pv-lock-btn'); if(b) b.click(); return 1;
})()`);
await sleep(2200);
console.log("解锁后条目:", await evaluate(`(function(){
  var n = document.querySelectorAll('.pv-name'); var a=[];
  for (var i=0;i<n.length;i++) a.push(n[i].textContent);
  return a.join(' / ');
})()`));
console.log("默认预览内容:", await evaluate(`(function(){
  var pre = document.querySelector('.pv-stage pre');
  return pre ? pre.textContent.slice(0, 40) : '（还没渲染）';
})()`));
console.log("截图3:", await shot("3-unlocked"));

ws.close();
try { chrome.kill(); } catch {}
console.log("截图目录:", OUT);

exitIfFailed("upload-as-is-test");
