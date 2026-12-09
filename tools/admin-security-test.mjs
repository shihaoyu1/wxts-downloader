// 管理端「安全与访问控制」页面回归：登录后卡片是否出现、数据是否渲染
// 用法：node admin-security-test.mjs <管理员口令>
import { spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { ck, exitIfFailed } from "./assert.mjs";

const CHROME = process.env.CHROME_PATH || "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe";
const PORT = Number(process.env.CDP_PORT || 9343);
const BASE = process.env.PV_BASE || "http://127.0.0.1:8000";
const PWD = process.argv[2] || "";
const OUT = path.join(os.tmpdir(), "admin-sec-shot");
fs.mkdirSync(OUT, { recursive: true });

const profile = fs.mkdtempSync(path.join(os.tmpdir(), "adsec-"));
const sleep = (ms) => new Promise(r => setTimeout(r, ms));
const chrome = spawn(CHROME, [
  "--headless=new", "--remote-debugging-port=" + PORT, "--user-data-dir=" + profile,
  "--disable-gpu", "--no-first-run", "--no-default-browser-check",
  "--ignore-certificate-errors", "--window-size=1100,1400", "about:blank",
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

await send("Page.enable"); await send("Runtime.enable");
await send("Emulation.setDeviceMetricsOverride", { width: 1100, height: 1400, deviceScaleFactor: 1, mobile: false });
await send("Page.navigate", { url: BASE + "/admin" });
await sleep(2000);

console.log("填口令登录:", await evaluate(`(function(){
  var p = document.getElementById('pwd');
  if (!p) return 'no pwd';
  p.value = ${JSON.stringify(PWD)};
  document.getElementById('loginBtn').click();
  return 'ok';
})()`));
await sleep(3000);

console.log("安全卡片可见:", await evaluate(`(function(){
  var c = document.getElementById('secCard');
  return c && !c.hidden ? '是' : '否';
})()`));
console.log("当前 IP:", await evaluate(`(function(){ var e=document.getElementById('secIp'); return e?e.textContent:'?'; })()`));
console.log("统计:", await evaluate(`(function(){ var e=document.getElementById('secStats'); return e?e.textContent:'?'; })()`));
console.log("日志行数:", await evaluate(`(function(){ var t=document.querySelectorAll('#secLogs tbody tr'); return t.length; })()`));
console.log("日志首行:", await evaluate(`(function(){
  var t = document.querySelector('#secLogs tbody tr');
  if (!t) return '（空）';
  var c = t.querySelectorAll('td'); var a=[]; for (var i=0;i<c.length;i++) a.push(c[i].textContent);
  return a.join(' | ');
})()`));
console.log("维护开关状态:", await evaluate(`document.getElementById('secMaint').checked`));
console.log("白名单框内容:", await evaluate(`document.getElementById('secWl').value.split('\\n').join(', ')`));

// 截一张安全卡片
const box = await evaluate(`(function(){
  var el = document.getElementById('secCard');
  el.scrollIntoView({block:'start'});
  var r = el.getBoundingClientRect();
  return { x: Math.max(0, r.x + window.scrollX - 10), y: Math.max(0, r.y + window.scrollY - 10),
           width: Math.min(1100, r.width + 20), height: Math.min(1400, r.height + 20) };
})()`);
await sleep(400);
const cap = await send("Page.captureScreenshot", { format: "png", clip: { x: box.x, y: box.y, width: box.width, height: box.height, scale: 1 } });
const p2 = path.join(OUT, "admin-security.png");
fs.writeFileSync(p2, Buffer.from(cap.data, "base64"));
console.log("截图:", p2);

ws.close();
try { chrome.kill(); } catch {}

exitIfFailed("admin-security-test");
