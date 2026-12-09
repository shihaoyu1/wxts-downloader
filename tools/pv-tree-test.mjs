// 真 Chrome 验证：目录树 / Office 预览 / HTML 预览 / 加密 zip 输密码
// 用法：node pv-tree-test.mjs <访问令牌> [截图目录]
import { spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { ck, exitIfFailed } from "./assert.mjs";

const CHROME = process.env.CHROME_PATH || "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe";
const PORT = Number(process.env.CDP_PORT || 9337);
const BASE = process.env.PV_BASE || "http://127.0.0.1:8000";
const TOKEN = process.argv[2] || "";
const OUT = process.argv[3] || path.join(os.tmpdir(), "pv-tree-shots");
fs.mkdirSync(OUT, { recursive: true });

const profile = fs.mkdtempSync(path.join(os.tmpdir(), "pvtree-"));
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

await send("Page.enable"); await send("Runtime.enable"); await send("Network.enable");
await send("Emulation.setDeviceMetricsOverride", { width: 1100, height: 860, deviceScaleFactor: 1, mobile: false });
await send("Network.setCookie", { name: "nb_access", value: TOKEN, url: BASE + "/" });
await send("Page.navigate", { url: BASE + "/" });
await sleep(2600);

async function openZip(zipName) {
  await evaluate(`(function(){ var e=document.querySelector('.entry-download'); if(e) e.click(); return 1; })()`);
  await sleep(1500);
  return await evaluate(`(function(){
    var rows = document.querySelectorAll('#zipList > *');
    for (var i=0;i<rows.length;i++){
      var n = rows[i].querySelector && rows[i].querySelector('.zip-name');
      if (n && n.textContent.trim() === ${JSON.stringify(zipName)}) {
        var b = rows[i].querySelector('.btn-preview');
        if (b) { b.click(); return 'ok'; }
      }
    }
    return 'not found';
  })()`);
}

async function clickItemByName(part) {
  return await evaluate(`(function(){
    var btns = document.querySelectorAll('.pv-item');
    for (var i=0;i<btns.length;i++){
      var nm = btns[i].querySelector('.pv-name');
      if (nm && nm.textContent.indexOf(${JSON.stringify(part)}) >= 0) {
        btns[i].click(); return nm.textContent;
      }
    }
    return 'not found';
  })()`);
}

// ── 1) 结构化 zip：目录树 ──
console.log("打开 测试-结构.zip:", await openZip("测试-结构.zip"));
await sleep(1800);
console.log("树里的文件夹:", await evaluate(`(function(){
  var dirs = document.querySelectorAll('.pv-dir-name');
  var arr = []; for (var i=0;i<dirs.length;i++) arr.push(dirs[i].textContent);
  return arr.join(' / ');
})()`));
console.log("文件行数:", await evaluate(`document.querySelectorAll('.pv-item').length`));
console.log("截图1:", await shot("1-tree"));

// 点开「文档」文件夹里的报表.xlsx
console.log("展开 文档:", await evaluate(`(function(){
  var heads = document.querySelectorAll('.pv-dir-head');
  for (var i=0;i<heads.length;i++){
    var n = heads[i].querySelector('.pv-dir-name');
    if (n && n.textContent === '文档') { heads[i].click(); return 'ok'; }
  }
  return 'not found';
})()`));
await sleep(600);
console.log("点 报表.xlsx:", await clickItemByName("报表.xlsx"));
await sleep(2500);
console.log("表格渲染:", await evaluate(`(function(){
  var t = document.querySelector('.pv-table');
  if (!t) return '没有表格';
  var rows = t.querySelectorAll('tr');
  var cells = rows.length ? rows[0].querySelectorAll('th,td') : [];
  var first = []; for (var i=0;i<cells.length;i++) first.push(cells[i].textContent);
  return '行数=' + rows.length + ' 首行=' + first.join('|');
})()`));
console.log("截图2:", await shot("2-xlsx"));

// HTML 预览
console.log("点 index.html:", await clickItemByName("index.html"));
await sleep(2500);
console.log("HTML iframe:", await evaluate(`(function(){
  var f = document.querySelector('.pv-html-frame');
  return f ? ('src=' + f.getAttribute('src').slice(0, 90)) : '没有 iframe';
})()`));
console.log("截图3:", await shot("3-html"));

// ── 2) 加密 zip ──
await evaluate(`(function(){ var c=document.querySelector('.pv-close'); if(c) c.click(); return 1; })()`);
await sleep(500);
console.log("打开 测试-加密.zip:", await openZip("测试-加密.zip"));
await sleep(1800);
console.log("锁面板:", await evaluate(`(function(){
  var t = document.querySelector('.pv-lock-title');
  return t ? t.textContent : '没有锁面板';
})()`));
console.log("截图4:", await shot("4-locked"));
// 先输错
await evaluate(`(function(){
  var i = document.querySelector('.pv-lock-input'); if(i) i.value='0000';
  var b = document.querySelector('.pv-lock-btn'); if(b) b.click();
  return 1;
})()`);
await sleep(1500);
console.log("错密码提示:", await evaluate(`(function(){ var m=document.querySelector('.pv-lock-msg'); return m ? m.textContent : '?'; })()`));
// 再输对
await evaluate(`(function(){
  var i = document.querySelector('.pv-lock-input'); if(i) i.value='1234';
  var b = document.querySelector('.pv-lock-btn'); if(b) b.click();
  return 1;
})()`);
await sleep(2500);
console.log("解锁后文件:", await evaluate(`(function(){
  var n = document.querySelectorAll('.pv-name'); var arr=[];
  for (var i=0;i<n.length;i++) arr.push(n[i].textContent);
  return arr.join(' / ');
})()`));
console.log("点 秘密.txt:", await clickItemByName("秘密.txt"));
await sleep(1500);
console.log("解密后的文本预览:", await evaluate(`(function(){
  var p = document.querySelector('.pv-stage pre');
  return p ? p.textContent.slice(0, 60) : '没有 pre';
})()`));
console.log("截图5:", await shot("5-unlocked"));

ws.close();
try { chrome.kill(); } catch {}
console.log("截图目录:", OUT);

exitIfFailed("pv-tree-test");
