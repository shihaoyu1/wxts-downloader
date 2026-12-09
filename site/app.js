/* ==========================================================================
   NB 文件站 · 前端逻辑
   ========================================================================== */
(function () {
  "use strict";

  var $ = function (selector, root) {
    return (root || document).querySelector(selector);
  };
  var $$ = function (selector, root) {
    return Array.prototype.slice.call((root || document).querySelectorAll(selector));
  };

  /* 设备指纹：localStorage 持久化，用于异常设备封禁 */
  var DEVICE_KEY = "nb_device_id";
  function getDeviceId() {
    var v = null;
    try { v = localStorage.getItem(DEVICE_KEY); } catch (e) {}
    if (!v) {
      if (window.crypto && typeof crypto.randomUUID === "function") {
        v = crypto.randomUUID();
      } else {
        v = "dev-" + Date.now().toString(36) + "-" +
            Math.random().toString(36).slice(2, 10) + Math.random().toString(36).slice(2, 10);
      }
      try { localStorage.setItem(DEVICE_KEY, v); } catch (e) {}
    }
    return v;
  }
  (function patchFetch() {
    var rawFetch = window.fetch.bind(window);
    window.fetch = function (url, opts) {
      opts = opts || {};
      var h = opts.headers;
      if (h && typeof h.set === "function") {
        h.set("X-Device-Id", getDeviceId());
      } else {
        h = Object.assign({}, h || {}, { "X-Device-Id": getDeviceId() });
      }
      opts.headers = h;
      return rawFetch(url, opts);
    };
  })();

  var els = {
    bgVideo: $("#bgVideo"),
    bgToggle: $("#bgToggle"),
    lanChip: $("#lanChip"),
    lanText: $("#lanText"),
    homeCount: $("#homeCount"),
    homeSize: $("#homeSize"),
    dropzone: $("#dropzone"),
    fileInput: $("#fileInput"),
    folderInput: $("#folderInput"),
    dropTitle: $("#dropTitle"),
    dropSub: $("#dropSub"),
    selection: $("#selection"),
    selectionIcon: $("#selectionIcon"),
    selectionName: $("#selectionName"),
    selectionMeta: $("#selectionMeta"),
    clearSelection: $("#clearSelection"),
    renameInput: $("#renameInput"),
    renameSuffix: $("#renameSuffix"),
    renameHint: $("#renameHint"),
    nameError: $("#nameError"),
    uploadBtn: $("#uploadBtn"),
    progressCard: $("#progressCard"),
    progressTitle: $("#progressTitle"),
    progressPercent: $("#progressPercent"),
    progressBar: $("#progressBar"),
    progressDetail: $("#progressDetail"),
    resultCard: $("#resultCard"),
    resultName: $("#resultName"),
    resultDownload: $("#resultDownload"),
    uploadAgain: $("#uploadAgain"),
    refreshBtn: $("#refreshBtn"),
    searchInput: $("#searchInput"),
    listCount: $("#listCount"),
    listSize: $("#listSize"),
    zipList: $("#zipList"),
    emptyState: $("#emptyState"),
    emptyTitle: $("#emptyTitle"),
    emptyDesc: $("#emptyDesc"),
    emptyAction: $("#emptyAction"),
    confirmDialog: $("#confirmDialog"),
    confirmText: $("#confirmText"),
    deleteKeyInput: $("#deleteKeyInput"),
    deleteKeyHint: $("#deleteKeyHint"),
    captchaBox: $("#captchaBox"),
    captchaInput: $("#captchaInput"),
    captchaRefresh: $("#captchaRefresh"),
    toastStack: $("#toastStack"),
  };

  var views = {
    home: $("#view-home"),
    upload: $("#view-upload"),
    download: $("#view-download"),
  };

  var state = {
    kind: "files",
    items: [],
    dirs: [],
    totalBytes: 0,
    uploading: false,
    phase: "idle",
    token: null,
    pollTimer: null,
    list: [],
    query: "",
    info: null,
    confirmResolver: null,
    deletePending: null,
  };

  var KIND_COPY = {
    files: {
      title: "拖拽文件到这里，或点击选择",
      sub: "支持多选 · 自动打包 · 不压缩画质",
      aria: "选择文件",
    },
    folder: {
      title: "拖拽文件夹到这里，或点击选择",
      sub: "保留文件夹结构 · 空文件夹也会保留",
      aria: "选择文件夹",
    },
  };

  var dtf = new Intl.DateTimeFormat("zh-CN", {
    year: "numeric",
    month: "2-digit",
    day: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
    hour12: false,
  });

  /* ------------------------------------------------------------------------
     工具
     ------------------------------------------------------------------------ */
  function svgUse(name) {
    return '<svg class="icon" aria-hidden="true"><use href="#i-' + name + '"></use></svg>';
  }

  function fmtBytes(bytes) {
    if (bytes === null || bytes === undefined || isNaN(bytes)) return "—";
    var num = Number(bytes);
    if (num < 1024) return Math.round(num) + " B";
    var units = ["KB", "MB", "GB", "TB"];
    for (var i = 0; i < units.length; i++) {
      num /= 1024;
      if (num < 1024 || i === units.length - 1) {
        return (num >= 100 ? num.toFixed(0) : num.toFixed(1)) + " " + units[i];
      }
    }
    return "—";
  }

  function fmtTime(ts) {
    if (!ts) return "—";
    var diff = Math.floor(Date.now() / 1000 - ts);
    if (diff < 30) return "刚刚";
    if (diff < 3600) return Math.floor(diff / 60) + " 分钟前";
    if (diff < 86400) return Math.floor(diff / 3600) + " 小时前";
    if (diff < 86400 * 7) return Math.floor(diff / 86400) + " 天前";
    var d = new Date(ts * 1000);
    return dtf.format(d);
  }

  function normPath(path) {
    return String(path || "").replace(/\\/g, "/").replace(/^\/+/, "");
  }

  function extOf(path) {
    var base = String(path || "").split("/").pop() || "";
    var idx = base.lastIndexOf(".");
    return idx > 0 ? base.slice(idx) : "";
  }

  function stamp() {
    var d = new Date();
    var pad = function (n) {
      return n < 10 ? "0" + n : String(n);
    };
    return pad(d.getMonth() + 1) + pad(d.getDate()) + "-" + pad(d.getHours()) + pad(d.getMinutes());
  }

  function defaultName(kind, items) {
    if (kind === "folder") {
      var roots = {};
      items.forEach(function (item) {
        roots[item.path.split("/")[0]] = true;
      });
      var keys = Object.keys(roots);
      if (keys.length === 1) return keys[0];
      return "文件夹合集_" + stamp();
    }
    if (items.length === 1) {
      var base = items[0].path.split("/").pop() || "文件";
      var ext = extOf(base);
      return ext ? base.slice(0, -ext.length) : base;
    }
    return "文件合集_" + stamp();
  }

  function makeToken() {
    var bytes = new Uint8Array(16);
    if (window.crypto && window.crypto.getRandomValues) {
      window.crypto.getRandomValues(bytes);
    } else {
      for (var i = 0; i < bytes.length; i++) {
        bytes[i] = Math.floor(Math.random() * 256);
      }
    }
    return Array.prototype.map
      .call(bytes, function (b) {
        return b.toString(16).padStart(2, "0");
      })
      .join("");
  }

  /* ------------------------------------------------------------------------
     提示 / 弹窗
     ------------------------------------------------------------------------ */
  function showToast(message, type, duration) {
    // 归一化类型记号：历史调用里有 "ok"/"err"，样式表只有 success/error/info
    type = type === "ok" ? "success" : type === "err" ? "error" : type || "info";
    duration = duration || 3600;
    var toast = document.createElement("div");
    toast.className = "toast toast-" + type;
    var icon = document.createElement("span");
    icon.className = "toast-icon";
    icon.innerHTML = svgUse(type === "success" ? "check" : type === "error" ? "x" : "sparkle");
    var text = document.createElement("span");
    text.textContent = message;
    toast.appendChild(icon);
    toast.appendChild(text);
    els.toastStack.appendChild(toast);
    while (els.toastStack.children.length > 4) {
      els.toastStack.removeChild(els.toastStack.firstElementChild);
    }
    window.requestAnimationFrame(function () {
      toast.classList.add("show");
    });
    window.setTimeout(function () {
      toast.classList.remove("show");
      window.setTimeout(function () {
        if (toast.parentNode) toast.parentNode.removeChild(toast);
      }, 320);
    }, duration);
  }

  /* 纯 JS SHA-256（公网 http 下 crypto.subtle 不可用，必须自带实现） */
  function sha256Hex(ascii) {
    function rightRotate(v, a) { return (v >>> a) | (v << (32 - a)); }
    var mathPow = Math.pow, maxWord = mathPow(2, 32), result = "";
    var words = [], asciiBitLength = ascii.length * 8, hash = sha256Hex.h = sha256Hex.h || [];
    var k = sha256Hex.k = sha256Hex.k || [], primeCounter = k.length;
    var isComposite = {};
    for (var candidate = 2; primeCounter < 64; candidate++) {
      if (!isComposite[candidate]) {
        for (var i = 0; i < 313; i += candidate) { isComposite[i] = candidate; }
        hash[primeCounter] = (mathPow(candidate, 0.5) * maxWord) | 0;
        k[primeCounter++] = (mathPow(candidate, 1 / 3) * maxWord) | 0;
      }
    }
    ascii += "\x80";
    while (ascii.length % 64 - 56) ascii += "\x00";
    for (i = 0; i < ascii.length; i++) {
      var j = ascii.charCodeAt(i);
      if (j >> 8) return "";
      words[i >> 2] |= j << ((3 - i) % 4) * 8;
    }
    words[words.length] = ((asciiBitLength / maxWord) | 0);
    words[words.length] = (asciiBitLength);
    for (j = 0; j < words.length;) {
      var w = words.slice(j, j += 16), oldHash = hash;
      hash = hash.slice(0, 8);
      for (i = 0; i < 64; i++) {
        var w15 = w[i - 15], w2 = w[i - 2];
        var a = hash[0], e = hash[4];
        var temp1 = hash[7]
          + (rightRotate(e, 6) ^ rightRotate(e, 11) ^ rightRotate(e, 25))
          + ((e & hash[5]) ^ ((~e) & hash[6]))
          + k[i]
          + (w[i] = (i < 16) ? w[i] : (
              w[i - 16]
              + (rightRotate(w15, 7) ^ rightRotate(w15, 18) ^ (w15 >>> 3))
              + w[i - 7]
              + (rightRotate(w2, 17) ^ rightRotate(w2, 19) ^ (w2 >>> 10))
            ) | 0);
        var temp2 = (rightRotate(a, 2) ^ rightRotate(a, 13) ^ rightRotate(a, 22))
          + ((a & hash[1]) ^ (a & hash[2]) ^ (hash[1] & hash[2]));
        hash = [(temp1 + temp2) | 0].concat(hash);
        hash[4] = (hash[4] + temp1) | 0;
      }
      for (i = 0; i < 8; i++) hash[i] = (hash[i] + oldHash[i]) | 0;
    }
    for (i = 0; i < 8; i++) {
      for (j = 3; j + 1; j--) {
        var b = (hash[i] >> (j * 8)) & 255;
        result += ((b < 16) ? 0 : "") + b.toString(16);
      }
    }
    return result;
  }

  async function fetchKeyWindow() {
    try {
      var r = await fetch("/api/admin/state", { cache: "no-store" });
      var d = await r.json();
      if (d && d.ok) return { window: d.window, expires_in: d.expires_in };
    } catch (e) {}
    return null;
  }

  function askDeleteKey(name) {
    return new Promise(function (resolve) {
      state.confirmResolver = null;
      els.confirmText.textContent = "确定删除「" + name + "」吗？删除后无法恢复。";
      els.deleteKeyInput.hidden = false;
      els.deleteKeyHint.hidden = false;
      els.deleteKeyInput.value = "";
      els.confirmDialog.returnValue = "cancel";
      state.deletePending = resolve;
      if (typeof els.confirmDialog.showModal === "function") {
        els.confirmDialog.showModal();
        setTimeout(function () { els.deleteKeyInput.focus(); }, 60);
      } else {
        var v = window.prompt("输入删除密钥");
        resolve(v ? { key: v } : null);
      }
    });
  }

  /* ---------------------------- 访问密钥门禁 ---------------------------- */
  var gate = {
    el: document.getElementById("accessGate"),
    form: document.getElementById("gateForm"),
    input: document.getElementById("accessKey"),
    btn: document.getElementById("accessEnter"),
    msg: document.getElementById("accessMsg"),
    captchaBox: document.getElementById("captchaBox"),
    captchaInput: document.getElementById("captchaInput"),
    captchaRefresh: document.getElementById("captchaRefresh"),
    card: null,
    token: "",
  };
  if (gate.el) {
    gate.card = gate.el.querySelector(".gate-card");
    var presetToken = gate.el.getAttribute("data-captcha-token") || "";
    if (presetToken) gate.token = presetToken;
  }

  async function loadCaptcha() {
    if (!gate.captchaBox) return;
    gate.captchaBox.classList.add("is-loading");
    gate.captchaBox.innerHTML = "";
    try {
      var d = await fetch("/api/captcha", { cache: "no-store" }).then(function (r) { return r.json(); });
      if (d && d.ok && d.token) {
        var img = document.getElementById("captchaImg");
        if (!img) {
          img = document.createElement("img");
          img.id = "captchaImg";
          img.alt = "人机验证";
          gate.captchaBox.appendChild(img);
        }
        img.onerror = function () {
          gate.captchaBox.textContent = "图片加载失败，点 ↻ 重试";
        };
        img.src = "/api/captcha.png?token=" + encodeURIComponent(d.token) + "&t=" + Date.now();
        gate.token = d.token;
      } else {
        gate.captchaBox.textContent = "验证码加载失败";
      }
    } catch (e) {
      gate.captchaBox.textContent = "验证码加载失败";
    } finally {
      gate.captchaBox.classList.remove("is-loading");
    }
  }

  function showGate(text) {
    if (!gate.el) return;
    gate.el.classList.remove("is-hidden");
    gate.el.setAttribute("aria-hidden", "false");
    if (text) {
      gate.msg.textContent = text;
      gate.msg.classList.remove("ok");
    }
    // 首次显示时复用 HTML 里注入的图片和 token，避免图与 token 对不上
    if (!gate.token) loadCaptcha();
    setTimeout(function () { gate.input && gate.input.focus(); }, 120);
  }

  function hideGate() {
    if (!gate.el) return;
    gate.el.classList.add("is-hidden");
    gate.el.setAttribute("aria-hidden", "true");
  }

  function gateError(text) {
    gate.msg.textContent = text;
    gate.msg.classList.remove("ok");
    gate.input.classList.add("is-error");
    if (gate.card) {
      gate.card.classList.remove("shake");
      void gate.card.offsetWidth;
      gate.card.classList.add("shake");
    }
    setTimeout(function () { gate.input.classList.remove("is-error"); }, 1200);
  }

  async function submitAccessKey() {
    if (!gate.input || gate.btn.disabled) return;
    var cap = (gate.captchaInput.value || "").replace(/\s/g, "").toUpperCase();
    if (!cap) {
      gateError("请先输入图片中的字符");
      gate.captchaInput.focus();
      return;
    }
    var key = (gate.input.value || "").replace(/\s/g, "");
    if (!/^[0-9]{6}$/.test(key)) {
      gateError("请输入 6 位数字访问密钥");
      return;
    }
    gate.btn.disabled = true;
    gate.msg.textContent = "验证中…";
    gate.msg.classList.remove("ok");
    try {
      var st = await fetch("/api/access/state", { cache: "no-store" }).then(function (r) { return r.json(); });
      if (!st || !st.ok) throw new Error("无法连接服务器");
      var hash = sha256Hex(key + ":" + st.window);
      var r = await fetch("/api/access/verify", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          key_hash: hash, window: st.window,
          captcha_token: gate.token, captcha_answer: cap,
        }),
      });
      var d = await r.json().catch(function () { return null; });
      if (!r.ok || !d || !d.ok) {
        var e2 = new Error((d && d.error) || "密钥错误");
        e2.code = d && d.code;
        throw e2;
      }
      gate.msg.textContent = "验证通过，正在进入…";
      gate.msg.classList.add("ok");
      setTimeout(function () {
        hideGate();
        loadInfo();
        loadList();
      }, 420);
    } catch (err) {
      if (err.code === "blacklisted") {
        gateError(err.message || "此设备已被封禁");
        gate.input.disabled = true;
        gate.btn.disabled = true;
        return;
      }
      loadCaptcha();
      if (gate.captchaInput) gate.captchaInput.value = "";
      gateError(err.message || "验证失败");
    } finally {
      if (!gate.input.disabled) gate.btn.disabled = false;
    }
  }

  if (gate.input) {
    // 拦住原生表单提交：JS 在场时统一走 submitAccessKey（密钥先哈希再发）。
    // 表单本身保留 POST /access-login 作为「无 JS」回退，按钮 type 不动。
    if (gate.form) {
      gate.form.addEventListener("submit", function (e) {
        e.preventDefault();
        submitAccessKey();
      });
    }
    gate.input.addEventListener("input", function () {
      gate.input.value = gate.input.value.replace(/[^0-9]/g, "").slice(0, 6);
    });
    gate.input.addEventListener("keydown", function (e) {
      if (e.key === "Enter") {
        e.preventDefault();
        submitAccessKey();
      }
    });
    gate.btn.addEventListener("click", submitAccessKey);
    if (gate.captchaRefresh) {
      gate.captchaRefresh.addEventListener("click", function (ev) {
        ev.preventDefault();   // 别走 href="/" 整页跳转，换一张图就够
        gate.captchaRefresh.classList.add("is-spinning");
        setTimeout(function () { gate.captchaRefresh.classList.remove("is-spinning"); }, 500);
        if (gate.captchaInput) gate.captchaInput.value = "";
        gate.msg.textContent = "";
        loadCaptcha();
        setTimeout(function () { gate.captchaInput && gate.captchaInput.focus(); }, 120);
      });
    }
    if (gate.captchaInput) {
      gate.captchaInput.addEventListener("keydown", function (e) {
        if (e.key === "Enter") {
          e.preventDefault();
          if (gate.captchaInput.value.trim().length >= 4) gate.input.focus();
          else submitAccessKey();
        }
      });
      gate.captchaInput.addEventListener("input", function () {
        gate.captchaInput.value = gate.captchaInput.value.replace(/[^A-Za-z0-9]/g, "").toUpperCase().slice(0, 5);
        gate.msg.textContent = "";
      });
    }
  }

  async function ensureAccess() {
    if (!gate.el) return true;
    try {
      var r = await fetch("/api/access/status", { cache: "no-store" });
      var d = await r.json();
      if (d && d.authorized) { hideGate(); return true; }
    } catch (e) {}
    showGate();
    return false;
  }

  function askConfirm(message) {
    return new Promise(function (resolve) {
      state.confirmResolver = resolve;
      els.confirmText.textContent = message;
      els.confirmDialog.returnValue = "cancel";
      if (typeof els.confirmDialog.showModal === "function") {
        els.confirmDialog.showModal();
      } else {
        resolve(window.confirm(message));
        state.confirmResolver = null;
      }
    });
  }

  els.confirmDialog.addEventListener("close", function () {
    if (state.deletePending) {
      var confirmed = els.confirmDialog.returnValue === "confirm";
      var keyVal = confirmed ? (els.deleteKeyInput.value || "") : "";
      var fn = state.deletePending;
      state.deletePending = null;
      els.deleteKeyInput.hidden = true;
      els.deleteKeyHint.hidden = true;
      fn(confirmed ? { key: keyVal } : null);
      return;
    }
    if (state.confirmResolver) {
      state.confirmResolver(els.confirmDialog.returnValue === "confirm");
      state.confirmResolver = null;
    }
  });
  els.confirmDialog.addEventListener("click", function (event) {
    if (event.target === els.confirmDialog) {
      els.confirmDialog.close("cancel");
    }
  });

  /* ------------------------------------------------------------------------
     路由
     ------------------------------------------------------------------------ */
  function currentView() {
    if (location.hash.indexOf("#/upload") === 0) return "upload";
    if (location.hash.indexOf("#/download") === 0) return "download";
    return "home";
  }

  function route() {
    var name = currentView();
    Object.keys(views).forEach(function (key) {
      views[key].hidden = key !== name;
    });
    document.title =
      name === "upload"
        ? "上传并打包 · NB 文件站"
        : name === "download"
          ? "下载中心 · NB 文件站"
          : "NB 文件站 · 上传 / 下载";
    window.scrollTo(0, 0);
    if (name === "download") loadList();
    if (name === "home") updateHomeStats();
  }

  $$("[data-nav]").forEach(function (button) {
    button.addEventListener("click", function () {
      location.hash = button.getAttribute("data-nav");
    });
  });
  window.addEventListener("hashchange", route);
  window.addEventListener("beforeunload", function (event) {
    if (state.uploading) {
      event.preventDefault();
      event.returnValue = "";
    }
  });

  /* ------------------------------------------------------------------------
     背景视频 / 局域网地址
     ------------------------------------------------------------------------ */
  function syncBgButton() {
    var playing = !els.bgVideo.paused && !els.bgVideo.ended;
    els.bgToggle.setAttribute("aria-pressed", String(playing));
    els.bgToggle.title = playing ? "暂停动态壁纸" : "播放动态壁纸";
  }

  function setBgPlaying(playing, persist) {
    if (playing) {
      var promise = els.bgVideo.play();
      if (promise && promise.catch) {
        promise.catch(function () {
          showToast("浏览器阻止了自动播放，再点一下播放试试。", "info");
        });
      }
    } else {
      els.bgVideo.pause();
    }
    if (persist !== false) {
      try {
        localStorage.setItem("nb-bg", playing ? "playing" : "paused");
      } catch (err) {
        /* 忽略隐私模式限制 */
      }
    }
  }

  function initBackground() {
    els.bgVideo.addEventListener("play", syncBgButton);
    els.bgVideo.addEventListener("pause", syncBgButton);
    els.bgVideo.addEventListener("loadeddata", syncBgButton);
    els.bgVideo.addEventListener("error", function () {
      els.bgVideo.classList.add("is-hidden");
    });
    els.bgToggle.addEventListener("click", function () {
      setBgPlaying(els.bgVideo.paused);
    });
    try {
      if (localStorage.getItem("nb-bg") === "paused") {
        els.bgVideo.pause();
      }
    } catch (err) {
      /* 忽略 */
    }
    syncBgButton();
  }

  async function copyText(text) {
    try {
      if (navigator.clipboard && window.isSecureContext) {
        await navigator.clipboard.writeText(text);
        return true;
      }
    } catch (err) {
      /* 继续使用回退方案 */
    }
    var area = document.createElement("textarea");
    area.value = text;
    area.setAttribute("readonly", "readonly");
    area.style.position = "fixed";
    area.style.opacity = "0";
    document.body.appendChild(area);
    area.select();
    var ok = false;
    try {
      ok = document.execCommand("copy");
    } catch (err) {
      ok = false;
    }
    document.body.removeChild(area);
    return ok;
  }

  async function loadInfo() {
    try {
      var res = await fetch("/api/info", { cache: "no-store" });
      if (!res.ok) return;
      var data = await res.json();
      if (!data.ok) return;
      state.info = data;
      var host = location.hostname;
      var isLocal = host === "localhost" || host === "127.0.0.1" || host === "::1" || host === "[::1]";
      var url = location.origin;
      if (isLocal && data.lan_urls && data.lan_urls.length) {
        url = data.lan_urls[0];
      }
      els.lanChip.setAttribute("data-url", url);
      els.lanText.textContent = url.replace(/^https?:\/\//, "");
      els.lanChip.title = "点击复制局域网地址：" + url;
    } catch (err) {
      /* 静默失败，不影响主功能 */
    }
  }

  async function handleLanChip() {
    var url = els.lanChip.getAttribute("data-url") || location.origin;
    var copied = await copyText(url);
    showToast(copied ? "局域网地址已复制：" + url : "复制失败，请手动打开：" + url, copied ? "success" : "error", 4200);
  }

  /* ------------------------------------------------------------------------
     下载列表
     ------------------------------------------------------------------------ */
  function updateHomeStats() {
    var count = state.list.length;
    var size = state.list.reduce(function (sum, item) {
      return sum + (Number(item.size) || 0);
    }, 0);
    els.homeCount.textContent = count;
    els.homeSize.textContent = fmtBytes(size);
  }

  function renderList() {
    var query = state.query.toLowerCase();
    var filtered = state.list.filter(function (item) {
      return String(item.name || "").toLowerCase().indexOf(query) !== -1;
    });
    els.zipList.innerHTML = "";

    if (!filtered.length) {
      els.zipList.hidden = true;
      els.emptyState.hidden = false;
      if (state.query) {
        els.emptyTitle.textContent = "没有找到匹配的压缩包";
        els.emptyDesc.textContent = "换个关键词试试，或者清空搜索框。";
        els.emptyAction.hidden = true;
      } else {
        els.emptyTitle.textContent = "还没有上传记录";
        els.emptyDesc.textContent = "去上传第一个文件，它会自动出现在这里。";
        els.emptyAction.hidden = false;
      }
    } else {
      els.zipList.hidden = false;
      els.emptyState.hidden = true;
      var fragment = document.createDocumentFragment();
      filtered.forEach(function (item, index) {
        fragment.appendChild(buildRow(item, index));
      });
      els.zipList.appendChild(fragment);
    }

    var total = filtered.reduce(function (sum, item) {
      return sum + (Number(item.size) || 0);
    }, 0);
    els.listCount.textContent = filtered.length;
    els.listSize.textContent = fmtBytes(total);
  }

  // ---------------- 压缩包预览 ----------------
  var pvEscHandler = null;

  function pvEscape(s) {
    return String(s == null ? "" : s)
      .replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function pvKindLabel(kind) {
    if (kind === "video") return "视频";
    if (kind === "audio") return "音频";
    if (kind === "image") return "图片";
    if (kind === "text") return "文本";
    if (kind === "pdf") return "PDF";
    if (kind === "office") return "文档";
    return "文件";
  }

  var pvBlobUrls = [];

  function pvRevokeBlobs() {
    for (var i = 0; i < pvBlobUrls.length; i++) {
      try { URL.revokeObjectURL(pvBlobUrls[i]); } catch (e) {}
    }
    pvBlobUrls = [];
  }

  // 预览期间的请求统一挂在这个控制器上：关掉浮层 / 换选别的文件时把还没下完的都掐掉
  var pvFetchCtrl = null;

  function pvAbortFetch() {
    if (pvFetchCtrl) {
      try { pvFetchCtrl.abort(); } catch (e) {}
      pvFetchCtrl = null;
    }
  }

  function pvSignal() {
    return pvFetchCtrl ? pvFetchCtrl.signal : undefined;
  }

  function closePreview() {
    pvTeardownStream();
    pvAbortFetch();
    if (pvEscHandler) {
      document.removeEventListener("keydown", pvEscHandler);
      pvEscHandler = null;
    }
    var old = document.querySelector(".pv-overlay");
    if (old && old.parentNode) {
      // 从 DOM 拿掉 ≠ 停止播放：不显式 pause 的话，关掉预览后声音还会继续响
      var media = old.querySelectorAll("video, audio");
      for (var i = 0; i < media.length; i++) {
        try { media[i].pause(); } catch (e) {}
        try { media[i].removeAttribute("src"); media[i].load(); } catch (e) {}
      }
      old.parentNode.removeChild(old);
    }
    pvRevokeBlobs();
    pvClearBlobCache();
  }

  // ---- 媒体预览：先把小文件整份下载到内存（Blob），再本地播放 ----
  // 为什么不在 <video src> 上直接流式播：隧道只有一两百 KB/s，一边下一边播
  // 很容易卡在第一帧、或者播放器一直转圈（用户看到的就是"窗口出来了但播不了"）。
  // 整份下来只有两三 MB，先下载完再播，点开就能放、拖动也不卡。
  function pvMediaShell(stage, noteText) {
    stage.innerHTML = "";
    var wrap = document.createElement("div");
    wrap.className = "pv-media-wrap";
    var note = document.createElement("div");
    note.className = "pv-note pv-loading";
    // 提示文案里的 <br> 拆开用真换行元素拼，避免 textContent 把 <br> 原样显示出来
    var parts = String(noteText || "正在准备预览…").split("<br>");
    for (var i = 0; i < parts.length; i++) {
      if (i) note.appendChild(document.createElement("br"));
      note.appendChild(document.createTextNode(parts[i]));
    }
    var prog = document.createElement("div");
    prog.className = "pv-prog";
    var bar = document.createElement("i");
    prog.appendChild(bar);
    prog.hidden = true;
    wrap.appendChild(note);
    wrap.appendChild(prog);
    stage.appendChild(wrap);
    return { wrap: wrap, note: note, prog: prog, bar: bar };
  }

  var pvBlobCache = {};          // mediaUrl -> Blob：同一个文件第二次点开就不用再下一遍
  var pvBlobCacheBytes = 0;       // 已缓存的字节数（按字节限额，不按条数）
  var PV_BLOB_CACHE_MAX = 64 * 1024 * 1024;

  function pvClearBlobCache() {
    pvBlobCache = {};
    pvBlobCacheBytes = 0;
  }

  async function pvFetchBlob(url, ui, signal) {
    if (pvBlobCache[url]) return pvBlobCache[url];
    var ctrl = typeof AbortController === "function" ? new AbortController() : null;
    var timer = setTimeout(function () { if (ctrl) ctrl.abort(); }, 240000);
    // 外部的 signal（关浮层/换文件时 abort）联动到本请求的超时控制器上，两边任一触发都断流
    var onAbort = function () { if (ctrl) ctrl.abort(); };
    if (signal && typeof signal.addEventListener === "function") {
      if (signal.aborted) onAbort();
      else signal.addEventListener("abort", onAbort);
    }
    try {
      var r = await fetch(url, { cache: "no-store", signal: ctrl ? ctrl.signal : undefined });
      var ct = (r.headers.get("Content-Type") || "").toLowerCase();
      if (!r.ok || ct.indexOf("application/json") !== -1) {
        var msg = "HTTP " + r.status;
        try { var j = await r.json(); if (j && j.error) msg = j.error; } catch (e) {}
        throw new Error(msg);
      }
      var total = Number(r.headers.get("Content-Length")) || 0;
      ui.prog.hidden = false;
      var reader = r.body && r.body.getReader ? r.body.getReader() : null;
      if (!reader) {
        var all = await r.arrayBuffer();
        return new Blob([all], { type: ct || "application/octet-stream" });
      }
      var chunks = [], got = 0, t0 = Date.now();
      while (true) {
        var step = await reader.read();
        if (step.done) break;
        chunks.push(step.value);
        got += step.value.length;
        if (total) ui.bar.style.width = Math.min(100, got / total * 100).toFixed(1) + "%";
        var eta = "";
        var secs = (Date.now() - t0) / 1000;
        if (total && secs > 1.5 && got > 40000 && got < total) {
          var left = (total - got) / (got / secs);
          if (left >= 1) eta = " · 约还需 " + Math.ceil(left) + " 秒";
        }
        ui.note.textContent = "正在载入预览 " + fmtBytes(got) +
          (total ? " / " + fmtBytes(total) : "") + eta;
      }
      var blob = new Blob(chunks, { type: ct || "application/octet-stream" });
      // 按字节限额：超过 64MB 就从最旧的开始扔，而不是清一整份缓存
      if (!pvBlobCache[url]) {
        pvBlobCache[url] = blob;
        pvBlobCacheBytes += blob.size || 0;
        var keys = Object.keys(pvBlobCache);
        while (pvBlobCacheBytes > PV_BLOB_CACHE_MAX && keys.length) {
          var oldest = keys.shift();
          var oldBlob = pvBlobCache[oldest];
          if (oldBlob) pvBlobCacheBytes -= oldBlob.size || 0;
          delete pvBlobCache[oldest];
        }
      }
      return blob;
    } finally {
      clearTimeout(timer);
      if (signal && typeof signal.removeEventListener === "function") {
        signal.removeEventListener("abort", onAbort);
      }
    }
  }

  function pvShowFailure(ui, text, zipName) {
    var wrap = ui.wrap;
    wrap.innerHTML = "";
    var note = document.createElement("div");
    note.className = "pv-note";
    note.innerHTML = pvEscape(text) + "<br><br>可以下载整个压缩包，用本地播放器打开";
    wrap.appendChild(note);
    var a = document.createElement("a");
    a.className = "pv-dl";
    a.href = "/download/" + encodeURIComponent(zipName);
    a.setAttribute("download", zipName);
    a.textContent = "下载压缩包";
    wrap.appendChild(a);
    var again = document.createElement("button");
    again.className = "pv-dl";
    again.type = "button";
    again.textContent = "重试";
    again.addEventListener("click", function () { location.reload(); });
    wrap.appendChild(again);
  }

  function pvPlayMedia(stage, ui, blob, zipName, entryName, kind) {
    var src = URL.createObjectURL(blob);
    pvBlobUrls.push(src);

    var el;
    if (kind === "video") {
      el = document.createElement("video");
      el.controls = true; el.autoplay = true; el.playsInline = true;
      el.muted = true;            // 先静音自动播：绕开浏览器「有声视频不许自动播」的限制
      el.preload = "auto";
    } else {
      el = document.createElement("audio");
      el.controls = true; el.autoplay = true; el.preload = "auto";
      el.style.width = "80%";
    }
    el.src = src;
    ui.wrap.insertBefore(el, ui.note);

    ui.note.textContent = "正在起播…";
    el.addEventListener("playing", function () {
      ui.note.hidden = true;
      ui.prog.hidden = true;
    });
    el.addEventListener("error", function () {
      var code = el.error ? el.error.code : 0;
      var why = code === 4 ? "这个视频的编码浏览器解不了（可能不是 H.264/MP4）"
        : code === 3 ? "视频数据损坏，解不出来"
        : code === 2 ? "读取视频时断流了"
        : "浏览器无法播放这个文件";
      pvShowFailure(ui, why, zipName);
    });
    // 自动播被拦（或起播后 8 秒还是没动静）就明确给个提示，别让人对着黑框猜
    var tried = el.play();
    if (tried && typeof tried.catch === "function") tried.catch(function () {});
    setTimeout(function () {
      if (!stage.isConnected || !el.isConnected) return;
      if (el.currentTime > 0.3) return;
      ui.note.hidden = false;
      ui.note.textContent = "点播放器上的播放键开始播放";
    }, 8000);

    var tools = document.createElement("div");
    tools.className = "pv-media-tools";
    if (kind === "video") {
      var sound = document.createElement("button");
      sound.type = "button";
      sound.className = "pv-dl";
      sound.textContent = "🔊 开启声音";
      sound.addEventListener("click", function () {
        el.muted = !el.muted;
        sound.textContent = el.muted ? "🔊 开启声音" : "🔇 静音";
      });
      tools.appendChild(sound);
    }
    var save = document.createElement("a");
    save.className = "pv-dl";
    save.href = src;
    save.setAttribute("download", (entryName || "预览") + (kind === "audio" ? ".mp3" : ".mp4"));
    save.textContent = "保存预览文件";
    tools.appendChild(save);
    // 单独下载压缩包里的这个原文件（不是转码后的预览）
    var orig = document.createElement("button");
    orig.type = "button";
    orig.className = "pv-dl";
    orig.textContent = "⬇ 下载原文件";
    orig.addEventListener("click", function () {
      pvDownloadEntry(zipName, { name: entryName }, orig);
    });
    tools.appendChild(orig);
    var linkBtn = document.createElement("button");
    linkBtn.type = "button";
    linkBtn.className = "pv-dl";
    linkBtn.title = "复制这个文件的多线程直链，粘进「多线程下载器」";
    linkBtn.textContent = "⛓ 多线程直链";
    linkBtn.addEventListener("click", function () {
      pvCopyEntryLink(zipName, { name: entryName }, linkBtn);
    });
    tools.appendChild(linkBtn);
    var dl = document.createElement("a");
    dl.className = "pv-dl";
    dl.href = "/download/" + encodeURIComponent(zipName);
    dl.setAttribute("download", zipName);
    dl.textContent = "下载压缩包";
    tools.appendChild(dl);
    ui.wrap.appendChild(tools);
  }

  // ---- 大视频：边转边播 + 时长总览（拖到几分几秒，就从那一段开始往后转） ----
  // 服务端 /api/zip-stream?t=秒 会在输入侧做 seek（走 /api/zip-raw 的 Range），
  // 所以"拖到某处"= 用新的 t 重开一条流，然后照旧一股劲往后面转，放过的部分不留盘。
  var pvStreamTimer = null;
  var pvStreamTeardown = null;

  function pvTeardownStream() {
    if (pvStreamTimer) { clearInterval(pvStreamTimer); pvStreamTimer = null; }
    if (pvStreamTeardown) {
      try { pvStreamTeardown(); } catch (e) {}
      pvStreamTeardown = null;
    }
  }

  function pvFmtTime(sec) {
    sec = Math.max(0, Math.floor(Number(sec) || 0));
    var h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = sec % 60;
    var mm = (m < 10 ? "0" : "") + m;
    var ss = s < 10 ? "0" + s : "" + s;
    return (h > 0 ? h + ":" : "") + mm + ":" + ss;
  }

  function pvStreamPreview(stage, zipName, entry) {
    var pidq = pvPidParam(zipName);
    var streamUrl = "/api/zip-stream?name=" + encodeURIComponent(zipName) +
                    "&entry=" + encodeURIComponent(entry.name) + pidq;
    var durUrl = "/api/zip-duration?name=" + encodeURIComponent(zipName) +
                 "&entry=" + encodeURIComponent(entry.name) + pidq;
    var mediaUrl = "/api/zip-media?name=" + encodeURIComponent(zipName) +
                   "&entry=" + encodeURIComponent(entry.name) + pidq;

    stage.innerHTML = "";
    var wrap = document.createElement("div");
    wrap.className = "pv-stream";

    var vidBox = document.createElement("div");
    vidBox.className = "pv-stream-video";
    var v = document.createElement("video");
    v.playsInline = true;
    v.muted = true;          // 先静音自动播，绕开浏览器「有声视频不许自动播」
    v.preload = "auto";
    v.style.aspectRatio = "16 / 9";   // 元数据还没到之前先撑出正确比例，免得黑框塌成一条
    v.addEventListener("loadedmetadata", function () { v.style.aspectRatio = ""; });
    vidBox.appendChild(v);

    var note = document.createElement("div");
    note.className = "pv-note pv-stream-note";
    note.textContent = "正在准备完整预览…";
    vidBox.appendChild(note);

    // ---------------- 控制条 ----------------
    var ctl = document.createElement("div");
    ctl.className = "pv-ctl";

    var btnPlay = document.createElement("button");
    btnPlay.type = "button";
    btnPlay.className = "pv-btn";
    btnPlay.textContent = "❚❚";
    btnPlay.title = "播放 / 暂停";

    var timeLabel = document.createElement("span");
    timeLabel.className = "pv-ctl-time";
    timeLabel.textContent = "00:00 / --:--";

    var tl = document.createElement("div");
    tl.className = "pv-tl is-dim";
    tl.title = "拖到几分几秒，就从那一段开始往后转";
    var track = document.createElement("div");
    track.className = "pv-tl-track";
    var load = document.createElement("i");
    load.className = "pv-tl-load";
    var fill = document.createElement("i");
    fill.className = "pv-tl-fill";
    track.appendChild(load);
    track.appendChild(fill);
    var knob = document.createElement("b");
    knob.className = "pv-tl-knob";
    var tip = document.createElement("span");
    tip.className = "pv-tl-tip";
    tip.hidden = true;
    tl.appendChild(track);
    tl.appendChild(knob);
    tl.appendChild(tip);

    var btnSound = document.createElement("button");
    btnSound.type = "button";
    btnSound.className = "pv-btn";
    btnSound.textContent = "🔇";
    btnSound.title = "声音";
    var btnFull = document.createElement("button");
    btnFull.type = "button";
    btnFull.className = "pv-btn";
    btnFull.textContent = "⛶";
    btnFull.title = "全屏";

    ctl.appendChild(btnPlay);
    ctl.appendChild(timeLabel);
    ctl.appendChild(tl);
    ctl.appendChild(btnSound);
    ctl.appendChild(btnFull);

    var hint = document.createElement("div");
    hint.className = "pv-stream-hint";
    hint.textContent = "按住上边的进度条拖到任意位置，就从那一段开始往后转（之前放过的不会保留，往回拖要重新转）";

    wrap.appendChild(vidBox);
    wrap.appendChild(ctl);
    wrap.appendChild(hint);
    stage.appendChild(wrap);

    var dur = 0;            // 整片时长（秒）
    var base = 0;           // 当前这条流是从第几秒开始转的
    var scrubbing = false;  // 正在拖
    var scrubAt = 0;        // 拖动时手指停在的位置（秒）

    function absPos() { return base + (v.currentTime || 0); }

    function loadedEnd() {
      try {
        if (v.buffered && v.buffered.length) return base + v.buffered.end(v.buffered.length - 1);
      } catch (e) {}
      return absPos();
    }

    function paint() {
      var pos = scrubbing ? scrubAt : absPos();
      var pct = dur > 0 ? Math.max(0, Math.min(100, pos / dur * 100)) : 0;
      fill.style.width = pct.toFixed(2) + "%";
      knob.style.left = pct.toFixed(2) + "%";
      if (dur > 0) {
        var lp = Math.max(pct, Math.min(100, loadedEnd() / dur * 100));
        load.style.width = lp.toFixed(2) + "%";
      }
      timeLabel.textContent = pvFmtTime(pos) + " / " + (dur > 0 ? pvFmtTime(dur) : "--:--");
    }

    function startStream(sec, quiet, keepPaused) {
      sec = Math.max(0, Math.min(sec, dur > 0 ? Math.max(0, dur - 0.5) : sec));
      base = sec;
      if (!quiet) {
        note.hidden = false;
        note.textContent = keepPaused
          ? "已定位到 " + pvFmtTime(sec) + "，点播放键开始"
          : "正在从 " + pvFmtTime(sec) + " 开始转这一段…";
      }
      var src = streamUrl + "&t=" + sec.toFixed(2) + "&_=" + Date.now();
      v.style.aspectRatio = "16 / 9";   // 换源后元数据要重来一遍，先撑住比例
      v.src = src;
      try { v.load(); } catch (e) {}
      if (!keepPaused) {
        var p = v.play();
        if (p && typeof p.catch === "function") p.catch(function () {});
      }
      paint();
    }

    // ---------- 进度条交互 ----------
    function ratioAt(ev) {
      var r = tl.getBoundingClientRect();
      if (!r.width) return 0;
      return Math.max(0, Math.min(1, (ev.clientX - r.left) / r.width));
    }

    tl.addEventListener("pointermove", function (ev) {
      if (!(dur > 0)) return;
      var ratio = ratioAt(ev), sec = ratio * dur;
      tip.hidden = false;
      tip.style.left = (ratio * 100).toFixed(2) + "%";
      tip.textContent = scrubbing ? "从 " + pvFmtTime(sec) + " 开始" : pvFmtTime(sec);
      if (scrubbing) {
        scrubAt = sec;
        paint();
      }
    });

    tl.addEventListener("pointerdown", function (ev) {
      if (!(dur > 0)) return;
      if (ev.button !== undefined && ev.button !== 0) return;
      scrubbing = true;
      scrubAt = ratioAt(ev) * dur;
      try { tl.setPointerCapture(ev.pointerId); } catch (e) {}
      tip.hidden = false;
      paint();
      ev.preventDefault();
    });

    function endScrub(ev) {
      if (!scrubbing) return;
      scrubbing = false;
      try { tl.releasePointerCapture(ev.pointerId); } catch (e) {}
      tip.hidden = true;
      var wasPaused = v.paused;
      startStream(scrubAt, false, wasPaused);
    }

    tl.addEventListener("pointerup", endScrub);
    tl.addEventListener("pointercancel", endScrub);
    tl.addEventListener("pointerleave", function () { if (!scrubbing) tip.hidden = true; });

    // ---------- 播放器事件 ----------
    vidBox.addEventListener("click", function (ev) {
      if (ev.target.closest && ev.target.closest("button")) return;
      if (v.paused) {
        var p = v.play();
        if (p && typeof p.catch === "function") p.catch(function () {});
      } else {
        v.pause();
      }
    });

    v.addEventListener("play", function () { btnPlay.textContent = "❚❚"; });
    v.addEventListener("pause", function () { btnPlay.textContent = "▶"; });
    v.addEventListener("playing", function () {
      note.hidden = true;
      btnPlay.textContent = "❚❚";
    });
    v.addEventListener("waiting", function () {
      note.hidden = false;
      note.textContent = "缓冲这一段…";
    });
    v.addEventListener("ended", function () {
      note.hidden = false;
      note.textContent = "已经放到视频结尾了";
      paint();
    });
    v.addEventListener("timeupdate", paint);
    v.addEventListener("progress", paint);

    v.addEventListener("error", function () {
      var code = v.error ? v.error.code : 0;
      if (code === 1) return;          // 换源时的 abort，不算错
      note.hidden = false;
      note.textContent = "这一段转不出来，可以往前后换个位置再试，或者点下面的「只看前 60 秒」";
    });

    btnPlay.addEventListener("click", function () {
      if (v.paused) {
        var p = v.play();
        if (p && typeof p.catch === "function") p.catch(function () {});
      } else {
        v.pause();
      }
    });

    btnSound.addEventListener("click", function () {
      v.muted = !v.muted;
      btnSound.textContent = v.muted ? "🔇" : "🔊";
    });

    btnFull.addEventListener("click", function () {
      var box = vidBox;
      try {
        if (document.fullscreenElement) document.exitFullscreen();
        else if (box.requestFullscreen) box.requestFullscreen();
        else if (v.webkitEnterFullscreen) v.webkitEnterFullscreen();
      } catch (e) {}
    });

    // ---------- 时长总览：先拿到总时长，进度条才能拖 ----------
    timeLabel.textContent = "00:00 / 读取总时长…";
    fetch(durUrl, { cache: "no-store", signal: pvSignal() })
      .then(function (r) { return r.json(); })
      .then(function (j) {
        if (!stage.isConnected) return;
        if (j && j.ok && Number(j.duration) > 0) {
          dur = Number(j.duration);
          tl.classList.remove("is-dim");
          hint.textContent = "总长 " + pvFmtTime(dur) + " · 按住进度条拖到任意位置，就从那一段开始往后转";
        } else {
          hint.textContent = "这个视频读不出总时长，只能从头往后放";
        }
        paint();
      })
      .catch(function () {
        if (!stage.isConnected) return;
        hint.textContent = "总时长没取到，进度条暂时拖不了，可以点下面的「只看前 60 秒」";
      });

    pvStreamTimer = setInterval(function () {
      if (!stage.isConnected) { pvTeardownStream(); return; }
      paint();
    }, 250);

    pvStreamTeardown = function () {
      try { v.pause(); } catch (e) {}
      try { v.removeAttribute("src"); v.load(); } catch (e) {}
    };

    startStream(0, true);
    paint();

    // 起播没动静就给个明确提示，别让人对着黑框猜
    setTimeout(function () {
      if (!stage.isConnected || !v.isConnected) return;
      if ((v.currentTime || 0) > 0.3 || !v.paused) return;
      note.hidden = false;
      note.textContent = "还没起播，点一下画面或下面的播放键试试";
    }, 12000);

    // ---------- 底部工具 ----------
    var tools = document.createElement("div");
    tools.className = "pv-media-tools";
    var alt = document.createElement("button");
    alt.type = "button";
    alt.className = "pv-dl";
    alt.textContent = "只看前 60 秒（可自由拖动）";
    alt.addEventListener("click", function () {
      pvTeardownStream();
      var ui2 = pvMediaShell(stage, "正在准备 60 秒预览…");
      pvFetchBlob(mediaUrl, ui2, pvSignal()).then(function (blob) {
        if (!stage.isConnected) return;
        pvPlayMedia(stage, ui2, blob, zipName, entry.display || entry.name, "video");
      }).catch(function (e) {
        if (stage.isConnected) pvShowFailure(ui2, "预览加载失败：" + ((e && e.message) || "未知原因"), zipName);
      });
    });
    tools.appendChild(alt);
    var origBtn = document.createElement("button");
    origBtn.type = "button";
    origBtn.className = "pv-dl";
    origBtn.textContent = "⬇ 下载原文件";
    origBtn.addEventListener("click", function () {
      pvDownloadEntry(zipName, { name: entry.name }, origBtn);
    });
    tools.appendChild(origBtn);
    var linkBtn2 = document.createElement("button");
    linkBtn2.type = "button";
    linkBtn2.className = "pv-dl";
    linkBtn2.title = "复制这个文件的多线程直链，粘进「多线程下载器」";
    linkBtn2.textContent = "⛓ 多线程直链";
    linkBtn2.addEventListener("click", function () {
      pvCopyEntryLink(zipName, { name: entry.name }, linkBtn2);
    });
    tools.appendChild(linkBtn2);
    var dl2 = document.createElement("a");
    dl2.className = "pv-dl";
    dl2.href = "/download/" + encodeURIComponent(zipName);
    dl2.setAttribute("download", zipName);
    dl2.textContent = "下载压缩包";
    tools.appendChild(dl2);
    wrap.appendChild(tools);
  }

  function renderPreview(zipName, entry, stage) {
    pvTeardownStream();
    pvAbortFetch();   // 换选文件：上一条还没下完的请求直接掐掉，别让它回来覆盖新内容
    pvRevokeBlobs();
    pvFetchCtrl = typeof AbortController === "function" ? new AbortController() : null;
    // 让顶部「下载选中文件」跟着当前选中的条目走
    pvCtx.zipName = zipName;
    pvCtx.entry = entry;
    if (pvCtx.btn) pvCtx.btn.hidden = false;
    var pidq = pvPidParam(zipName);
    var url = "/api/zip-file?name=" + encodeURIComponent(zipName) +
              "&entry=" + encodeURIComponent(entry.name) + pidq;
    // 视频/音频/图片走「降质缓存」：服务端先转成小文件再发，隧道带宽才扛得住
    var mediaUrl = "/api/zip-media?name=" + encodeURIComponent(zipName) +
                   "&entry=" + encodeURIComponent(entry.name) + pidq;
    var kind = entry.kind;
    var ext = (entry.name.match(/\.[^.]+$/) || [""])[0].toLowerCase();
    if (kind === "video" && Number(entry.size) > 100 * 1024 * 1024) {
      // 大视频：边转边播整片 + 时长总览（拖到几分几秒就从那段开始往后转）
      pvStreamPreview(stage, zipName, entry);
    } else if (kind === "video" || kind === "audio") {
      var big = kind === "video" && Number(entry.size) > 300 * 1024 * 1024;
      var encHint = pidq ? "<br>加密包首次预览要先解密一份，稍等几秒…" : "";
      var ui = pvMediaShell(stage, (big
        ? "这个视频很大，只转前 60 秒做预览<br>首次要转码，可能要几十秒…"
        : "正在准备预览…<br>首次要转码，通常几秒到几十秒") + encHint);
      // 转码/读取都在服务端做，fetch 会一直等到第一个字节；这期间上面的提示要留住
      pvFetchBlob(mediaUrl, ui, pvSignal()).then(function (blob) {
        if (!stage.isConnected) return;
        if (!blob || !blob.size) throw new Error("预览文件是空的");
        pvPlayMedia(stage, ui, blob, zipName, entry.display || entry.name, kind);
      }).catch(function (e) {
        if (!stage.isConnected) return;
        var reason = (e && e.name === "AbortError") ? "等待超时（转码太久）" : (e && e.message) || "未知原因";
        pvShowFailure(ui, "预览加载失败：" + reason, zipName);
      });
    } else if (kind === "image") {
      stage.innerHTML = '<div class="pv-note pv-loading">加载图片…</div>';
      var img = document.createElement("img");
      img.src = mediaUrl;
      img.addEventListener("load", function () {
        var l = stage.querySelector(".pv-loading");
        if (l) l.parentNode.removeChild(l);
      });
      img.addEventListener("error", function () {
        stage.innerHTML = '<div class="pv-note">图片加载失败</div>';
      });
      stage.appendChild(img);
    } else if (kind === "pdf") {
      // 同 HTML 分支：PDF 也套上空沙箱，跟主页面隔离
      stage.innerHTML = '<iframe sandbox="" src="' + url + '"></iframe>';
    } else if (kind === "text") {
      if (ext === ".html" || ext === ".htm") {
        // HTML 用沙箱 iframe 打开：脚本不执行，样式能看
        var frame = document.createElement("iframe");
        frame.className = "pv-html-frame";
        frame.setAttribute("sandbox", "");
        frame.src = url + "&as=html";
        stage.innerHTML = "";
        stage.appendChild(frame);
      } else {
        stage.innerHTML = '<pre>读取中…</pre>';
        var myCtrl = pvFetchCtrl;
        fetch(url, { cache: "no-store", signal: pvSignal() })
          .then(function (r) { if (!r.ok) throw new Error("HTTP " + r.status); return r.text(); })
          .then(function (txt) {
            if (pvFetchCtrl !== myCtrl) return;   // 期间换选过文件：旧响应直接丢掉
            if (txt.length > 300000) txt = txt.slice(0, 300000) + "\n\n…（内容过长，已截断）";
            stage.innerHTML = '<pre></pre>';
            stage.querySelector("pre").textContent = txt;
          })
          .catch(function (e) {
            if (pvFetchCtrl !== myCtrl) return;   // 关浮层/换文件触发的 abort，不算真报错
            stage.innerHTML = '<div class="pv-note">这个文件读不出来：' + pvEscape(e.message) + "</div>";
          });
      }
    } else if (kind === "office") {
      pvRenderOffice(stage, zipName, entry, pidq);
    } else {
      stage.innerHTML = '<div class="pv-note">这个类型不支持预览<br>可以直接下载后打开</div>';
    }
  }

  // ---- 表格 / Word / PPT：服务端解析成 JSON，这里画出来 ----
  function pvRenderOffice(stage, zipName, entry, pidq) {
    stage.innerHTML = '<div class="pv-note pv-loading">正在解析文档…</div>';
    var u = "/api/zip-office?name=" + encodeURIComponent(zipName) +
            "&entry=" + encodeURIComponent(entry.name) + (pidq || "");
    var myCtrl = pvFetchCtrl;
    fetch(u, { cache: "no-store", signal: pvSignal() })
      .then(function (r) { return r.json(); })
      .then(function (d) {
        if (pvFetchCtrl !== myCtrl) return;   // 期间换选过文件：旧响应直接丢掉
        if (!d || !d.ok) throw new Error((d && d.error) || "解析失败");
        if (!stage.isConnected) return;
        stage.innerHTML = "";
        stage.appendChild(pvOfficeView(d));
      })
      .catch(function (e) {
        if (pvFetchCtrl !== myCtrl) return;   // 关浮层/换文件触发的 abort，不算真报错
        stage.innerHTML = '<div class="pv-note">这个文档预览不了：' + pvEscape(e.message) +
          "<br>可以点下面的「⬇ 下载原文件」用本地软件打开</div>";
      });
  }

  function pvOfficeView(d) {
    var box = document.createElement("div");
    box.className = "pv-office";

    if (d.type === "sheet" && d.sheets && d.sheets.length) {
      var tabs = document.createElement("div");
      tabs.className = "pv-tabs";
      var body = document.createElement("div");
      body.className = "pv-sheet-wrap";
      var btns = [];
      function draw(i) {
        for (var k = 0; k < btns.length; k++) btns[k].classList.toggle("is-active", k === i);
        body.innerHTML = "";
        body.appendChild(pvTable(d.sheets[i].rows));
      }
      d.sheets.forEach(function (sh, i) {
        var b = document.createElement("button");
        b.type = "button";
        b.className = "pv-tab";
        b.textContent = sh.name || ("Sheet" + (i + 1));
        b.addEventListener("click", function () { draw(i); });
        btns.push(b);
        tabs.appendChild(b);
      });
      box.appendChild(tabs);
      box.appendChild(body);
      draw(0);
      return box;
    }

    if (d.type === "doc") {
      var doc = document.createElement("div");
      doc.className = "pv-doc";
      (d.paragraphs || []).forEach(function (p) {
        var el = document.createElement("p");
        el.textContent = p;
        doc.appendChild(el);
      });
      if (!doc.childNodes.length) doc.textContent = "（这个文档里没读到文字）";
      box.appendChild(doc);
      return box;
    }

    if (d.type === "slides") {
      var wrap = document.createElement("div");
      wrap.className = "pv-slides";
      (d.slides || []).forEach(function (s, i) {
        var card = document.createElement("div");
        card.className = "pv-slide";
        var no = document.createElement("div");
        no.className = "pv-slide-no";
        no.textContent = "第 " + (i + 1) + " 页";
        card.appendChild(no);
        (s.texts || []).forEach(function (t, j) {
          var line = document.createElement("div");
          line.className = j === 0 ? "pv-slide-title" : "pv-slide-line";
          line.textContent = t;
          card.appendChild(line);
        });
        wrap.appendChild(card);
      });
      box.appendChild(wrap);
      return box;
    }

    if (d.type === "table") {
      box.appendChild(pvTable(d.rows));
      return box;
    }

    box.textContent = "这个文档没有可显示的内容";
    return box;
  }

  function pvTable(rows) {
    var wrap = document.createElement("div");
    wrap.className = "pv-table-wrap";
    var table = document.createElement("table");
    table.className = "pv-table";
    (rows || []).forEach(function (row, ri) {
      var tr = document.createElement("tr");
      (row || []).forEach(function (cell) {
        var td = document.createElement(ri === 0 ? "th" : "td");
        td.textContent = cell == null ? "" : String(cell);
        tr.appendChild(td);
      });
      if (!row || !row.length) {
        var td0 = document.createElement("td");
        td0.textContent = "";
        tr.appendChild(td0);
      }
      table.appendChild(tr);
    });
    wrap.appendChild(table);
    return wrap;
  }

  // ---- 压缩包里单个文件的下载（列表里的 ⬇ / 顶部按钮 / 播放器底部按钮共用）----
  var pvCtx = { zipName: "", entry: null, btn: null };

  async function pvDownloadEntry(zipName, entry, btn) {
    if (!zipName || !entry) return;
    var label = btn ? btn.textContent : "";
    if (btn) { btn.disabled = true; btn.textContent = "…"; }
    try {
      var r = await fetch("/api/zip-entry-link?name=" + encodeURIComponent(zipName) +
                          "&entry=" + encodeURIComponent(entry.name) + pvPidParam(zipName), { cache: "no-store" });
      if (r.status === 401) {
        showGate("访问会话已过期，请重新输入访问密钥");
        return;
      }
      var j = await r.json();
      if (!j || !j.ok) throw new Error((j && j.error) || "生成下载链接失败");
      var a = document.createElement("a");
      a.href = j.url;
      a.setAttribute("download", j.name || entry.name);
      a.style.display = "none";
      document.body.appendChild(a);
      a.click();
      setTimeout(function () { if (a.parentNode) a.parentNode.removeChild(a); }, 0);
      showToast("开始下载：" + (j.name || entry.name), "ok");
    } catch (err) {
      showToast("下载失败：" + ((err && err.message) || "未知原因"), "err");
    } finally {
      if (btn) { btn.disabled = false; btn.textContent = label; }
    }
  }

  // 复制压缩包内某个文件的多线程直链（签名 URL，支持 Range，直接粘进下载器）
  async function pvCopyEntryLink(zipName, entry, btn) {
    if (!zipName || !entry) return;
    var label = btn ? btn.textContent : "";
    if (btn) { btn.disabled = true; btn.textContent = "…"; }
    try {
      var r = await fetch("/api/zip-entry-link?name=" + encodeURIComponent(zipName) +
                          "&entry=" + encodeURIComponent(entry.name) + pvPidParam(zipName), { cache: "no-store" });
      if (r.status === 401) {
        showGate("访问会话已过期，请重新输入访问密钥");
        return;
      }
      var j = await r.json();
      if (!j || !j.ok) throw new Error((j && j.error) || "生成链接失败");
      var abs = location.origin + j.url;
      var copied = await copyText(abs);
      if (copied) {
        showToast("已复制这个文件的直链 → 粘进「多线程下载器」即可（30 分钟内有效）", "ok", 5200);
      } else {
        window.prompt("复制下面这条链接，粘进「多线程下载器」：", abs);
      }
    } catch (err) {
      showToast("生成直链失败：" + ((err && err.message) || "未知原因"), "err", 4000);
    } finally {
      if (btn) { btn.disabled = false; btn.textContent = label; }
    }
  }

  // ---- 加密压缩包：密码只发给服务器，前端记住的是 pid ----
  var pvPid = {};   // zipName -> pid

  function pvPidParam(zipName) {
    var pid = pvPid[zipName];
    return pid ? "&pid=" + encodeURIComponent(pid) : "";
  }

  async function pvUnlockZip(zipName, password) {
    var r = await fetch("/api/zip-unlock", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ name: zipName, password: password }),
    });
    if (r.status === 401) { showGate("访问会话已过期，请重新输入访问密钥"); return null; }
    var j = await r.json().catch(function () { return null; });
    if (!r.ok || !j || !j.ok) throw new Error((j && j.error) || ("HTTP " + r.status));
    if (j.pid) pvPid[zipName] = j.pid;
    return j;
  }

  function pvLockPanel(listEl, zipName, onUnlocked) {
    listEl.innerHTML = "";
    var box = document.createElement("div");
    box.className = "pv-lock";
    var t = document.createElement("div");
    t.className = "pv-lock-title";
    t.textContent = "🔒 这个压缩包有密码";
    var sub = document.createElement("div");
    sub.className = "pv-lock-sub";
    sub.textContent = "输入密码后才能列出里面的文件、预览和单独下载";
    var input = document.createElement("input");
    input.type = "password";
    input.className = "pv-lock-input";
    input.placeholder = "压缩包密码";
    input.autocomplete = "current-password";
    var btn = document.createElement("button");
    btn.type = "button";
    btn.className = "pv-dl pv-lock-btn";
    btn.textContent = "解锁预览";
    var msg = document.createElement("div");
    msg.className = "pv-lock-msg";

    async function submit() {
      var pwd = String(input.value || "");
      if (!pwd) { msg.textContent = "先输入密码"; return; }
      btn.disabled = true;
      msg.textContent = "正在验证…";
      try {
        var j = await pvUnlockZip(zipName, pwd);
        if (j && j.note) { msg.textContent = j.note; }
        input.value = "";
        onUnlocked();
      } catch (e) {
        msg.textContent = e.message || "解锁失败";
      } finally {
        btn.disabled = false;
      }
    }
    btn.addEventListener("click", submit);
    input.addEventListener("keydown", function (e) { if (e.key === "Enter") submit(); });
    box.appendChild(t);
    box.appendChild(sub);
    box.appendChild(input);
    box.appendChild(btn);
    box.appendChild(msg);
    listEl.appendChild(box);
    setTimeout(function () { try { input.focus(); } catch (e) {} }, 30);
  }

  // 目录树：文件夹可展开/收起，文件行带 ⬇ 和 ⛓
  function pvFileRow(zipName, node, stage, listEl) {
    // node.name 只是文件名，接口要的是包内完整路径；单独做一份引用，显示仍然用短名
    var ref = { name: node.path || node.name, display: node.name, kind: node.kind, size: node.size };
    var wrap = document.createElement("div");
    wrap.className = "pv-item-wrap";
    var b = document.createElement("button");
    b.type = "button";
    b.className = "pv-item";
    b.innerHTML =
      '<span class="pv-kind">' + pvKindLabel(node.kind) + "</span>" +
      '<span class="pv-name">' + pvEscape(node.name) + "</span>" +
      '<span class="pv-size">' + fmtBytes(node.size) + "</span>";
    b.addEventListener("click", function () {
      var all = listEl.querySelectorAll(".pv-item");
      for (var i = 0; i < all.length; i++) all[i].classList.remove("is-active");
      b.classList.add("is-active");
      renderPreview(zipName, ref, stage);
    });
    var dbtn = document.createElement("button");
    dbtn.type = "button";
    dbtn.className = "pv-item-dl";
    dbtn.title = "单独下载这个文件（不用整包）";
    dbtn.setAttribute("aria-label", "下载 " + node.name);
    dbtn.textContent = "⬇";
    dbtn.addEventListener("click", function (ev) {
      ev.stopPropagation();
      pvDownloadEntry(zipName, ref, dbtn);
    });
    var lbtn = document.createElement("button");
    lbtn.type = "button";
    lbtn.className = "pv-item-dl";
    lbtn.title = "复制这个文件的多线程直链（粘进「多线程下载器」，30 分钟有效）";
    lbtn.setAttribute("aria-label", "复制多线程直链 " + node.name);
    lbtn.textContent = "⛓";
    lbtn.addEventListener("click", function (ev) {
      ev.stopPropagation();
      pvCopyEntryLink(zipName, ref, lbtn);
    });
    wrap.appendChild(b);
    wrap.appendChild(dbtn);
    wrap.appendChild(lbtn);
    return wrap;
  }

  function pvTree(zipName, node, stage, listEl, depth) {
    node.children.forEach(function (c) {
      if (c.type === "dir") {
        var box = document.createElement("div");
        box.className = "pv-dir";
        var head = document.createElement("button");
        head.type = "button";
        head.className = "pv-dir-head";
        head.innerHTML =
          '<span class="pv-caret">' + (depth < 1 ? "▾" : "▸") + "</span>" +
          '<span class="pv-dir-icon">📁</span>' +
          '<span class="pv-dir-name">' + pvEscape(c.name) + "</span>" +
          '<span class="pv-dir-meta">' + c.count + " 个 · " + fmtBytes(c.size) + "</span>";
        var kids = document.createElement("div");
        kids.className = "pv-dir-kids";
        kids.hidden = depth >= 1;
        pvTree(zipName, c, stage, kids, depth + 1);
        head.addEventListener("click", function () {
          kids.hidden = !kids.hidden;
          var caret = head.querySelector(".pv-caret");
          if (caret) caret.textContent = kids.hidden ? "▸" : "▾";
        });
        box.appendChild(head);
        box.appendChild(kids);
        listEl.appendChild(box);
      } else {
        listEl.appendChild(pvFileRow(zipName, c, stage, listEl));
      }
    });
  }

  async function openPreview(item) {
    closePreview();
    var overlay = document.createElement("div");
    overlay.className = "pv-overlay";
    overlay.innerHTML =
      '<div class="pv-panel">' +
        '<div class="pv-head"><strong>' + pvEscape(item.name) + "</strong>" +
          '<button class="pv-dl-now" type="button" hidden>⬇ 下载选中文件</button>' +
          '<button class="pv-close" type="button" aria-label="关闭">✕</button></div>' +
        '<div class="pv-body">' +
          '<div class="pv-list"><p class="key-meta">读取中…</p></div>' +
          '<div class="pv-stage"><div class="pv-note">左边选一个文件</div></div>' +
        "</div>" +
      "</div>";
    document.body.appendChild(overlay);

    overlay.addEventListener("click", function (e) {
      if (e.target === overlay) closePreview();
    });
    overlay.querySelector(".pv-close").addEventListener("click", closePreview);
    pvEscHandler = function (e) { if (e.key === "Escape") closePreview(); };
    document.addEventListener("keydown", pvEscHandler);

    var listEl = overlay.querySelector(".pv-list");
    var stage = overlay.querySelector(".pv-stage");
    var dlNow = overlay.querySelector(".pv-dl-now");
    pvCtx = { zipName: item.name, entry: null, btn: dlNow };
    dlNow.addEventListener("click", function () {
      pvDownloadEntry(pvCtx.zipName, pvCtx.entry, dlNow);
    });

    try {
      var r = await fetch("/api/zip-list?name=" + encodeURIComponent(item.name), { cache: "no-store" });
      if (r.status === 401) {
        closePreview();
        showGate("访问会话已过期，请重新输入访问密钥");
        return;
      }
      var d = await r.json();
      if (!overlay.isConnected) return;   // 等列表的功夫浮层已经关掉：别再往下画列表、发预览请求
      if (!d || !d.ok) throw new Error((d && d.error) || "读取失败");
      var entries = d.entries || [];
      if (!entries.length) {
        listEl.innerHTML = '<p class="key-meta">这个压缩包是空的</p>';
        return;
      }

      function buildList() {
        listEl.innerHTML = "";
        listEl.dataset.picked = "";
        if (d.encrypted && !pvPid[item.name]) {
          pvLockPanel(listEl, item.name, function () {
            stage.innerHTML = '<div class="pv-note">密码对了，正在列出文件…</div>';
            buildList();
          });
          return;
        }
        if (d.tree && d.tree.children && d.tree.children.length) {
          pvTree(item.name, d.tree, stage, listEl, 0);
        }
        // 自动挑第一个能预览的文件
        var firstBtn = null;
        var all = listEl.querySelectorAll(".pv-item");
        for (var i = 0; i < all.length; i++) {
          if (all[i].querySelector(".pv-name")) { firstBtn = all[i]; break; }
        }
        if (firstBtn) {
          firstBtn.classList.add("is-active");
          var nm = firstBtn.querySelector(".pv-name").textContent;
          var found = null;
          (d.entries || []).forEach(function (e) { if (!found && e.name === nm) found = e; });
          if (found) renderPreview(item.name, found, stage);
        }
        if (d.truncated) {
          var tip = document.createElement("p");
          tip.className = "key-meta";
          tip.textContent = "文件太多，这里只列到 " + entries.length + " 个（共 " + d.total + " 个）";
          listEl.appendChild(tip);
        }
      }

      buildList();
    } catch (err) {
      listEl.innerHTML = '<p class="key-meta">' + pvEscape(err.message || "读取失败") + "</p>";
    }
  }
  function buildRow(item, index) {
    var isFolder = item.kind === "folder";
    var row = document.createElement("article");
    row.className = "zip-row";
    row.style.animationDelay = Math.min(index * 26, 260) + "ms";
    row.innerHTML =
      '<span class="zip-icon' +
      (isFolder ? " is-folder" : "") +
      '">' +
      svgUse(isFolder ? "folder" : "file") +
      "</span>" +
      '<div class="zip-main">' +
      '<strong class="zip-name"></strong>' +
      '<div class="zip-meta"></div>' +
      "</div>" +
      '<div class="zip-actions">' +
      '<a class="btn-download" download>' +
      svgUse("download") +
      "<span>下载</span></a>" +
      '<button class="btn-download btn-preview" type="button" title="不用下载，直接在网页里看内容">' +
      "<span>预览</span></button>" +
      '<button class="btn-download btn-multi" type="button" title="生成多线程下载直链（30 分钟有效），复制后粘进「多线程下载器」">' +
      "<span>多线程</span></button>" +
      '<button class="icon-btn danger" type="button" title="删除">' +
      svgUse("trash") +
      "</button>" +
      "</div>";

    row.querySelector(".zip-name").textContent = item.name;
    var parts = [isFolder ? "文件夹" : "文件包"];
    if (item.file_count !== null && item.file_count !== undefined) {
      parts.push(item.file_count + " 个文件");
    }
    parts.push(fmtBytes(item.size));
    if (item.total_bytes) parts.push("原始 " + fmtBytes(item.total_bytes));
    parts.push(fmtTime(item.mtime));
    row.querySelector(".zip-meta").textContent = parts.join("  ·  ");

    var link = row.querySelector(".btn-download");
    var url = "/download/" + encodeURIComponent(item.name);
    link.href = url;
    link.setAttribute("download", item.name);
    link.title = "下载 " + item.name;

    var del = row.querySelector(".icon-btn");
    del.setAttribute("aria-label", "删除 " + item.name);
    del.addEventListener("click", function () {
      deleteItem(item, row);
    });

    var pv = row.querySelector(".btn-preview");
    if (pv) {
      // .7z / .rar 这类原样保存的压缩包没法在线列目录，干脆不给「预览」按钮
      if (item.previewable === false) {
        pv.parentNode.removeChild(pv);
      } else {
        pv.addEventListener("click", function () { openPreview(item); });
      }
    }

    var multi = row.querySelector(".btn-multi");
    if (multi) {
      multi.addEventListener("click", async function () {
        if (multi.disabled) return;
        multi.disabled = true;
        try {
          var r = await fetch("/api/dl-link?name=" + encodeURIComponent(item.name), { cache: "no-store" });
          if (r.status === 401) {
            showGate("访问会话已过期，请重新输入访问密钥");
            return;
          }
          var j = await r.json();
          if (!j || !j.ok) throw new Error((j && j.error) || "生成链接失败");
          var abs = location.origin + j.url;
          var copied = await copyText(abs);
          if (copied) {
            showToast("已复制直链 → 打开「多线程下载器」粘贴即可（30 分钟内有效）", "ok", 5200);
          } else {
            window.prompt("复制下面这条链接，粘进「多线程下载器」：", abs);
          }
        } catch (err) {
          showToast(err.message || "生成链接失败", "err", 4000);
        } finally {
          multi.disabled = false;
        }
      });
    }
    return row;
  }

  // 列表请求的序号：并发的两次 loadList 里，旧的那份响应回来就直接丢掉，别覆盖新数据
  var listSeq = 0;

  async function loadList(quiet) {
    var seq = ++listSeq;
    try {
      var res = await fetch("/api/list", { cache: "no-store" });
      if (res.status === 401) {
        showGate("访问会话已过期，请重新输入访问密钥");
        return;
      }
      if (res.status === 403) {
        var j = await res.json().catch(function () { return null; });
        if (j && j.code === "blacklisted") {
          showGate(j.error || "此设备已被封禁");
          if (gate.input) { gate.input.disabled = true; if (gate.btn) gate.btn.disabled = true; }
          return;
        }
      }
      if (!res.ok) throw new Error("HTTP " + res.status);
      var data = await res.json();
      if (!data.ok) throw new Error(data.error || "读取列表失败");
      if (seq !== listSeq) return;   // 这期间又刷新过一次：旧响应作废
      state.list = Array.isArray(data.items) ? data.items : [];
      renderList();
      updateHomeStats();
    } catch (err) {
      if (seq !== listSeq) return;   // 旧请求的报错也别盖掉新请求的结果
      if (!quiet) showToast("读取列表失败：" + err.message, "error");
      if (!state.list.length) renderList();
    }
  }

  async function deleteItem(item, row) {
    if (state.uploading) return;
    var ans = await askDeleteKey(item.name);
    if (!ans) return;
    var key = String(ans.key || "").trim();
    if (!/^[0-9]{6}$/.test(key)) {
      showToast("删除密钥是 6 位数字，请向管理员索取", "error");
      return;
    }
    row.classList.add("is-removing");
    try {
      var st = await fetchKeyWindow();
      if (!st) throw new Error("无法获取服务器时间窗口，请刷新后重试");
      var hash = sha256Hex(key + ":" + st.window);
      var res = await fetch("/api/delete", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ name: item.name, key_hash: hash, window: st.window }),
      });
      var data = null;
      try {
        data = await res.json();
      } catch (err) {
        data = null;
      }
      if (!res.ok || !data || !data.ok) {
        throw new Error((data && data.error) || "删除失败");
      }
      showToast("已删除 " + item.name, "success");
      await loadList(true);
    } catch (err) {
      row.classList.remove("is-removing");
      showToast(err.message || "删除失败", "error");
    }
  }

  /* ------------------------------------------------------------------------
     选择文件 / 文件夹
     ------------------------------------------------------------------------ */
  function syncKindUI() {
    $$(".tab").forEach(function (tab) {
      var active = tab.getAttribute("data-kind") === state.kind;
      tab.classList.toggle("is-active", active);
      tab.setAttribute("aria-selected", String(active));
    });
    updateDropzoneCopy(state.items.length > 0);
  }

  function updateDropzoneCopy(hasSelection) {
    var copy = KIND_COPY[state.kind];
    els.dropTitle.textContent = hasSelection ? "已选好内容 · 点击可重新选择" : copy.title;
    els.dropSub.textContent = copy.sub;
    els.dropzone.setAttribute("aria-label", copy.aria);
    els.dropzone.classList.toggle("has-selection", hasSelection);
  }

  function showSelection() {
    var count = state.items.length;
    var folder = state.kind === "folder";
    els.selection.hidden = false;
    els.selectionIcon.innerHTML = svgUse(folder ? "folder" : "file");

    if (folder) {
      var roots = {};
      state.items.forEach(function (item) {
        roots[item.path.split("/")[0]] = true;
      });
      var keys = Object.keys(roots);
      els.selectionName.textContent = keys.length === 1 ? keys[0] : count + " 个文件";
      els.selectionMeta.textContent = count + " 个文件 · " + fmtBytes(state.totalBytes) + " · 文件夹";
    } else if (count === 1) {
      els.selectionName.textContent = state.items[0].path.split("/").pop();
      els.selectionMeta.textContent = fmtBytes(state.totalBytes) + " · 文件";
    } else {
      els.selectionName.textContent = count + " 个文件";
      els.selectionMeta.textContent = fmtBytes(state.totalBytes) + " · 多文件打包";
    }
    els.selectionName.title = state.items
      .slice(0, 15)
      .map(function (item) {
        return item.path;
      })
      .join("\n");
  }

  function acceptItems(items, dirs, forcedKind) {
    if (state.uploading) return;
    items = (items || []).filter(function (item) {
      return item && item.file;
    });
    if (!items.length) {
      showToast("没有可上传的文件", "error");
      return;
    }
    items.forEach(function (item) {
      item.path = normPath(item.path || item.file.name);
      if (!item.path) item.path = item.file.name;
    });
    dirs = (dirs || []).map(normPath).filter(Boolean);

    var kind = forcedKind;
    if (kind !== "folder" && kind !== "files") {
      kind = dirs.length || items.some(function (item) { return item.path.indexOf("/") !== -1; })
        ? "folder"
        : "files";
    }
    if (kind === "files") {
      dirs = [];
      items.forEach(function (item) {
        item.path = item.path.split("/").pop();
      });
    }

    state.kind = kind;
    state.items = items;
    state.dirs = dirs;
    state.totalBytes = items.reduce(function (sum, item) {
      return sum + (item.file.size || 0);
    }, 0);
    state.phase = "idle";

    els.progressCard.hidden = true;
    els.progressCard.classList.remove("is-error", "is-indeterminate");
    els.resultCard.hidden = true;
    syncKindUI();
    showSelection();
    els.renameInput.value = defaultName(kind, items);
    updateNameUI();
    els.renameInput.focus();
    els.renameInput.select();
    updateUploadButton();
  }

  function resetSelection() {
    state.items = [];
    state.dirs = [];
    state.totalBytes = 0;
    els.selection.hidden = true;
    els.renameInput.value = "";
    els.renameSuffix.textContent = ".zip";
    els.nameError.hidden = true;
    els.renameHint.textContent = "给它起一个容易记住的名字。";
    els.selectionIcon.innerHTML = svgUse("file");
    updateDropzoneCopy(false);
    els.dropzone.classList.remove("is-dragover");
    updateUploadButton();
  }

  async function readAllDirectoryEntries(reader) {
    var output = [];
    while (true) {
      var batch = await new Promise(function (resolve) {
        reader.readEntries(
          function (entries) { resolve(entries); },
          function () { resolve([]); }
        );
      });
      if (!batch.length) break;
      output = output.concat(Array.prototype.slice.call(batch));
    }
    return output;
  }

  async function walkEntry(entry, prefix, items, dirs) {
    if (!entry) return;
    if (entry.isFile) {
      try {
        var file = await new Promise(function (resolve, reject) {
          entry.file(resolve, reject);
        });
        items.push({ file: file, path: prefix ? prefix + "/" + entry.name : entry.name });
      } catch (err) {
        /* 单个文件读取失败时跳过 */
      }
      return;
    }
    if (entry.isDirectory) {
      var dirPath = prefix ? prefix + "/" + entry.name : entry.name;
      var children = [];
      if (entry.createReader) {
        children = await readAllDirectoryEntries(entry.createReader());
      }
      if (!children.length) {
        dirs.push(dirPath);
      }
      for (var i = 0; i < children.length; i++) {
        await walkEntry(children[i], dirPath, items, dirs);
      }
    }
  }

  async function collectDrop(dataTransfer) {
    if (!dataTransfer) return null;
    var entries = [];
    if (dataTransfer.items && dataTransfer.items.length) {
      Array.prototype.forEach.call(dataTransfer.items, function (item) {
        if (item.kind !== "file") return;
        var entry = item.webkitGetAsEntry ? item.webkitGetAsEntry() : null;
        if (entry) entries.push(entry);
      });
    }
    if (entries.length) {
      var items = [];
      var dirs = [];
      for (var i = 0; i < entries.length; i++) {
        await walkEntry(entries[i], "", items, dirs);
      }
      if (items.length) {
        var kind = dirs.length || items.some(function (item) { return item.path.indexOf("/") !== -1; })
          ? "folder"
          : "files";
        return { items: items, dirs: dirs, kind: kind };
      }
    }
    var files = Array.prototype.slice.call(dataTransfer.files || []);
    if (files.length) {
      return {
        items: files.map(function (file) { return { file: file, path: file.name }; }),
        dirs: [],
        kind: "files",
      };
    }
    return null;
  }

  /* ------------------------------------------------------------------------
     重命名 / 上传
     ------------------------------------------------------------------------ */
  function nameForSubmit() {
    return els.renameInput.value.trim().replace(/\.zip$/i, "").trim();
  }

  function getNameError() {
    var raw = els.renameInput.value.trim();
    if (!raw) return "请给它起一个名字";
    var base = raw.replace(/\.zip$/i, "").trim();
    if (!base) return "名称不能是空的";
    if (/[<>:"/\\|?*\u0000-\u001f]/.test(base)) {
      return '名称不能包含 < > : " / \\ | ? * 等特殊字符';
    }
    if (/[. ]$/.test(base)) return "名称不能以空格或英文句号结尾";
    if (base.length > 120) return "名称不能超过 120 个字符";
    return "";
  }

  function updateUploadButton() {
    var invalid = !!getNameError();
    els.uploadBtn.disabled = state.uploading || !state.items.length || invalid;
  }

  function updateNameHint() {
    var name = nameForSubmit() || "…";
    if (state.kind === "folder") {
      els.renameHint.textContent =
        "压缩包内会保留文件夹结构，顶层文件夹将改名为「" + name + "」。";
    } else if (state.items.length === 1) {
      var ext = extOf(state.items[0].path);
      els.renameHint.textContent = ext
        ? "文件会在 ZIP 内改名为该名称，并保留 " + ext + " 扩展名。"
        : "文件会在 ZIP 内改名为该名称。";
    } else {
      els.renameHint.textContent = "该名称用于 ZIP 压缩包，包内文件名保持不变。";
    }
  }

  function updateNameUI() {
    var raw = els.renameInput.value.trim();
    els.renameSuffix.textContent = /\.zip$/i.test(raw) ? "" : ".zip";
    updateNameHint();
    var error = getNameError();
    els.nameError.textContent = error;
    els.nameError.hidden = !error;
    els.renameInput.parentNode.classList.toggle("is-invalid", !!error);
    updateUploadButton();
  }

  function setBusy(busy) {
    state.uploading = busy;
    $$(".tab").forEach(function (tab) {
      tab.disabled = busy;
    });
    els.fileInput.disabled = busy;
    els.folderInput.disabled = busy;
    els.renameInput.disabled = busy;
    els.clearSelection.disabled = busy;
    els.dropzone.classList.toggle("is-disabled", busy);
    els.dropzone.setAttribute("aria-disabled", String(busy));
    updateUploadButton();
  }

  function updateProgress(title, percent, detail) {
    els.progressCard.hidden = false;
    els.progressCard.classList.remove("is-error");
    els.progressCard.classList.toggle("is-indeterminate", percent < 0);
    els.progressTitle.textContent = title;
    els.progressPercent.textContent = percent < 0 ? "打包中" : Math.max(0, Math.min(100, Math.round(percent))) + "%";
    els.progressBar.style.width = (percent < 0 ? 100 : Math.max(0, Math.min(100, percent))) + "%";
    if (detail !== undefined) els.progressDetail.textContent = detail;
  }

  function stopPolling() {
    if (state.pollTimer) {
      window.clearInterval(state.pollTimer);
      state.pollTimer = null;
    }
  }

  function startPolling(token) {
    stopPolling();
    state.pollTimer = window.setInterval(async function () {
      if (!state.uploading || state.token !== token || state.phase !== "packing") return;
      try {
        var res = await fetch("/api/upload/status?token=" + encodeURIComponent(token), { cache: "no-store" });
        if (!res.ok) return;
        var data = await res.json();
        if (!data.ok || !state.uploading || state.token !== token || state.phase !== "packing") return;
        if (data.phase === "packing") {
          var percent = typeof data.percent === "number" ? data.percent : -1;
          updateProgress(
            "服务器正在打包…",
            percent >= 0 ? percent : -1,
            percent >= 0
              ? "正在压缩 " + percent + "% · 完成后自动出现在下载列表"
              : "正在压缩文件，请稍候…"
          );
        }
      } catch (err) {
        /* 轮询失败不影响上传请求本身 */
      }
    }, 700);
  }

  function finishUpload(data) {
    stopPolling();
    setBusy(false);
    state.phase = "done";
    state.token = null;
    els.progressCard.hidden = true;
    els.progressCard.classList.remove("is-error", "is-indeterminate");
    els.resultCard.hidden = false;
    els.resultName.textContent = data.name + " · " + fmtBytes(data.size);
    var url = "/download/" + encodeURIComponent(data.name);
    els.resultDownload.href = url;
    els.resultDownload.setAttribute("download", data.name);
    var keepResult = true;
    resetSelection();
    if (keepResult) els.resultCard.hidden = false;
    els.resultCard.scrollIntoView({ behavior: "smooth", block: "nearest" });
    showToast("打包完成：" + data.name, "success", 4600);
    loadList(true);
  }

  function failUpload(message) {
    stopPolling();
    setBusy(false);
    state.phase = "error";
    state.token = null;
    els.progressCard.hidden = false;
    els.progressCard.classList.remove("is-indeterminate");
    els.progressCard.classList.add("is-error");
    els.progressTitle.textContent = "上传失败";
    els.progressPercent.textContent = "!";
    els.progressBar.style.width = "100%";
    els.progressDetail.textContent = message;
    showToast(message, "error", 5200);
  }

  function startUpload() {
    if (state.uploading || !state.items.length) return;
    var name = nameForSubmit();
    if (!name || getNameError()) {
      updateNameUI();
      els.renameInput.focus();
      return;
    }

    state.uploading = true;
    state.phase = "uploading";
    setBusy(true);
    els.resultCard.hidden = true;
    els.progressCard.hidden = false;
    els.progressCard.classList.remove("is-error");
    updateProgress("准备上传…", 0, "正在连接服务器…");

    var token = makeToken();
    state.token = token;
    var form = new FormData();
    form.append("token", token);
    form.append("name", name);
    form.append("kind", state.kind);
    form.append(
      "manifest",
      JSON.stringify(
        state.items.map(function (item) {
          return { path: item.path, size: item.file.size };
        })
      )
    );
    form.append("dirs", JSON.stringify(state.dirs));
    state.items.forEach(function (item) {
      form.append("files", item.file, item.file.name);
    });

    var xhr = new XMLHttpRequest();
    xhr.open("POST", "/api/upload");
    xhr.upload.onprogress = function (event) {
      if (!event.lengthComputable) return;
      if (state.phase === "packing") return;
      var percent = Math.min(100, (event.loaded / event.total) * 100);
      updateProgress(
        percent >= 100 ? "等待服务器接收…" : "正在上传…",
        Math.min(99, percent),
        fmtBytes(event.loaded) + " / " + fmtBytes(event.total)
      );
    };
    xhr.upload.onload = function () {
      if (!state.uploading) return;
      state.phase = "packing";
      updateProgress("服务器正在打包…", -1, "文件已送达，正在生成 ZIP");
    };
    xhr.onload = function () {
      if (!state.uploading) return;
      var data = null;
      try {
        data = JSON.parse(xhr.responseText);
      } catch (err) {
        data = null;
      }
      if (xhr.status >= 200 && xhr.status < 300 && data && data.ok) {
        finishUpload(data);
      } else {
        failUpload((data && data.error) || "上传失败（HTTP " + xhr.status + "）");
      }
    };
    xhr.onerror = function () {
      if (state.uploading) failUpload("无法连接服务器，请确认服务仍在运行。");
    };
    xhr.onabort = function () {
      if (state.uploading) failUpload("上传已取消。");
    };
    xhr.send(form);
    startPolling(token);
  }

  /* ------------------------------------------------------------------------
     事件绑定
     ------------------------------------------------------------------------ */
  els.dropzone.addEventListener("click", function () {
    if (state.uploading) return;
    (state.kind === "folder" ? els.folderInput : els.fileInput).click();
  });
  els.dropzone.addEventListener("keydown", function (event) {
    if (event.key === "Enter" || event.key === " ") {
      event.preventDefault();
      if (!state.uploading) {
        (state.kind === "folder" ? els.folderInput : els.fileInput).click();
      }
    }
  });

  var dragDepth = 0;
  els.dropzone.addEventListener("dragenter", function (event) {
    if (state.uploading) return;
    event.preventDefault();
    dragDepth++;
    els.dropzone.classList.add("is-dragover");
  });
  els.dropzone.addEventListener("dragover", function (event) {
    event.preventDefault();
    if (event.dataTransfer) event.dataTransfer.dropEffect = "copy";
  });
  els.dropzone.addEventListener("dragleave", function (event) {
    event.preventDefault();
    dragDepth = Math.max(0, dragDepth - 1);
    if (dragDepth === 0) els.dropzone.classList.remove("is-dragover");
  });
  els.dropzone.addEventListener("drop", async function (event) {
    event.preventDefault();
    dragDepth = 0;
    els.dropzone.classList.remove("is-dragover");
    if (state.uploading) return;
    var result = await collectDrop(event.dataTransfer);
    if (result) acceptItems(result.items, result.dirs, result.kind);
  });
  window.addEventListener("dragover", function (event) {
    if (!els.dropzone.contains(event.target)) event.preventDefault();
  });
  window.addEventListener("drop", function (event) {
    if (!els.dropzone.contains(event.target)) event.preventDefault();
  });

  els.fileInput.addEventListener("change", function () {
    var files = Array.prototype.slice.call(els.fileInput.files || []);
    els.fileInput.value = "";
    if (!files.length) return;
    acceptItems(
      files.map(function (file) {
        return { file: file, path: file.name };
      }),
      [],
      "files"
    );
  });

  els.folderInput.addEventListener("change", function () {
    var files = Array.prototype.slice.call(els.folderInput.files || []);
    els.folderInput.value = "";
    if (!files.length) return;
    acceptItems(
      files.map(function (file) {
        return { file: file, path: (file.webkitRelativePath || file.name) };
      }),
      [],
      "folder"
    );
  });

  $$(".tab").forEach(function (tab) {
    tab.addEventListener("click", function () {
      if (state.uploading) return;
      var kind = tab.getAttribute("data-kind");
      if (kind === state.kind) return;
      state.kind = kind;
      state.items = [];
      state.dirs = [];
      state.totalBytes = 0;
      state.phase = "idle";
      resetSelection();
      els.selection.hidden = true;
      els.progressCard.hidden = true;
      els.resultCard.hidden = true;
      syncKindUI();
      els.fileInput.value = "";
      els.folderInput.value = "";
    });
  });

  els.renameInput.addEventListener("input", updateNameUI);
  els.renameInput.addEventListener("blur", function () {
    var raw = els.renameInput.value.trim().replace(/\.zip$/i, "").trim();
    if (raw && raw !== els.renameInput.value) {
      els.renameInput.value = raw;
    }
    updateNameUI();
  });
  els.renameInput.addEventListener("keydown", function (event) {
    if (event.key === "Enter") {
      event.preventDefault();
      startUpload();
    }
  });

  els.clearSelection.addEventListener("click", function () {
    if (state.uploading) return;
    resetSelection();
    els.progressCard.hidden = true;
    els.resultCard.hidden = true;
  });

  els.uploadBtn.addEventListener("click", startUpload);
  els.uploadAgain.addEventListener("click", function () {
    els.resultCard.hidden = true;
    els.progressCard.hidden = true;
    resetSelection();
    els.dropzone.scrollIntoView({ behavior: "smooth", block: "center" });
    els.dropzone.focus();
  });

  els.refreshBtn.addEventListener("click", async function () {
    if (els.refreshBtn.disabled) return;
    els.refreshBtn.classList.add("is-spinning");
    els.refreshBtn.disabled = true;
    await loadList();
    window.setTimeout(function () {
      els.refreshBtn.classList.remove("is-spinning");
      els.refreshBtn.disabled = false;
    }, 380);
  });

  els.searchInput.addEventListener("input", function () {
    state.query = els.searchInput.value.trim();
    renderList();
  });

  els.lanChip.addEventListener("click", handleLanChip);

  /* ------------------------------------------------------------------------
     启动
     ------------------------------------------------------------------------ */
  initBackground();
  (async function boot() {
    var ok = await ensureAccess();
    if (!ok) return;          // 等用户输入密钥，验证通过后再加载
    route();
    loadInfo();
    loadList();
  })();
})();
