// フレンド: 自分の「受け取り箱」につないで、申請・承認・招待をやりとりする。
// オンラインかどうか・どの部屋にいるかは送らない。招待はアプリを開いているときだけ届く。
(() => {
  const { ui } = SO;
  const R = SO.room;
  let ws = null, timer = null, retry = 0;
  const listeners = [];
  const F = SO.friends = {
    ready: false,
    friends: [], incoming: [], sent: [],
    profiles: {}, // フレンドの色と写真 { code: {name, color, photo} }
    // 表示用(名前・色・写真)
    who(code, name) { const p = F.profiles[code]; return { name: p?.name || name, color: p?.color || undefined, photo: p?.photo || null }; },
    onChange(f) { listeners.push(f); },
    send(m) { if (ws?.readyState === 1) { ws.send(JSON.stringify(m)); return true; } ui.toast("フレンドのサーバーにつながっていません。少し待ってからもう一度試してください"); return false; },
    request(code) { return F.send({ t: "request", code }); },
    accept(code) { return F.send({ t: "accept", code }); },
    decline(code) { return F.send({ t: "decline", code }); },
    cancel(code) { return F.send({ t: "cancel", code }); },
    remove(code) { return F.send({ t: "remove", code }); },
    invite(code, room) { return F.send({ t: "invite", code, room }); },
    // フレンド機能のデータ(サーバーの受け取り箱)を全部消す。フレンドの一覧からも外れ、フレンドコードは新しくなる
    deleteMyData() { return F.send({ t: "deleteMe" }); },
    hello() { const p = SO.profile.get(); if (ws?.readyState === 1 && p) ws.send(JSON.stringify({ t: "hello", secret: SO.identity.get().secret, name: p.name, color: p.color, photo: p.photo || undefined })); },
  };
  const emit = () => listeners.forEach((f) => f());
  const params = new URLSearchParams(location.search);
  const log = (m) => { try { window.chrome?.webview?.postMessage(m); } catch {} };

  function connect() {
    clearTimeout(timer);
    if (!SO.profile.get()) return; // プロフィールを作るまではつながない
    const id = SO.identity.get();
    const sock = new WebSocket(`${SO.SERVER}/users/${id.code}/ws`);
    ws = sock;
    sock.onopen = () => { retry = 0; F.hello(); };
    sock.onmessage = (e) => {
      if (sock !== ws || e.data === "ka") return;
      const m = JSON.parse(e.data);
      if (m.t === "friends") {
        F.friends = m.friends; F.incoming = m.incoming; F.sent = m.sent; F.ready = true;
        log(`FRIEND me=${SO.identity.get().code} friends=${m.friends.length} incoming=${m.incoming.length}`);
        if (params.get("testaccept") === "1") m.incoming.forEach((f) => F.accept(f.code)); // 自動テスト用
        emit();
      } else if (m.t === "fprofile") {
        F.profiles[m.code] = { name: m.name, color: m.color, photo: m.photo };
        emit();
      } else if (m.t === "invite") {
        log(`INVITE from=${m.name} room=${m.room}`);
        onInvite(m);
        setTimeout(() => log(`INVITE toast="${SO.$("toast").textContent}" hidden=${SO.$("toast").hidden}`), 300);
      } else if (m.t === "ferror") {
        ui.toast(m.code === "too_many" ? "フレンドは200人までです" : "フレンドコードを確かめてください");
      }
    };
    sock.onclose = (e) => {
      if (sock !== ws) return;
      F.ready = false; emit();
      if (e.code === 4005) { SO.identity.renew(); timer = setTimeout(connect, 500); return; } // ごくまれなコードの重なり → 作り直す
      if (e.code === 4006) { // 消した → 新しいフレンドコードで作り直す
        SO.identity.renew(); F.friends = []; F.incoming = []; F.sent = []; F.profiles = {}; emit();
        ui.toast("フレンド機能のデータを削除しました。フレンドコードは新しくなりました", null, 6000);
        timer = setTimeout(connect, 500); return;
      }
      timer = setTimeout(connect, Math.min(30000, 2000 * 2 ** retry++));
    };
  }
  setInterval(() => { if (ws?.readyState === 1) ws.send("ka"); }, 25000);

  // 招待が届いた
  // 部屋の中にいるか(退出した後も R.code には前の部屋のコードが残るので、それだけでは判断しない)
  const inRoom = () => document.body.classList.contains("inRoom");

  function onInvite(m) {
    if (inRoom() && R.code === m.room) return; // もうその部屋にいる
    ui.toast(`${m.name} さんが部屋 ${m.room} に招待しています`, {
      label: "入る",
      onClick: async () => {
        if (inRoom()) {
          if (!(await ui.confirm(`今の部屋を出て、${m.name} さんの部屋に移りますか？`, "移る"))) return;
          R.leave();
        }
        R.enter(m.room);
      },
    }, 30000);
    SO.motion.ring(SO.$("toast"));
  }

  SO.profile.onChange(() => { if (ws?.readyState === 1) F.hello(); else connect(); });
  connect();
})();
