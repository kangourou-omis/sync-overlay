// フレンド(受け取り箱)の動作確認(wrangler dev を起動した状態で実行する)
//   node test/friends-test.mjs [ws://127.0.0.1:8787]
const BASE = process.argv[2] ?? "ws://127.0.0.1:8787";
const CH = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
const rnd = (n) => Array.from({ length: n }, () => CH[Math.floor(Math.random() * CH.length)]).join("");

let failed = 0;
const check = (cond, label) => { console.log(`${cond ? "OK  " : "FAIL"} ${label}`); if (!cond) failed++; };
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function user(name, code = rnd(8), secret = rnd(24)) {
  const ws = new WebSocket(`${BASE}/users/${code}/ws`);
  const inbox = [];
  let closeCode = null;
  ws.onmessage = (e) => inbox.push(JSON.parse(e.data));
  ws.onclose = (e) => { closeCode = e.code; };
  const ready = new Promise((r) => (ws.onopen = r));
  return {
    code, secret,
    get closeCode() { return closeCode; },
    async hello() { await ready; ws.send(JSON.stringify({ t: "hello", secret, name })); return this.wait((m) => m.t === "friends"); },
    async send(m) { await sleep(150); ws.send(JSON.stringify(m)); },
    async wait(pred, ms = 3000) {
      const end = Date.now() + ms;
      while (Date.now() < end) {
        for (let i = inbox.length - 1; i >= 0; i--) if (pred(inbox[i])) { const hit = inbox[i]; inbox.splice(0, i + 1); return hit; }
        await sleep(50);
      }
      return null;
    },
    raw(m) { ws.send(JSON.stringify(m)); },
    close() { ws.close(); },
  };
}

const a = user("Aさん"), b = user("Bさん"), c = user("Cさん");
check(!!(await a.hello()) && !!(await b.hello()) && !!(await c.hello()), "本人として接続できる");

// 他人のコードを横取りできない
const fake = user("なりすまし", a.code);
await fake.hello();
await sleep(300);
check(fake.closeCode === 4005, "別のアプリは同じフレンドコードで接続できない");

// 申請 → 承認
await a.send({ t: "request", code: b.code });
let fb = await b.wait((m) => m.t === "friends" && m.incoming.some((f) => f.code === a.code));
check(!!fb && fb.incoming[0].name === "Aさん", "申請が相手に届く(名前つき)");
check(!!(await a.wait((m) => m.t === "friends" && m.sent.includes(b.code))), "送った申請が自分の一覧に出る");
await b.send({ t: "accept", code: a.code });
const fa = await a.wait((m) => m.t === "friends" && m.friends.some((f) => f.code === b.code));
fb = await b.wait((m) => m.t === "friends" && m.friends.some((f) => f.code === a.code));
check(!!fa && !!fb && fa.sent.length === 0 && fb.incoming.length === 0, "承認するとお互いのフレンドになる");

// 招待はフレンドにだけ届く
await a.send({ t: "invite", code: b.code, room: "ROOM01" });
const inv = await b.wait((m) => m.t === "invite");
check(!!inv && inv.room === "ROOM01" && inv.from === a.code && inv.name === "Aさん", "フレンドに部屋への招待が届く");
await c.send({ t: "invite", code: b.code, room: "ROOM02" });
check(!(await b.wait((m) => m.t === "invite", 1000)), "フレンドでない人の招待は届かない");

// 頼んでいない「承認」は効かない(勝手にフレンドにされない)
await c.send({ t: "accept", code: b.code });
await sleep(500);
const fb2 = await b.hello();
check(!fb2.friends.some((f) => f.code === c.code), "申請していない相手を勝手にフレンドにできない");

// 断る
await c.send({ t: "request", code: a.code });
check(!!(await a.wait((m) => m.t === "friends" && m.incoming.some((f) => f.code === c.code))), "2件目の申請が届く");
await a.send({ t: "decline", code: c.code });
check(!!(await a.wait((m) => m.t === "friends" && m.incoming.length === 0)), "申請を断れる");

// お互いに申請したらその場で成立
await b.send({ t: "request", code: c.code });
await sleep(300);
await c.send({ t: "request", code: b.code });
check(!!(await c.wait((m) => m.t === "friends" && m.friends.some((f) => f.code === b.code))), "お互いに申請するとすぐフレンドになる");

// 写真と色の変更がフレンドに届く
const photo = "data:image/jpeg;base64," + "B".repeat(300);
await sleep(200);
b.raw({ t: "hello", secret: b.secret, name: "Bさん", color: "#8FE3C8", photo });
const fpa = await a.wait((m) => m.t === "fprofile" && m.code === b.code && m.photo === photo);
check(!!fpa && fpa.color === "#8FE3C8", "写真と色を変えるとフレンドに届く");
const again = await a.hello();
const fpa2 = await a.wait((m) => m.t === "fprofile" && m.code === b.code);
check(!!again && !!fpa2 && fpa2.photo === photo, "つなぎ直すとフレンドの写真をもらえる");
const d = user("Dさん");
await d.hello();
b.raw({ t: "hello", secret: b.secret, name: "Bさん", color: "#FFD27A", photo });
check(!(await d.wait((m) => m.t === "fprofile", 1500)), "フレンドでない人には写真が届かない");

// フレンドをやめると相手からも消える
await a.send({ t: "remove", code: b.code });
check(!!(await b.wait((m) => m.t === "friends" && !m.friends.some((f) => f.code === a.code))), "フレンドをやめると相手の一覧からも消える");
await a.send({ t: "invite", code: b.code, room: "ROOM03" });
check(!(await b.wait((m) => m.t === "invite", 1000)), "やめたあとは招待できない");

for (const u of [a, b, c, fake]) u.close();
console.log(failed ? `${failed} FAILED` : "ALL PASSED");
process.exit(failed ? 1 : 0);
