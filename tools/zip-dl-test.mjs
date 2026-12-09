// 真 Chrome 验证「从 zip 预览里单独下载某个文件」：
//   点列表里的 ⬇ → 浏览器真的落一个文件；点顶部「下载选中文件」也一样。
// 用法：node zip-dl-test.mjs <访问令牌> <压缩包名> <条目名关键字> [条目名关键字2]
import { spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { ck, exitIfFailed } from "./assert.mjs";

const CHROME = process.env.CHROME_PATH || "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe";
const PORT = Number(process.env.CDP_PORT || 9335);
const BASE = process.env.PV_BASE || "http://127.0.0.1:8000";
const TOKEN = process.argv[2] || "";
const ZIP = process.argv[3] || "";
const NEEDLE = process.argv[4] || "";
const NEEDLE2 = process.argv[5] || "";

if (!ZIP || !NEEDLE) {
  console.error("用法: node zip-dl-test.mjs <访问令牌> <压缩包名> <条目名关键字> [第二个关键字]");
  process.exit(2);
}

const profile = fs.mkdtempSync(path.join(os.tmpdir(), "zipdl-"));
const dlDir = fs.mkdtempSync(path.join(os.tmpdir(), "zipdl-out-"));
const sleep = (ms) => new Promise(r => setTimeout(r, ms));

const chrome = spawn(CHROME, [
  "--headless=new", "--remote-debugging-port=" + PORT, "--user-data-dir=" + profile,
  "--disable-gpu", "--no-first-run", "--no-default-browser-check",
  "--ignore-certificate-errors", "about:blank",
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

await send("Page.enable"); await send("Runtime.enable"); await send("Network.enable");
try { await send("Browser.setDownloadBehavior", { behavior: "allow", downloadPath: dlDir, eventsEnabled: true }); }
catch { await send("Page.setDownloadBehavior", { behavior: "allow", downloadPath: dlDir }); }

try { await send("Browser.grantPermissions", { origin: BASE, permissions: ["clipboardReadWrite", "clipboardSanitizedWrite"] }); } catch (e) { console.log("授权剪贴板失败:", e.message); }
const netReqs = [];
const dialogs = [];
ws.onmessage = (function (prev) {
  return function (ev) {
    const m = JSON.parse(ev.data);
    if (m.method === "Network.requestWillBeSent") netReqs.push(m.params.request.url);
    if (m.method === "Page.javascriptDialogOpening") {
      dialogs.push({ type: m.params.type, message: m.params.message });
      try { send("Page.handleJavaScriptDialog", { accept: false }); } catch (e) {}
    }
    return prev(ev);
  };
})(ws.onmessage);
await send("Network.setCookie", { name: "nb_access", value: TOKEN, url: BASE + "/" });

console.log("下载目录:", dlDir);
await send("Page.navigate", { url: BASE + "/" });
await sleep(2500);

console.log("打开下载页…");
console.log(await evaluate(`(function(){ var e=document.querySelector('.entry-download'); if(!e) return 'no entry'; e.click(); return 'ok'; })()`));
await sleep(1800);

console.log("点预览:", await evaluate(`(function(){
  var rows = document.querySelectorAll('#zipList > *');
  for (var i=0;i<rows.length;i++){
    var n = rows[i].querySelector && rows[i].querySelector('.zip-name');
    if (n && n.textContent.trim() === ${JSON.stringify(ZIP)}) {
      var b = rows[i].querySelector('.btn-preview'); if(!b) return 'no btn';
      b.click(); return 'ok';
    }
  }
  return 'row not found';
})()`));

// 等列表出来
let items = 0;
for (let i = 0; i < 40; i++) {
  await sleep(500);
  items = await evaluate(`document.querySelectorAll('.pv-item').length`);
  if (items > 0) break;
}
console.log("条目数:", items);

// 顺手截个图看看按钮长什么样
try {
  const shot = await send("Page.captureScreenshot", { format: "png" });
  const p = path.join(os.tmpdir(), "zipdl-shot.png");
  fs.writeFileSync(p, Buffer.from(shot.data, "base64"));
  console.log("截图:", p);
} catch (e) { console.log("截图失败:", e.message); }

async function waitFile(timeoutMs) {
  const t0 = Date.now();
  let last = -1, stable = 0;
  while (Date.now() - t0 < timeoutMs) {
    await sleep(500);
    const files = fs.readdirSync(dlDir).filter(f => !f.endsWith(".crdownload"));
    const part = fs.readdirSync(dlDir).filter(f => f.endsWith(".crdownload"));
    if (files.length === 1 && part.length === 0) {
      const st = fs.statSync(path.join(dlDir, files[0]));
      if (st.size === last) { stable++; if (stable >= 2) return { name: files[0], size: st.size }; }
      else { last = st.size; stable = 0; }
    }
  }
  const files = fs.readdirSync(dlDir);
  return { name: null, size: 0, files };
}

// ---- 场景1：列表里的 ⬇ ----
const clicked = await evaluate(`(function(){
  var wraps = document.querySelectorAll('.pv-item-wrap');
  for (var i=0;i<wraps.length;i++){
    var nm = wraps[i].querySelector('.pv-name');
    if (nm && nm.textContent.indexOf(${JSON.stringify(NEEDLE)}) >= 0) {
      var btn = wraps[i].querySelector('.pv-item-dl');
      if (!btn) return 'no dl btn';
      btn.click(); return 'clicked: ' + nm.textContent;
    }
  }
  return 'not found';
})()`);
console.log("点列表 ⬇:", clicked);

const got1 = await waitFile(180000);
console.log("下载结果1:", JSON.stringify(got1));

const expect = await evaluate(`(async function(){
  var r = await fetch('/api/zip-list?name=' + encodeURIComponent(${JSON.stringify(ZIP)}), {cache:'no-store'});
  var d = await r.json();
  var it = (d.entries||[]).filter(function(e){ return e.name.indexOf(${JSON.stringify(NEEDLE)}) >= 0; })[0];
  return it ? { name: it.name, size: it.size } : null;
})()`);
console.log("站点给的条目大小:", JSON.stringify(expect));
ck(got1.name && expect && got1.size === expect.size, "文件大小与压缩包内一致: " + (got1 ? got1.size : "?") + " vs " + (expect ? expect.size : "?"));

// ---- 场景2：选中一行后点顶部「下载选中文件」 ----
if (NEEDLE2) {
  const before = fs.readdirSync(dlDir).length;
  const clicked2 = await evaluate(`(function(){
    var wraps = document.querySelectorAll('.pv-item-wrap');
    for (var i=0;i<wraps.length;i++){
      var nm = wraps[i].querySelector('.pv-name');
      if (nm && nm.textContent.indexOf(${JSON.stringify(NEEDLE2)}) >= 0) {
        wraps[i].querySelector('.pv-item').click();
        return 'selected: ' + nm.textContent;
      }
    }
    return 'not found';
  })()`);
  console.log("选中:", clicked2);
  await sleep(1200);
  const headBtn = await evaluate(`(function(){
    var b = document.querySelector('.pv-dl-now');
    if (!b) return 'no head btn';
    if (b.hidden) return 'head btn hidden';
    b.click(); return 'clicked';
  })()`);
  console.log("点顶部按钮:", headBtn);
  const got2 = await waitFile(180000);
  console.log("下载结果2:", JSON.stringify(got2), "文件数", fs.readdirSync(dlDir).length, "(之前", before, ")");
}

// ---- 场景3：列表里的 ⛓ 复制多线程直链 ----
// headless 里剪贴板写不进去，这里把 navigator.clipboard.writeText 换成立即成功的桩，
// 验证的是「点按钮 → 生成签名直链 → 调复制 → 弹提示」这条链路。
await evaluate(`(function(){ window.__copied = null; try { Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: function(t){ window.__copied = t; return Promise.resolve(); } } }); } catch(e) {} return 'stub ok'; })()`);
const copied = await evaluate(`(function(){
  var wraps = document.querySelectorAll('.pv-item-wrap');
  for (var i=0;i<wraps.length;i++){
    var nm = wraps[i].querySelector('.pv-name');
    if (nm && nm.textContent.indexOf(${JSON.stringify(NEEDLE)}) >= 0) {
      var btns = wraps[i].querySelectorAll('.pv-item-dl');
      if (btns.length < 2) return 'only ' + btns.length + ' buttons';
      btns[1].click();
      return 'clicked link btn';
    }
  }
  return 'not found';
})()`);
console.log("点 ⛓:", copied);
await sleep(2500);
console.log("提示:", await evaluate(`(function(){ var t=document.querySelectorAll('.toast'); var a=[]; for(var i=0;i<t.length;i++) a.push((t[i].textContent||'').trim()); return a.join(' | '); })()`));
const linkReq = netReqs.filter(function(u){ return u.indexOf('/api/zip-entry-link') !== -1; });
console.log("生成直链请求:", linkReq.length ? linkReq[linkReq.length - 1].slice(-100) : "（没有）");
console.log("剪贴板内容:", String(await evaluate("window.__copied || '(空)'")).slice(0, 120));
console.log("弹窗:", JSON.stringify(dialogs));
ws.close();
try { chrome.kill(); } catch {}
console.log("目录:", dlDir);

exitIfFailed("zip-dl-test");
