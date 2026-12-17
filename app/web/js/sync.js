// 同期の中核(接続・プレイヤー・ずれの補正)
//
// しくみ:
//  - サーバーが部屋の状態 {videoId, playing, pos, at(サーバー時刻), by(最後に操作した人)} を持つ。
//  - 各自はサーバーとの時刻差(offset)を測っておき、「今あるべき位置」= pos + (サーバー現在時刻 - at) を計算して合わせる。
//  - 操作できる人が自分のプレイヤーで再生・停止・シークすると、それをサーバーに送る。
//  - ずれの補正はシークだけで行う(YouTube の再生速度は 0.25 刻みでしか変えられないため)。
//
// YouTube 規約上の注意: 広告をスキップ・ブロックしない。プレイヤーの上に何も重ねない。
// 見えていない(最小化された)ときは再生しない。
window.SO = window.SO || {};

(() => {
  const $ = SO.$;
  const params = new URLSearchParams(location.search);
  const SERVER = SO.SERVER;
  const CODE_CHARS = SO.CODE_CHARS;

  const DRIFT_SEEK_SEC = 0.8;   // これ以上ずれたらシークで合わせる
  const SETTLE_SEC = 0.12;      // 動き出した直後にこれ以上ずれていたら合わせ直す(最大2回)
  const STEADY_SEC = 0.15;      // 再生中にこれ以上のずれが STEADY_TICKS 秒続いたら合わせ直す
  const STEADY_TICKS = 3;
  const USER_SEEK_SEC = 1.5;    // 自分の再生位置がこれ以上「飛んだ」ら、操作バーでシークしたとみなす
  const SEEK_COOLDOWN_MS = 3000;

  // ゲストができること(サーバーの GUEST_ALLOWED と同じ。ボタンの有効・無効の表示に使う)
  const GUEST_ALLOWED = {
    open: ["control", "playNow", "skip", "add", "move", "removeOwn"],
    host: ["add", "removeOwn"],
  };

  const log = (m) => { try { window.chrome?.webview?.postMessage(m); } catch {} };

  let clientId = localStorage.getItem("clientId");
  if (!clientId) {
    const a = new Uint8Array(12); crypto.getRandomValues(a);
    clientId = Array.from(a, (x) => x.toString(16).padStart(2, "0")).join("");
    localStorage.setItem("clientId", clientId);
  }

  // ---- 部屋の状態(画面側からも読む) ----
  const R = SO.room = {
    code: null, me: { id: null, role: "guest" }, mode: "open", locked: false,
    state: null, lists: { queue: [], history: [], canUndoClear: false }, members: [], icons: {},
    can(action) { return R.me.role === "host" || (GUEST_ALLOWED[R.mode] || []).includes(action); },
    isHost() { return R.me.role === "host"; },
    send(msg) { if (ws && ws.readyState === 1) ws.send(JSON.stringify(msg)); },
    on(ev, fn) { (handlers[ev] ||= []).push(fn); },
  };
  const handlers = {};
  const emit = (ev, ...a) => (handlers[ev] || []).forEach((fn) => fn(...a));

  let ws = null;
  let hostToken = null;
  let offset = 0;
  let bestRtt = Infinity;
  let player = null;
  let playerReady = false;
  let loadedVideoId = null;
  let failedVideoId = null; // 再生できなかった動画(埋め込み不可など)。合わせ直しを繰り返さない
  let suppressUntil = 0;
  let lastSeekAt = 0;
  let hidden = false;
  let reconnectTimer = null;
  let leaving = false;
  let rebasedSeq = -1;
  let endedSentSeq = -1;
  let prevTick = null;
  let seekLead = 0;
  let settling = false;
  let settleTries = 0;
  let steadyCount = 0;
  let creating = false;   // 「部屋をつくる」で入った
  let joined = false;     // この部屋に一度入れた(再接続のときは部屋を作り直してよい)
  let loadingAt = 0;      // 再生つきで動画を読み込んだ時刻(動き出したら 0 に戻す)

  const serverNow = () => Date.now() + offset;
  const expectedPos = () => { const s = R.state; return !s ? 0 : s.playing ? s.pos + (serverNow() - s.at) / 1000 : s.pos; };
  const isOrigin = () => R.state?.by && R.state.by === R.me.id;

  // ---- 通信 ----
  function connect() {
    clearTimeout(reconnectTimer);
    setConn("connecting");
    const sock = new WebSocket(`${SERVER}/rooms/${R.code}/ws`);
    ws = sock;
    // create: 「部屋をつくる」で入ったとき、または一度入れた部屋への再接続(全員の回線が一瞬切れて部屋が消えても作り直せるように)
    sock.onopen = () => {
      const p = SO.profile.get() || {};
      sock.send(JSON.stringify({ t: "hello", name: p.name, color: p.color, icon: p.photo || undefined, hostToken, clientId, create: creating || joined }));
    };
    sock.onmessage = (e) => {
      if (sock !== ws || e.data === "ka") return; // "ka" は生存確認の応答
      onMessage(JSON.parse(e.data));
    };
    sock.onclose = (e) => {
      log(`ws closed ${e.code} ${e.reason}`);
      if (sock !== ws || leaving) return; // 退出済み・部屋を移った後の古い接続
      if (e.code === 4000) return;        // 同じアプリの新しい接続に置き換えられた
      if (e.code === 4001) return backToLobby("この部屋からキックされました");
      if (e.code === 4003) return backToLobby("この部屋はロックされていて、新しく参加できません");
      if (e.code === 4004) {
        if (localStorage.getItem("lastRoom") === R.code) localStorage.removeItem("lastRoom");
        return backToLobby("この部屋は見つかりません。コードを確かめてください(全員が抜けた部屋は閉じます)");
      }
      setConn("lost");
      reconnectTimer = setTimeout(connect, 2000);
    };
  }

  function onMessage(m) {
    switch (m.t) {
      case "welcome":
        // 部屋をつくったとき、設定で「ホスト中心」を標準にしていればそうする
        if (creating && !joined && m.you.role === "host" && SO.settings.get().defaultMode === "host") setTimeout(() => R.send({ t: "setMode", mode: "host" }), 300);
        joined = true;
        localStorage.setItem("lastRoom", R.code);
        R.me = m.you;
        if (m.hostToken) saveHostToken(m.hostToken);
        offset = m.now - Date.now();
        bestRtt = Infinity;
        syncClock();
        setConn("ok");
        emit("role");
        log(`welcome role=${R.me.role}`);
        applyState(m.state);
        break;
      case "pong": {
        const rtt = Date.now() - m.c;
        if (rtt <= bestRtt) { bestRtt = rtt; offset = m.s - (m.c + rtt / 2); } // 往復が一番短いサンプルを信用
        break;
      }
      case "state": applyState(m.state); break;
      case "lists":
        R.lists = { queue: m.queue, history: m.history, canUndoClear: m.canUndoClear };
        emit("lists");
        break;
      case "members": R.members = m.members; emit("members"); break;
      case "icons": R.icons = { ...R.icons, ...m.icons }; emit("members"); break;
      case "role":
        R.me.role = m.role;
        if (m.hostToken) saveHostToken(m.hostToken);
        emit("role");
        SO.ui.toast(m.role === "host" ? "あなたがホストになりました" : "ホストではなくなりました");
        break;
      case "room": R.mode = m.mode; R.locked = m.locked; emit("role"); break;
      case "removed": emit("removed", m); break;
      case "error":
        log(`server error ${m.code} ${m.op || ""}`);
        if (m.code === "forbidden") { SO.ui.toast("この操作は今の設定ではホストだけができます"); enforce(true); }
        if (m.code === "bad_video") SO.ui.toast("この URL は使えません");
        if (m.code === "queue_full") SO.ui.toast("再生リストがいっぱいです(300件まで)");
        break;
    }
  }
  function saveHostToken(t) { hostToken = t; sessionStorage.setItem("hostToken:" + R.code, t); }
  function syncClock() { for (let i = 0; i < 6; i++) setTimeout(() => R.send({ t: "ping", c: Date.now() }), 150 * i); }

  // ---- プレイヤー ----
  window.onYouTubeIframeAPIReady = () => {
    player = new YT.Player("player", {
      width: "100%", height: "100%",
      playerVars: { origin: location.origin, playsinline: 1, rel: 0 },
      events: {
        onReady: () => {
          playerReady = true;
          if (params.get("mute") === "1") player.mute(); else player.setVolume(SO.settings.get().volume);
          log("player ready");
          if (R.state) applyState(R.state);
        },
        onStateChange: onPlayerState,
        onError: (e) => {
          log(`player error ${e.data}`);
          failedVideoId = loadedVideoId;
          // 101/150: 埋め込みが許可されていない動画(年齢制限なども含む)
          if (e.data === 101 || e.data === 150) {
            $("empty").hidden = false;
            $("empty").textContent = "この動画は埋め込みが許可されていないため、ここでは再生できません";
            SO.ui.toast("埋め込みできない動画でした。スキップしてください");
          }
        },
      },
    });
  };
  const tag = document.createElement("script");
  tag.src = "https://www.youtube.com/iframe_api";
  document.head.appendChild(tag);

  const PS = { UNSTARTED: -1, ENDED: 0, PLAYING: 1, PAUSED: 2, BUFFERING: 3, CUED: 5 };
  // シーク直後は位置の「飛び」を人の操作とみなさない
  const programmatic = (fn) => { suppressUntil = Date.now() + 1500; fn(); };

  // アプリ自身が出した「再生/停止」の命令を覚えておき、プレイヤーの変化がそれと違えば人の操作とみなす
  // (以前は「自分で動かしてから1.5秒は無視」だったため、その間に押された再生/停止を取りこぼしていた)
  let cmd = null;
  let playLead = 0.1;      // 停止から再生を始めるとき、動き出すまでにかかる時間の学習値(秒)
  let settleKind = "seek"; // 合わせ直しの対象: "seek" か "play"(停止からの再開)
  function command(op) {
    cmd = { op, at: Date.now() };
    if (op === "play") player.playVideo(); else player.pauseVideo();
  }
  const isMyCommand = (op) => cmd && cmd.op === op && Date.now() - cmd.at < 5000;
  const startSettling = (kind = "seek") => { settling = true; settleTries = 0; settleKind = kind; };

  // 自分の操作は、サーバーの返事を待たずに手元の部屋の状態へすぐ反映する
  // (返事が来る前の毎秒の確認で、元の状態に戻されてしまうのを防ぐ)
  function userAction(t, pos) {
    R.send({ t, pos });
    R.state = { ...R.state, playing: t === "play", idle: false, pos, at: serverNow(), by: R.me.id };
    rebasedSeq = R.state.seq; // 楽観的に反映した状態では送り直さない
    prevTick = null;
    log(`user ${t} at ${pos.toFixed(2)}`);
    emit("state");
  }

  function applyState(st) {
    R.state = st;
    emit("state");
    if (!st || !st.videoId) return;
    $("empty").hidden = true;
    if (!playerReady) return;
    const pos = expectedPos();
    if (loadedVideoId !== st.videoId) {
      loadedVideoId = st.videoId;
      failedVideoId = null;
      lastSeekAt = Date.now();
      prevTick = null;
      startSettling("seek");
      programmatic(() => {
        if (st.playing && !hidden) { cmd = { op: "play", at: Date.now() }; loadingAt = Date.now(); player.loadVideoById({ videoId: st.videoId, startSeconds: pos }); }
        else player.cueVideoById({ videoId: st.videoId, startSeconds: pos });
      });
      log(`load ${st.videoId} at ${pos.toFixed(2)} playing=${st.playing}`);
      return;
    }
    if (isOrigin() && st.playing && player.getPlayerState() === PS.PLAYING) maybeRebase();
    else enforce(true);
  }

  function maybeRebase() {
    if (!R.state || rebasedSeq === R.state.seq) return;
    const cur = player.getCurrentTime();
    if (Math.abs(cur - expectedPos()) > 0.15) {
      rebasedSeq = R.state.seq + 1;
      R.send({ t: "seek", pos: cur });
      log(`rebase -> ${cur.toFixed(2)}`);
    }
  }

  function reportEnded() {
    if (!R.state || endedSentSeq === R.state.seq) return;
    endedSentSeq = R.state.seq;
    R.send({ t: "ended", seq: R.state.seq, pos: player.getCurrentTime() });
    log("ended");
  }

  // 再生/停止の状態と位置を、部屋の状態に合わせる
  function enforce(force) {
    const s = R.state;
    if (!s || !s.videoId || !playerReady || loadedVideoId !== s.videoId || failedVideoId === s.videoId) return;
    const ps = player.getPlayerState();
    if (ps === PS.ENDED && s.playing) return reportEnded(); // 最後まで来た → 次の曲へ(サーバーが判断)
    const want = s.playing && !hidden;

    if (want && (ps === PS.PAUSED || ps === PS.CUED || ps === PS.UNSTARTED)) {
      // 停止からの再開: 動き出すまでの時間を見込んだ位置へ先にシークしてから再生する
      lastSeekAt = Date.now();
      startSettling("play");
      programmatic(() => { player.seekTo(expectedPos() + playLead, true); command("play"); });
      log(`resume at ${expectedPos().toFixed(2)} (+${playLead.toFixed(2)})`);
      return;
    }
    // (読み込み中は止めない: 人が再生を押した直後は一瞬「読み込み中」を通るため、ここで止めると再生を取り消してしまう。
    //  再生が始まった時点で onPlayerState が人の操作かどうかを判定する)
    if (!want && ps === PS.PLAYING) {
      command("pause");
      log("pause");
      return; // 止まりきってから(次の確認で)位置を合わせる
    }
    if (ps === PS.BUFFERING || ps === PS.ENDED) return;

    const drift = player.getCurrentTime() - expectedPos();
    if (!want) {
      // 停止中は細かく合わせる(シークしても止まったまま)。
      // ただし読み込み直後(CUED)にシークすると再生が始まってしまうので触らない
      if (ps === PS.PAUSED && Math.abs(drift) > 0.08) {
        programmatic(() => player.seekTo(expectedPos(), true));
        log(`paused align to ${expectedPos().toFixed(2)} (drift ${drift.toFixed(2)})`);
      }
      return;
    }
    const cooling = Date.now() - lastSeekAt < SEEK_COOLDOWN_MS;
    if ((force && Math.abs(drift) > 0.3) || (!cooling && Math.abs(drift) > DRIFT_SEEK_SEC)) {
      lastSeekAt = Date.now();
      startSettling("seek");
      programmatic(() => player.seekTo(expectedPos() + seekLead, true));
      log(`seek to ${expectedPos().toFixed(2)} (drift ${drift.toFixed(2)})`);
    }
  }

  function onPlayerState(e) {
    const s = R.state;
    // 部屋で何も再生していない(またはロビーにいる)のに、プレイヤーの再生ボタンで前の動画が動き出した → 止める
    // (自分だけ別の動画が流れて、みんなとずれて見えるのを防ぐ)
    if (!s?.videoId || !document.body.classList.contains("inRoom")) {
      if (e.data === PS.PLAYING || e.data === PS.BUFFERING) { log("stray play stopped"); player.stopVideo(); }
      return;
    }
    const cur = player.getCurrentTime();
    if (e.data === PS.PLAYING || e.data === PS.CUED) SO.meta.setDuration(s.videoId, player.getDuration());
    if (e.data === PS.ENDED && s.playing) return reportEnded();

    // 動き出した直後: ずれを測って待ち時間を学習し、大きければ1回だけ合わせ直す
    if (e.data === PS.PLAYING) loadingAt = 0;
    if (e.data === PS.PLAYING && s.playing) {
      if (isOrigin()) { maybeRebase(); settling = false; }
      else if (settling) {
        const d = cur - expectedPos();
        if (settleKind === "play") playLead = Math.min(1.5, Math.max(0, playLead - 0.7 * d));
        else seekLead = Math.min(2, Math.max(0, seekLead - 0.7 * d));
        if (Math.abs(d) > SETTLE_SEC && settleTries < 2) {
          settleTries++;
          settleKind = "seek";
          lastSeekAt = Date.now();
          programmatic(() => player.seekTo(expectedPos() + seekLead, true));
          log(`settle seek (drift ${d.toFixed(2)}, lead ${seekLead.toFixed(2)})`);
        } else {
          settling = false;
          log(`settled (drift ${d.toFixed(2)}, playLead ${playLead.toFixed(2)}, seekLead ${seekLead.toFixed(2)})`);
        }
      }
    }

    // ここから下は「人が操作バーで再生/停止した」かの判定
    if (hidden) return;
    if (e.data === PS.PLAYING) {
      if (isMyCommand("play")) { cmd = null; return; }    // 自分で出した命令の結果
      if (s.playing) return;
      if (!R.can("control")) return enforce(true);       // 操作できない人が押した場合は元に戻す
      userAction("play", cur);
    } else if (e.data === PS.PAUSED) {
      if (isMyCommand("pause")) { cmd = null; return; }
      // 次の動画を読み込んだ直後、プレイヤーは一瞬「一時停止」を通ることがある(人の操作ではない)。
      // 以前はこれを人の一時停止とみなして全員を止めていたため、自動で次の動画が始まらなかった
      if (loadingAt && Date.now() - loadingAt < 8000) { log("ignore pause while loading"); setTimeout(() => enforce(true), 300); return; }
      if (!s.playing) return;
      if (!R.can("control")) return enforce(true);
      userAction("pause", cur);
    }
  }

  // 毎秒: 操作バーでのシークの検出と、ずれの補正
  setInterval(() => {
    const s = R.state;
    if (!s?.videoId || !playerReady || loadedVideoId !== s.videoId) { emit("sync", null); prevTick = null; return; }
    const ps = player.getPlayerState();
    const cur = player.getCurrentTime();
    const now = Date.now();
    if (prevTick && now > suppressUntil && R.can("control") && ps !== PS.BUFFERING && prevTick.ps !== PS.BUFFERING && ps !== PS.ENDED) {
      const advanced = prevTick.ps === PS.PLAYING ? (now - prevTick.t) / 1000 : 0;
      const jump = cur - (prevTick.cur + advanced);
      if (Math.abs(jump) > USER_SEEK_SEC && Math.abs(cur - expectedPos()) > 0.5) {
        R.send({ t: "seek", pos: cur });
        log(`user seek -> ${cur.toFixed(2)} (jump ${jump.toFixed(2)})`);
        prevTick = { cur, ps, t: now };
        return;
      }
    }
    prevTick = { cur, ps, t: now };
    enforce(false);
    const drift = cur - expectedPos();
    // 小さなずれが続くとき(途中参加で少し遅れたまま、など)も合わせ直す
    if (s.playing && !hidden && !settling && ps === PS.PLAYING && Math.abs(drift) > STEADY_SEC) steadyCount++;
    else steadyCount = 0;
    if (steadyCount >= STEADY_TICKS && now - lastSeekAt > SEEK_COOLDOWN_MS) {
      steadyCount = 0;
      lastSeekAt = now;
      startSettling("seek");
      programmatic(() => player.seekTo(expectedPos() + seekLead, true));
      log(`steady fix (drift ${drift.toFixed(2)}, lead ${seekLead.toFixed(2)})`);
    }
    emit("sync", { drift, offset, rtt: bestRtt === Infinity ? null : bestRtt, buffering: ps === PS.BUFFERING });
    log(`tick role=${R.me.role} ps=${ps} cur=${cur.toFixed(2)} exp=${expectedPos().toFixed(2)} drift=${drift.toFixed(2)}`);
  }, 1000);

  setInterval(() => { if (ws?.readyState === 1) ws.send("ka"); }, 20000);
  setInterval(() => { if (ws?.readyState === 1) { bestRtt = Infinity; syncClock(); } }, 60000);

  // ---- ロビー・入退室 ----
  function setConn(s) { R.conn = s; emit("conn", s); }

  function enterRoom(code, create = false) {
    if (!SO.profile.get()?.name) { $("lobbyMsg").textContent = "先にプロフィールを作ってください"; return; }
    // 部屋にいるまま別の部屋へ(招待を受けた等): 先に今の部屋をきちんと抜け、前の動画を残さない
    if (ws || R.code && document.body.classList.contains("inRoom")) backToLobby("");
    R.icons = {};
    document.body.classList.add("inRoom");
    R.code = code;
    creating = create; joined = false;
    hostToken = sessionStorage.getItem("hostToken:" + code);
    leaving = false;
    $("lobbyMsg").textContent = "";
    SO.motion ? SO.motion.swap($("lobby"), $("room")) : ($("lobby").hidden = true, $("room").hidden = false);
    $("roomCode").textContent = code;
    log(`enter room ${code}`);
    connect();
  }

  function backToLobby(msg) {
    leaving = true;
    const old = ws; ws = null; try { old?.close(); } catch {}
    if (playerReady) player.stopVideo();
    R.state = null; R.lists = { queue: [], history: [], canUndoClear: false }; R.members = []; R.icons = {};
    R.me = { id: null, role: "guest" }; loadedVideoId = null; prevTick = null;
    SO.motion ? SO.motion.swap($("room"), $("lobby")) : ($("room").hidden = true, $("lobby").hidden = false);
    document.body.classList.remove("inRoom");
    $("empty").hidden = false; $("empty").textContent = "再生リストに動画を入れると再生が始まります";
    $("lobbyMsg").textContent = msg || "";
    emit("state"); emit("lists"); emit("lobby");
  }
  R.leave = () => backToLobby("");
  R.enter = (code) => enterRoom(code);
  // アプリのボタンからの再生/停止。プレイヤーを直接動かし、操作バーで押したときと同じ道筋(人の操作として検出)で送る
  R.togglePlay = () => {
    if (!playerReady || !R.state?.videoId) return;
    if (!R.can("control")) { SO.ui.toast("この操作は今の設定ではホストだけができます"); return; }
    if (player.getPlayerState() === PS.PLAYING) player.pauseVideo(); else player.playVideo();
  };
  R.memberName = (id) => R.members.find((m) => m.id === id)?.name;

  function newCode() {
    const a = new Uint32Array(6); crypto.getRandomValues(a);
    return Array.from(a, (x) => CODE_CHARS[x % CODE_CHARS.length]).join("");
  }

  SO.settings.onChange((v) => { if (playerReady && params.get("mute") !== "1") player.setVolume(v.volume); });
  $("create").onclick = () => enterRoom(newCode(), true);
  $("join").onclick = () => {
    const c = $("code").value.trim().toUpperCase();
    if (!/^[A-Z0-9]{6}$/.test(c)) { $("lobbyMsg").textContent = "部屋コードは6文字です"; return; }
    enterRoom(c);
  };
  $("code").onkeydown = (e) => { if (e.key === "Enter") $("join").click(); };

  // C# 側から呼ばれる: 最小化されたら一時停止(見えていないプレイヤーで再生しない)
  Object.assign(window.app ||= {}, {
    setHidden(h) {
      hidden = h;
      log(`hidden=${h}`);
      if (h && playerReady) command("pause");
      else enforce(true);
    },
  });

  // 自動テスト用: ?room=XXXXXX で自動参加、?autoload=URL で自動で再生リストへ入れる
  if (params.get("room")) {
    enterRoom(params.get("room").toUpperCase(), params.has("autoload") || params.get("create") === "1");
    const auto = params.get("autoload");
    if (auto) {
      const iv = setInterval(() => {
        if (ws?.readyState === 1 && playerReady && R.me.id) {
          clearInterval(iv);
          const v = SO.parseYouTube(auto);
          R.send({ t: "playNow", videoId: v.videoId, pos: v.start, title: "" });
        }
      }, 500);
    }
  }
  // 自動テスト用: ?testcycle=N で、人が操作バーを押したのと同じように「停止→再開」を N 回くり返す
  // (間隔は 0.4〜3秒でばらつかせる。?testdelay=ms で開始を遅らせる)
  if (params.get("testcycle")) {
    const n = +params.get("testcycle");
    (async () => {
      const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
      await sleep(+(params.get("testdelay") || 15000));
      for (let i = 0; i < n; i++) {
        log(`TEST cycle ${i} pause`); player.pauseVideo();
        await sleep(1200 + Math.random() * 1800);
        log(`TEST check ${i} after-pause ps=${player.getPlayerState()} room=${R.state.playing}`);
        log(`TEST cycle ${i} play`); player.playVideo();
        await sleep(2500 + Math.random() * 1500);
        log(`TEST check ${i} after-play ps=${player.getPlayerState()} room=${R.state.playing}`);
      }
      log("TEST done");
    })();
  }
  // 自動テスト用: ?testqueue=id,id で、6秒後に再生リストへ入れる(終わったら次が自動で始まるかの確認)
  if (params.get("testqueue")) setTimeout(() => R.send({ t: "add", where: "end", items: params.get("testqueue").split(",").map((v) => ({ videoId: v, title: "" })) }), 6000);

  // 自動テスト用: ?testundo=1 で、再生リストに2本入れてから行の「削除」を押し、その場の「元に戻す」→押して戻るかを記録する
  if (params.get("testundo") === "1") {
    (async () => {
      const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
      await sleep(8000);
      R.send({ t: "add", where: "end", items: [{ videoId: "dQw4w9WgXcQ", title: "" }, { videoId: "9bZkp7q19f0", title: "" }] });
      await sleep(2000);
      const n0 = R.lists.queue.length;
      const del = document.querySelector("#tab-queue .item .acts button.danger");
      log(`TESTUNDO delete found=${!!del} disabled=${del?.disabled} queue=${n0}`);
      del?.click();
      await sleep(800);
      const row = document.querySelector("#tab-queue .undoRow");
      log(`TESTUNDO undoRow=${!!row} queue=${R.lists.queue.length} text="${row?.textContent}"`);
      row?.querySelector("button")?.click();
      await sleep(800);
      log(`TESTUNDO after-restore undoRow=${!!document.querySelector("#tab-queue .undoRow")} queue=${R.lists.queue.length} (expected ${n0})`);
    })();
  }
  if (params.get("testops") === "1") {
    setTimeout(() => { log("TEST user pause"); player.pauseVideo(); }, 12000);
    setTimeout(() => { log("TEST user play"); player.playVideo(); }, 16000);
    setTimeout(() => { log("TEST user seek +30"); player.seekTo(player.getCurrentTime() + 30, true); }, 24000);
  }
})();
