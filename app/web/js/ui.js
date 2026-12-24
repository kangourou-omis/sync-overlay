// 画面部品(ダイアログ・メニュー・お知らせ)
// VR内ではOS標準の alert/prompt/confirm がオーバーレイに映らないため、すべてページ内に出す。
window.SO = window.SO || {};

// スクリプトのエラーはアプリのログに残す
window.addEventListener("error", (e) => { try { window.chrome?.webview?.postMessage(`JSERROR ${e.message} @${e.filename?.split("/").pop()}:${e.lineno}`); } catch {} });
window.addEventListener("unhandledrejection", (e) => { try { window.chrome?.webview?.postMessage(`JSERROR (promise) ${e.reason}`); } catch {} });

SO.$ =(id) => document.getElementById(id);

// el("button", {class: "x", onclick: fn}, "テキスト", 子要素...)
SO.el = (tag, attrs = {}, ...children) => {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k.startsWith("on")) e.addEventListener(k.slice(2), v);
    else if (k === "class") e.className = v;
    else if (k === "style") e.style.cssText = v;
    else if (v === true) e.setAttribute(k, "");
    else e.setAttribute(k, v);
  }
  for (const c of children.flat()) if (c !== null && c !== undefined && c !== false) e.append(c.nodeType ? c : String(c));
  return e;
};

SO.ui = (() => {
  const back = () => SO.$("modalBack");
  const box = () => SO.$("modal");
  let closeCurrent = null;

  function open(content, onClose) {
    closeCurrent?.(undefined);
    box().replaceChildren(...content);
    back().hidden = false;
    return new Promise((resolve) => {
      closeCurrent = (v) => { closeCurrent = null; back().hidden = true; onClose?.(); resolve(v); };
    });
  }
  function close(v) { closeCurrent?.(v); }

  // 背景を押すと閉じる。押し始めも背景だったときだけ
  // (枠の中で文字を範囲選択しながら外で離すと、背景を押したことになって閉じてしまうため)
  document.addEventListener("DOMContentLoaded", () => {
    let downOnBack = false;
    back().addEventListener("pointerdown", (e) => { downOnBack = e.target === back(); });
    back().addEventListener("click", (e) => { if (e.target === back() && downOnBack) close(undefined); downOnBack = false; });
  });
  document.addEventListener("keydown", (e) => { if (e.key === "Escape") close(undefined); });

  return {
    close,
    // メニュー: items = [{label, onClick, danger, disabled}]
    menu(title, items) {
      const btns = items.filter(Boolean).map((it) =>
        SO.el("button", { class: it.danger ? "danger" : "", disabled: it.disabled, onclick: () => { close(); it.onClick(); } }, it.label));
      return open([SO.el("h3", {}, title), SO.el("div", { class: "menu" }, btns, SO.el("button", { class: "ghost", onclick: () => close() }, "閉じる"))]);
    },
    confirm(text, okLabel = "OK", danger = false) {
      return open([
        SO.el("p", { style: "margin:0" }, text),
        SO.el("div", { class: "btns" },
          SO.el("button", { onclick: () => close(false) }, "キャンセル"),
          SO.el("button", { class: danger ? "danger" : "primary", onclick: () => close(true) }, okLabel)),
      ]);
    },
    prompt(title, value = "", placeholder = "") {
      const input = SO.el("input", { value, placeholder, style: "width:100%" });
      input.addEventListener("keydown", (e) => { if (e.key === "Enter") close(input.value.trim()); });
      const p = open([
        SO.el("h3", {}, title), input,
        SO.el("div", { class: "btns" },
          SO.el("button", { onclick: () => close(null) }, "キャンセル"),
          SO.el("button", { class: "primary", onclick: () => close(input.value.trim()) }, "OK")),
      ]);
      setTimeout(() => input.focus(), 0);
      return p;
    },
    custom(nodes) { return open(nodes); },
    // お知らせ(action があれば「元に戻す」などのボタンを付ける)
    toast(text, action, ms = 6000) {
      const t = SO.$("toast");
      t.replaceChildren(SO.el("span", {}, text));
      if (action) t.append(SO.el("button", { class: "small primary", onclick: () => { t.hidden = true; action.onClick(); } }, action.label));
      t.hidden = false;
      clearTimeout(t._timer);
      t._timer = setTimeout(() => (t.hidden = true), ms);
    },
  };
})();

// 秒 → 3:41 / 1:02:03
SO.fmtDur = (sec) => {
  if (!sec || sec <= 0) return "--:--";
  sec = Math.round(sec);
  const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = sec % 60;
  return (h ? `${h}:${String(m).padStart(2, "0")}` : `${m}`) + `:${String(s).padStart(2, "0")}`;
};

// YouTube の URL から videoId と開始秒を取り出す
SO.parseYouTube = (input) => {
  const s = (input || "").trim();
  if (/^[A-Za-z0-9_-]{11}$/.test(s)) return { videoId: s, start: 0 };
  let u;
  try { u = new URL(s); } catch { return null; }
  const host = u.hostname.replace(/^www\.|^m\.|^music\./, "");
  let id = null;
  if (host === "youtu.be") id = u.pathname.slice(1, 12);
  else if (host === "youtube.com" || host === "youtube-nocookie.com") {
    id = u.searchParams.get("v");
    const m = u.pathname.match(/^\/(?:shorts|live|embed)\/([A-Za-z0-9_-]{11})/);
    if (!id && m) id = m[1];
  }
  if (!id || !/^[A-Za-z0-9_-]{11}$/.test(id)) return null;
  const t = u.searchParams.get("t") || u.searchParams.get("start") || "0";
  const tm = t.match(/^(?:(\d+)h)?(?:(\d+)m)?(?:(\d+)s?)?$/);
  const start = tm ? (+(tm[1] || 0)) * 3600 + (+(tm[2] || 0)) * 60 + (+(tm[3] || 0)) : 0;
  return { videoId: id, start };
};
