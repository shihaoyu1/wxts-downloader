// 真 Chrome（headless + CDP）里回归「时长总览」：
//   拖到某处 → 从那段重新转 → 继续往后放；暂停时拖动保持暂停。
//
// 用法：
//   node pv_seek_test.mjs <访问令牌> <压缩包名> <视频条目名> [拖动比例 0~1]
//   PV_BASE=https://example.com:22016 node pv_seek_test.mjs ...   # 也可以测公网隧道
//
// 需要：文件站在跑、本机装了 Chrome。CHROME_PATH 可以指定别的 Chrome 路径。
import { spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { ck, exitIfFailed } from "./assert.mjs";

const CHROME = process.env.CHROME_PATH || "C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe";
const PORT = Number(process.env.CDP_PORT || 9333);
const BASE = process.env.PV_BASE || "http://127.0.0.1:8000";
const TOKEN = process.argv[2] || "";
const ZIP = process.argv[3];
const ENTRY = process.argv[4];
const SEEK_RATIO = Number(process.argv[5] || 0.55);

if (!ZIP || !ENTRY) {
  console.error("用法: node pv_seek_test.mjs <访问令牌> <压缩包名> <视频条目名> [拖动比例]");
  process.exit(2);
}
if (!fs.existsSync(CHROME)) {
  console.error("找不到 Chrome：" + CHROME + "（用 CHROME_PATH 指定）");
  process.exit(2);
}

const profile = fs.mkdtempSync(path.join(os.tmpdir(), "pvseek-"));
const shots = path.join(os.tmpdir(), "pvseek-shots");
fs.mkdirSync(shots, { recursive: true });

function sleep(ms) { return new Promise(r => setTimeout(r, ms)); }

async function json(url, opts) {
  const r = await fetch(url, opts);
  const t = await r.text();
  try { return JSON.parse(t); } catch { return { raw: t }; }
}

async function main() {
  const chrome = spawn(CHROME, [
    "--headless=new",
    "--remote-debugging-port=" + PORT,
    "--user-data-dir=" + profile,
    "--disable-gpu",
    "--no-first-run",
    "--no-default-browser-check",
    "--autoplay-policy=no-user-gesture-required",
    "--ignore-certificate-errors",
    "--window-size=1280,900",
    "about:blank",
  ], { stdio: "ignore", detached: false });

  let info = null;
  for (let i = 0; i < 60; i++) {
    try { info = await json(`http://127.0.0.1:${PORT}/json/version`); break; }
    catch { await sleep(250); }
  }
  if (!info) throw new Error("chrome 没起来");
  console.log("chrome:", info["Browser"]);

  const tab = await json(`http://127.0.0.1:${PORT}/json/new?about:blank`, { method: "PUT" });
  const ws = new WebSocket(tab.webSocketDebuggerUrl);
  const waiters = new Map();
  const events = [];
  let id = 0;
  await new Promise((res, rej) => { ws.onopen = res; ws.onerror = rej; });
  ws.onmessage = (ev) => {
    const msg = JSON.parse(ev.data);
    if (msg.id && waiters.has(msg.id)) {
      const { res, rej } = waiters.get(msg.id);
      waiters.delete(msg.id);
      msg.error ? rej(new Error(JSON.stringify(msg.error))) : res(msg.result);
    } else if (msg.method) {
      events.push(msg);
    }
  };
  const send = (method, params = {}) => new Promise((res, rej) => {
    const mid = ++id;
    waiters.set(mid, { res, rej });
    ws.send(JSON.stringify({ id: mid, method, params }));
    setTimeout(() => { if (waiters.has(mid)) { waiters.delete(mid); rej(new Error("timeout " + method)); } }, 120000);
  });

  await send("Page.enable");
  await send("Runtime.enable");
  await send("Network.enable");
  await send("Emulation.setDeviceMetricsOverride", { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });

  const evaluate = async (expr, awaitPromise = false) => {
    const r = await send("Runtime.evaluate", { expression: expr, awaitPromise, returnByValue: true });
    if (r.exceptionDetails) throw new Error("JS 异常: " + JSON.stringify(r.exceptionDetails.exception?.description || r.exceptionDetails.text));
    return r.result.value;
  };

  if (TOKEN) {
    await send("Network.setCookie", { name: "nb_access", value: TOKEN, domain: new URL(BASE).hostname, path: "/" });
    const c = await send("Network.setCookie", { name: "nb_access", value: TOKEN, url: BASE + "/" });
    console.log("cookie 已设置:", JSON.stringify(c.success));
  }

  await send("Page.navigate", { url: BASE + "/" });
  await sleep(2500);

  const shot = async (name) => {
    const r = await send("Page.captureScreenshot", { format: "png" });
    const p = path.join(shots, name + ".png");
    fs.writeFileSync(p, Buffer.from(r.data, "base64"));
    return p;
  };

  // 打开压缩包预览：首页「下载」卡片 → 列表里找到目标 → 点「预览」
  const opened = await evaluate(`(function(){
    var entry = document.querySelector('.entry-download');
    if (!entry) return { ok:false, why:'没找到下载卡片' };
    entry.click();
    return { ok:true };
  })()`);
  console.log("点下载卡片:", JSON.stringify(opened));
  await sleep(1800);

  const rowHit = await evaluate(`(function(){
    var rows = Array.from(document.querySelectorAll('#zipList .zip-row, #zipList > *'));
    var i;
    for (i = 0; i < rows.length; i++) {
      var nm = rows[i].querySelector ? rows[i].querySelector('.zip-name') : null;
      if (nm && (nm.textContent||'').trim() === ${JSON.stringify(ZIP)}) {
        var btn = rows[i].querySelector('.btn-preview');
        if (!btn) return { ok:false, why:'没有预览按钮' };
        btn.click();
        return { ok:true, total: rows.length };
      }
    }
    return { ok:false, total: rows.length, names: rows.slice(0, 30).map(function(r){ var n=r.querySelector&&r.querySelector('.zip-name'); return n?n.textContent.trim():'?'; }) };
  })()`);
  console.log("点预览:", JSON.stringify(rowHit));
  await sleep(2000);
  console.log("截图1:", await shot("1-panel"));

  // 选视频条目
  const picked = await evaluate(`(function(){
    var list = document.querySelectorAll('.pv-item');
    for (var i=0;i<list.length;i++){
      if ((list[i].textContent||'').indexOf(${JSON.stringify(ENTRY)}) !== -1) { list[i].click(); return { ok:true, total:list.length }; }
    }
    return { ok:false, total:list.length };
  })()`);
  console.log("选中条目:", JSON.stringify(picked));

  // 等时长总览可用
  let state = null;
  for (let i = 0; i < 60; i++) {
    state = await evaluate(`(function(){
      var v = document.querySelector('.pv-stream video');
      var tl = document.querySelector('.pv-tl');
      var t = document.querySelector('.pv-ctl-time');
      return {
        hasVideo: !!v,
        curTime: v ? Math.round(v.currentTime*100)/100 : null,
        paused: v ? v.paused : null,
        src: v ? String(v.currentSrc||'').slice(-64) : null,
        tlReady: tl ? !tl.classList.contains('is-dim') : false,
        label: t ? t.textContent : null,
        note: (document.querySelector('.pv-stream-note')||{}).textContent || null
      };
    })()`);
    if (state.hasVideo && state.tlReady) break;
    await sleep(500);
  }
  console.log("起播状态:", JSON.stringify(state));
  console.log("截图2:", await shot("2-playing"));

  await sleep(4000);
  const before = await evaluate(`(function(){
    var v=document.querySelector('.pv-stream video');
    return { curTime: Math.round(v.currentTime*100)/100, paused: v.paused, label: document.querySelector('.pv-ctl-time').textContent };
  })()`);
  console.log("拖之前:", JSON.stringify(before));

  // 拖动进度条到 SEEK_RATIO
  const dragged = await evaluate(`(function(){
    var tl = document.querySelector('.pv-tl');
    if (!tl) return { ok:false };
    var r = tl.getBoundingClientRect();
    var x = r.left + r.width * ${SEEK_RATIO}, y = r.top + r.height/2;
    var mk = function(type){ return new PointerEvent(type, { bubbles:true, cancelable:true, clientX:x, clientY:y, pointerId:1, pointerType:'mouse', button:0, buttons: type==='pointerup'?0:1 }); };
    tl.dispatchEvent(mk('pointerdown'));
    tl.dispatchEvent(mk('pointermove'));
    var tipMid = (document.querySelector('.pv-tl-tip')||{}).textContent;
    tl.dispatchEvent(mk('pointerup'));
    return { ok:true, rectW: Math.round(r.width), tipMid: tipMid };
  })()`);
  console.log("拖动:", JSON.stringify(dragged));

  await sleep(1500);
  const justAfter = await evaluate(`(function(){
    var v=document.querySelector('.pv-stream video');
    return { curTime: v?Math.round(v.currentTime*100)/100:null, paused:v?v.paused:null,
             src: String(v.currentSrc||''), label: document.querySelector('.pv-ctl-time').textContent,
             note: (document.querySelector('.pv-stream-note')||{}).textContent||null };
  })()`);
  console.log("刚拖完:", JSON.stringify(justAfter));

  // 等它从新位置往后走
  let moved = null;
  for (let i = 0; i < 40; i++) {
    await sleep(500);
    moved = await evaluate(`(function(){
      var v=document.querySelector('.pv-stream video');
      return { curTime: v?Math.round(v.currentTime*100)/100:null, paused:v?v.paused:null,
               label: document.querySelector('.pv-ctl-time').textContent,
               note: (document.querySelector('.pv-stream-note')||{}).textContent||null };
    })()`);
    if (moved.curTime !== null && !moved.paused && moved.curTime > 0.5) break;
  }
  console.log("拖后播放:", JSON.stringify(moved));
  console.log("截图3:", await shot("3-after-seek"));

  // 再等 3 秒看是否持续往后走
  const t1 = await evaluate(`document.querySelector('.pv-stream video').currentTime`);
  await sleep(3000);
  const t2 = await evaluate(`document.querySelector('.pv-stream video').currentTime`);
  ck(t2 > t1, "播放推进: " + t1.toFixed(2) + " -> " + t2.toFixed(2) + "（在走）");

  // 场景二：暂停之后拖动，应该定位过去但保持暂停
  const pausedCase = await evaluate(`(function(){
    var v = document.querySelector('.pv-stream video');
    v.pause();
    return { paused: v.paused };
  })()`);
  const drag2 = await evaluate(`(function(){
    var tl = document.querySelector('.pv-tl');
    var r = tl.getBoundingClientRect();
    var x = r.left + r.width * 0.8, y = r.top + r.height/2;
    var mk = function(type){ return new PointerEvent(type, { bubbles:true, cancelable:true, clientX:x, clientY:y, pointerId:2, pointerType:'mouse', button:0, buttons: type==='pointerup'?0:1 }); };
    tl.dispatchEvent(mk('pointerdown'));
    tl.dispatchEvent(mk('pointerup'));
    return { ok:true };
  })()`);
  await sleep(2500);
  const afterPausedDrag = await evaluate(`(function(){
    var v=document.querySelector('.pv-stream video');
    return { paused: v.paused, label: document.querySelector('.pv-ctl-time').textContent,
             note: (document.querySelector('.pv-stream-note')||{}).textContent||null };
  })()`);
  ck(afterPausedDrag.paused, "暂停时拖动: " + JSON.stringify(pausedCase) + " -> " + JSON.stringify(afterPausedDrag) + "（仍暂停）");
  console.log("截图5:", await shot("5-paused-seek"));

  // 点播放键应该放起来
  await evaluate(`document.querySelector('.pv-ctl .pv-btn').click()`);
  await sleep(2500);
  const afterPlay = await evaluate(`(function(){
    var v=document.querySelector('.pv-stream video');
    return { paused: v.paused, curTime: Math.round(v.currentTime*100)/100, label: document.querySelector('.pv-ctl-time').textContent };
  })()`);
  ck(!afterPlay.paused, "点播放后: " + JSON.stringify(afterPlay) + "（在放）");
  console.log("截图6:", await shot("6-play-again"));
  console.log("截图4:", await shot("4-later"));

  // 服务端请求记录（看 t= 参数）
  const reqs = events.filter(e => e.method === "Network.requestWillBeSent")
    .map(e => e.params.request.url)
    .filter(u => u.indexOf("/api/zip-stream") !== -1);
  console.log("stream 请求:", JSON.stringify(reqs.map(u => u.replace(/^https?:\/\/[^/]+/, "").slice(0, 120)), null, 0));

  ws.close();
  try { chrome.kill(); } catch {}
  console.log("截图目录:", shots);
  exitIfFailed("pv_seek_test");
}

main().catch(e => { console.error("FAIL:", e.message); process.exit(1); });
