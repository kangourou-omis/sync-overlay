// 同期サーバーの動作確認(wrangler dev を起動した状態で実行する)
//   node test/sync-test.mjs [ws://127.0.0.1:8787]
const BASE = process.argv[2] ?? "ws://127.0.0.1:8787";
const CH = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
const code = Array.from({ length: 6 }, () => CH[Math.floor(Math.random() * CH.length)]).join("");
const V1 = "M7lc1UVf-VE", V2 = "dQw4w9WgXcQ", V3 = "9bZkp7q19f0", V4 = "kJQP7kiw5Fk";

let failed = 0;
const check = (cond, label) => { console.log(`${cond ? "OK  " : "FAIL"} ${label}`); if (!cond) failed++; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function client(name, clientId, hostToken, create = false) {
  const ws = new WebSocket(`${BASE}/rooms/${code}/ws`);
  const inbox = [];
  const waiters = [];
  let closeCode = null;
  ws.onmessage = (e) => {
    const m = JSON.parse(e.data);
    const w = waiters.find((x) => x.pred(m));
    if (w) { waiters.splice(waiters.indexOf(w), 1); w.resolve(m); } else inbox.push(m);
  };
  ws.onclose = (e) => { closeCode = e.code; };
  const ready = new Promise((r) => (ws.onopen = r));
  return {
    ws,
    get closeCode() { return closeCode; },
    async open() { await ready; ws.send(JSON.stringify({ t: "hello", name, clientId, hostToken, create })); return this.wait((m) => m.t === "welcome"); },
    send(m) { ws.send(JSON.stringify(m)); },
    async act(m) { await sleep(120); ws.send(JSON.stringify(m)); }, // 人の操作程度の間隔で送る
    // 条件に合う最新のメッセージを待つ(古いものは捨てる)
    wait(pred, ms = 3000) {
      for (let i = inbox.length - 1; i >= 0; i--) if (pred(inbox[i])) { const hit = inbox[i]; inbox.splice(0, i + 1); return Promise.resolve(hit); }
      inbox.length = 0; // 条件に合わなかった古いメッセージは捨てる
      return new Promise((resolve, reject) => {
        const w = { pred, resolve };
        waiters.push(w);
        setTimeout(() => { if (waiters.includes(w)) { waiters.splice(waiters.indexOf(w), 1); reject(new Error("timeout: " + pred)); } }, ms);
      });
    },
    drain() { inbox.length = 0; },
    close() { ws.close(); },
  };
}
const ids = (q) => q.map((x) => x.videoId).join(",");

console.log(`room ${code} @ ${BASE}`);

// ---- 参加 ----
// 誰もいない部屋には「入る」では入れない(作れるのは「部屋をつくる」だけ)
const x = client("Xさん", "clientXXXX");
await x.open().catch(() => {});
await sleep(300);
check(x.closeCode === 4004, "誰もいない部屋のコードでは入れない(4004)");
const a = client("Aさん", "clientAAAA", undefined, true);
const wa = await a.open();
check(wa.you.role === "host" && typeof wa.hostToken === "string", "最初の参加者がホストになる");
check((await a.wait((m) => m.t === "room")).mode === "open", "初期設定は「みんなで」");
const b = client("Bさん", "clientBBBB");
const wb = await b.open();
check(wb.you.role === "guest" && wb.hostToken === undefined, "2人目はゲスト");
check((await a.wait((m) => m.t === "members" && m.members.length === 2)).members.length === 2, "参加者一覧が届く");

const c0 = Date.now();
a.send({ t: "ping", c: c0 });
check((await a.wait((m) => m.t === "pong")).c === c0, "ping/pong");

// ---- 再生リストへの追加 ----
await b.act({ t: "add", items: [{ videoId: V1, title: "曲1" }], where: "end" });
const s1 = await a.wait((m) => m.t === "state");
check(s1.state.videoId === V1 && s1.state.playing && s1.state.addedBy === "Bさん", "何も再生していないときに追加すると、そのまま再生が始まる");
await b.act({ t: "add", items: [{ videoId: V2, title: "曲2" }, { videoId: V3, title: "曲3" }], where: "end" });
await sleep(150);
await a.act({ t: "add", items: [{ videoId: V4, title: "曲4" }], where: "next" });
let la = await a.wait((m) => m.t === "lists" && m.queue.length === 3);
check(ids(la.queue) === [V4, V2, V3].join(","), "「次に再生」は先頭、「最後に追加」は末尾に入る");
check(la.queue[0].mine === true && la.queue[1].mine === false && la.queue[1].by === "Bさん", "自分の曲かどうかと、追加した人の名前が付く");
check(!("owner" in la.queue[0]), "アプリ固定IDは他人に送られない");

// ---- 並び替え・削除 ----
const qV3 = la.queue[2].id;
await b.act({ t: "move", itemId: qV3, to: 0 });
la = await a.wait((m) => m.t === "lists" && m.queue[0]?.videoId === V3);
check(ids(la.queue) === [V3, V4, V2].join(","), "ゲストも並び替えできる(みんなで)");

const qV4 = la.queue[1].id; // Aさんの曲
await b.act({ t: "remove", itemId: qV4 });
check((await b.wait((m) => m.t === "error")).code === "forbidden", "ゲストは他人の曲を消せない");
const qV2 = la.queue[2].id; // Bさんの曲
await b.act({ t: "remove", itemId: qV2 });
const rm = await b.wait((m) => m.t === "removed");
check(rm.item.videoId === V2 && rm.index === 2, "ゲストは自分の曲を消せて、元に戻す情報が返る");
await b.act({ t: "restore", videoId: rm.item.videoId, title: rm.item.title, index: rm.index });
la = await a.wait((m) => m.t === "lists" && m.queue.length === 3);
check(ids(la.queue) === [V3, V4, V2].join(","), "削除を元に戻すと同じ位置に戻る");

// ---- スキップ・自動送り ----
await b.act({ t: "skip" });
const s2 = await a.wait((m) => m.t === "state" && m.state.videoId === V3);
la = await a.wait((m) => m.t === "lists" && m.queue.length === 2);
check(s2.state.playing && la.history[0].videoId === V3 && la.history[1].videoId === V1, "スキップで次の曲へ進み、履歴は今流れている動画が先頭(前の曲はその次)");
await a.act({ t: "ended", seq: s2.state.seq, pos: 200 });
await b.act({ t: "ended", seq: s2.state.seq, pos: 200 });
const s3 = await a.wait((m) => m.t === "state" && m.state.videoId === V4);
await sleep(300);
la = await a.wait((m) => m.t === "lists");
check(s3.state.videoId === V4 && la.queue.length === 1, "動画の終了で次へ進む(同時に届いても1回だけ)");

// ---- 全消去 ----
await b.act({ t: "clear" });
check((await b.wait((m) => m.t === "error")).code === "forbidden", "ゲストは全消去できない");
await a.act({ t: "clear" });
la = await a.wait((m) => m.t === "lists" && m.queue.length === 0);
check(la.canUndoClear === true, "ホストは全消去できる");
await a.act({ t: "undoClear" });
la = await a.wait((m) => m.t === "lists" && m.queue.length === 1);
check(la.queue[0].videoId === V2, "全消去を元に戻せる");

// ---- 最後まで再生したら止まる ----
await a.act({ t: "remove", itemId: la.queue[0].id });
await a.wait((m) => m.t === "lists" && m.queue.length === 0);
await a.act({ t: "ended", seq: s3.state.seq, pos: 180 });
const s4 = await a.wait((m) => m.t === "state" && m.state.playing === false);
check(s4.state.videoId === V4 && s4.state.pos === 180, "再生リストが空で動画が終わったら止まる");

// ---- 今すぐ再生 ----
await b.act({ t: "playNow", videoId: V1, title: "曲1", pos: 5 });
const s5 = await a.wait((m) => m.t === "state" && m.state.videoId === V1);
check(s5.state.playing && s5.state.pos === 5 && s5.state.by === wb.you.id, "ゲストも今すぐ再生できる(みんなで)");
await b.act({ t: "pause", pos: 9 });
check((await a.wait((m) => m.t === "state" && !m.state.playing)).state.pos === 9, "ゲストも一時停止できる(みんなで)");

// ---- ホスト中心モード ----
await b.act({ t: "setMode", mode: "host" });
check((await b.wait((m) => m.t === "error")).code === "forbidden", "ゲストはモードを変えられない");
await a.act({ t: "setMode", mode: "host" });
check((await b.wait((m) => m.t === "room")).mode === "host", "ホスト中心モードが全員に届く");
for (const op of [{ t: "play", pos: 1 }, { t: "playNow", videoId: V2 }, { t: "skip" }]) {
  b.send(op);
  check((await b.wait((m) => m.t === "error")).op === op.t, `ホスト中心ではゲストの「${op.t}」は拒否される`);
}
await b.act({ t: "add", items: [{ videoId: V3, title: "曲3" }], where: "end" });
check((await a.wait((m) => m.t === "lists" && m.queue.length >= 1)).queue.some((x) => x.videoId === V3), "ホスト中心でもゲストは追加できる(一時停止中なので勝手に再生は始まらない)");
await a.act({ t: "setMode", mode: "open" });
await b.wait((m) => m.t === "room" && m.mode === "open");

// ---- 同じアプリからの再接続 ----
let replaced = 0;
a.ws.addEventListener("close", (e) => (replaced = e.code));
const a2 = client("Aさん", "clientAAAA");
const wa2 = await a2.open();
await sleep(200);
check(replaced === 4000 && wa2.you.role === "host", "同じアプリの古い接続は閉じられ、ホストは引き継がれる");
const mem = await b.wait((m) => m.t === "members" && m.members.length === 2);
check(mem.members.filter((x) => x.name === "Aさん").length === 1, "参加者一覧に重複が出ない");

// ---- ロック ----
await a2.act({ t: "lock", locked: true });
await b.wait((m) => m.t === "room" && m.locked);
const c = client("Cさん", "clientCCCC");
await c.open().catch(() => {});
await sleep(200);
check(c.closeCode === 4003, "ロック中は新しい人が入れない");
const b2 = client("Bさん", "clientBBBB");
const wb2 = await b2.open();
check(wb2.you.role === "guest", "ロック中でも参加中の人の再接続はできる");
await a2.act({ t: "lock", locked: false });
await b2.wait((m) => m.t === "room" && !m.locked);

// ---- ホストを譲る ----
await a2.act({ t: "transfer", targetId: wb2.you.id });
check((await b2.wait((m) => m.t === "role")).role === "host", "ホストを譲れる");
check((await a2.wait((m) => m.t === "role")).role === "guest", "譲った人はゲストになる");
await b2.act({ t: "transfer", targetId: wa2.you.id });
await a2.wait((m) => m.t === "role" && m.role === "host");

// ---- キック ----
await a2.act({ t: "kick", targetId: wb2.you.id });
await sleep(300);
check(b2.closeCode === 4001, "キックされると切断される");
const b3 = client("Bさん(名前変更)", "clientBBBB");
await b3.open().catch(() => {});
await sleep(200);
check(b3.closeCode === 4001, "キックされたアプリは名前を変えても同じ部屋に入れない");
const d = client("Dさん", "clientDDDD");
const wd = await d.open();
check(wd.you.role === "guest", "ほかの人は普通に入れる");

// ---- ホストが抜けたら引き継ぎ ----
a2.close();
check((await d.wait((m) => m.t === "role")).role === "host", "ホストが抜けると残っている人が引き継ぐ");

// ---- レート制限 ----
for (let i = 0; i < 40; i++) d.send({ t: "ping", c: i });
await sleep(500);
check(d.closeCode === 1008, "連投するとレート制限で切断される");

console.log(failed === 0 ? "\nALL PASSED" : `\n${failed} FAILED`);
process.exit(failed === 0 ? 0 : 1);
