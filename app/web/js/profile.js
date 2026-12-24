// 自分のプロフィール・設定・見た動画の記録・フレンド用の身元(すべてこのPCにだけ保存)
window.SO = window.SO || {};

(() => {
  const params = new URLSearchParams(location.search);
  SO.SERVER = params.get("server") || "ws://127.0.0.1:8787";
  // 利用規約・プライバシーポリシーのある場所(本番のサイト。アプリ内の仮想ドメインで開いているときも本番を見せる)
  SO.LEGAL_BASE = location.protocol === "https:" && location.hostname.endsWith(".workers.dev") ? location.origin : "https://sync-overlay-server.syncoverlay.workers.dev";
  SO.CODE_CHARS = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // 見間違えやすい 0/O, 1/I は使わない
  const load = (k, d) => { try { return JSON.parse(localStorage.getItem(k)) ?? d; } catch { return d; } };
  const save = (k, v) => localStorage.setItem(k, JSON.stringify(v));
  const randCode = (n) => { const a = new Uint32Array(n); crypto.getRandomValues(a); return Array.from(a, (x) => SO.CODE_CHARS[x % SO.CODE_CHARS.length]).join(""); };
  SO.randCode = randCode;

  // ---- プロフィール ----
  SO.COLORS = ["#C9BCFF", "#8FE3C8", "#FFD27A", "#FFB7C9", "#9FD0FF", "#F4B183"];
  const listeners = [];
  SO.profile = {
    get() {
      const p = load("profile", null);
      if (p) return p;
      // 以前の版で入れた名前があれば引き継ぐ
      const old = localStorage.getItem("name");
      return old ? { name: old, color: SO.COLORS[0], photo: null } : null;
    },
    set(p) { save("profile", p); listeners.forEach((f) => f(p)); },
    onChange(f) { listeners.push(f); },
  };
  // テストで名前を指定したとき
  if (params.get("name")) SO.profile.set({ ...(SO.profile.get() || { color: SO.COLORS[0], photo: null }), name: params.get("name") });

  // 画像ファイル → 元画像(長い辺640pxまで。位置や大きさを後で調整し直すために、このPCにだけ保存)
  SO.loadImage = (file) => new Promise((resolve, reject) => {
    const img = new Image();
    img.onload = () => {
      const k = Math.min(1, 640 / Math.max(img.width, img.height));
      const c = document.createElement("canvas");
      c.width = Math.round(img.width * k); c.height = Math.round(img.height * k);
      c.getContext("2d").drawImage(img, 0, 0, c.width, c.height);
      URL.revokeObjectURL(img.src);
      resolve(c.toDataURL("image/jpeg", 0.9));
    };
    img.onerror = reject;
    img.src = URL.createObjectURL(file);
  });
  // 元画像と切り抜き位置 → 96px のアイコン(部屋の人・フレンドに送るので軽くする)
  // crop: { x, y: 中心からのずれ(枠の大きさに対する割合), z: 拡大率(1 = 枠いっぱい) }
  SO.cropGeom = (img, size, crop) => {
    const sc = (size / Math.min(img.width, img.height)) * (crop?.z || 1);
    const w = img.width * sc, h = img.height * sc;
    return { w, h, x: (size - w) / 2 + (crop?.x || 0) * size, y: (size - h) / 2 + (crop?.y || 0) * size };
  };
  SO.renderIcon = (img, crop) => {
    const c = document.createElement("canvas");
    c.width = c.height = 96;
    const g = SO.cropGeom(img, 96, crop);
    c.getContext("2d").drawImage(img, g.x, g.y, g.w, g.h);
    let q = 0.85, url = c.toDataURL("image/jpeg", q);
    while (url.length > 14000 && q > 0.3) url = c.toDataURL("image/jpeg", (q -= 0.15));
    return url;
  };

  // アイコン(写真があれば写真、なければ色と頭文字)
  SO.avatarEl = (who, host = false, size = 0) => {
    const name = who?.name || "?";
    const showPhoto = who?.photo && (who.self || SO.settings.get().showPhotos);
    const e = SO.el("span", { class: "av" + (host ? " host" : ""), title: name + (host ? "（ホスト）" : ""),
      style: `background:${who?.color || SO.COLORS[0]}` + (size ? `;width:${size}px;height:${size}px;font-size:${Math.round(size * 0.42)}px` : "") },
      showPhoto ? SO.el("img", { src: who.photo, alt: "" }) : [...name][0]);
    return e;
  };

  // ---- 設定 ----
  const DEF = {
    volume: 70, defaultMode: "open", showPhotos: true,
    vrEnabled: true, vrWidth: 1.6, vrDistance: 1.5, vrHeight: -0.1, // VR表示: 横幅(m)・距離(m)・目の高さからのずれ(m)
  };
  const setListeners = [];
  SO.settings = {
    get() { return { ...DEF, ...load("settings", {}) }; },
    set(patch) { const v = { ...SO.settings.get(), ...patch }; save("settings", v); setListeners.forEach((f) => f(v)); },
    onChange(f) { setListeners.push(f); },
  };

  // ---- VR表示(デスクトップアプリの C# 側とやりとり) ----
  // 状態: unavailable(ブラウザ版) / disabled / waiting(SteamVR 待ち) / on / hidden(最小化中) / error
  const vrListeners = [];
  const post = (o) => { try { window.chrome?.webview?.postMessage(JSON.stringify({ cmd: "vr", ...o })); } catch {} };
  SO.vr = {
    status: { state: window.chrome?.webview ? "waiting" : "unavailable", message: "" },
    onChange(f) { vrListeners.push(f); },
    summon() { post({ op: "summon" }); },
    autoLaunch: null, // SteamVR と一緒に起動するか(C# 側の設定。null = まだ届いていない)
    setAutoLaunch(on) { post({ op: "autoLaunch", on: !!on }); },
    sendConfig() {
      const s = SO.settings.get();
      post({ op: "config", enabled: s.vrEnabled, width: s.vrWidth, distance: s.vrDistance, height: s.vrHeight });
    },
  };
  (window.app ||= {}).vrStatus = (st) => { SO.vr.status = st; vrListeners.forEach((f) => f(st)); };
  window.app.vrAutoLaunch = (r) => { SO.vr.autoLaunch = !!r.on; vrListeners.forEach((f) => f(SO.vr.status)); };
  post({ op: "getAutoLaunch" });

  // ---- 新しい版のお知らせ(C# 側が GitHub のリリースを確認する。古いアプリからは何も届かない) ----
  const upListeners = [];
  const postApp = (o) => { try { window.chrome?.webview?.postMessage(JSON.stringify({ cmd: "app", ...o })); } catch {} };
  SO.update = {
    info: null, // { check, current, version, url }。version があれば新しい版がある
    onChange(f) { upListeners.push(f); },
    setCheck(on) { postApp({ op: "updateCheck", on: !!on }); },
    progress: null, // アプリ内の更新の進み具合 { stage: download|verify|apply|restart|error, pct, message }
    install() { SO.update.progress = { stage: "download", pct: 0 }; upListeners.forEach((f) => f(SO.update.info)); postApp({ op: "install" }); },
  };
  window.app.update = (r) => { SO.update.info = r; upListeners.forEach((f) => f(r)); };
  window.app.updateProgress = (p) => { SO.update.progress = p; upListeners.forEach((f) => f(SO.update.info)); };
  postApp({ op: "getUpdate" });
  let vrTimer = 0, lastVr = "";
  setListeners.push((v) => {
    const key = [v.vrEnabled, v.vrWidth, v.vrDistance, v.vrHeight].join();
    if (key === lastVr) return;
    lastVr = key;
    clearTimeout(vrTimer);
    vrTimer = setTimeout(SO.vr.sendConfig, 120); // スライダーを動かしている間は送りすぎない
  });
  if (window.chrome?.webview) { lastVr = (({ vrEnabled: a, vrWidth: b, vrDistance: c, vrHeight: d }) => [a, b, c, d].join())(SO.settings.get()); SO.vr.sendConfig(); }

  // ---- 見た動画の記録(自分用) ----
  const MAX_WATCH = 300;
  const watchListeners = [];
  SO.watchlog = {
    all() { return load("watchlog", []); },
    add(e) {
      const list = SO.watchlog.all();
      if (list[0]?.videoId === e.videoId && list[0]?.room === e.room) return; // 同じ動画の連続は1件に
      list.unshift({ ...e, at: Date.now() });
      save("watchlog", list.slice(0, MAX_WATCH));
      watchListeners.forEach((f) => f());
    },
    clear() { save("watchlog", []); watchListeners.forEach((f) => f()); },
    onChange(f) { watchListeners.push(f); },
  };

  // ---- フレンド用の身元(フレンドコードは人に教えるもの、秘密の値は誰にも送らない※サーバーで本人確認にだけ使う) ----
  SO.identity = {
    get() {
      let id = load("identity", null);
      if (!id) { id = { code: randCode(8), secret: randCode(32) }; save("identity", id); }
      return id;
    },
    renew() { const id = { code: randCode(8), secret: randCode(32) }; save("identity", id); return id; },
  };
  SO.fmtCode = (c) => (c ? c.slice(0, 4) + "-" + c.slice(4) : "");
})();
