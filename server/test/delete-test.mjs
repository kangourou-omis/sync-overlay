const BASE = process.argv[2] ?? "ws://127.0.0.1:8787";
const rnd = (n) => Array.from({ length: n }, () => "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"[Math.floor(Math.random() * 32)]).join("");
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
function open(code, secret, name) {
  const ws = new WebSocket(`${BASE}/users/${code}/ws`);
  const u = { ws, last: null, closed: null, code };
  ws.onmessage = (e) => { if (e.data !== "ka") { const m = JSON.parse(e.data); if (m.t === "friends") u.last = m; } };
  ws.onclose = (e) => { u.closed = e.code; };
  return new Promise((res) => { ws.onopen = () => { ws.send(JSON.stringify({ t: "hello", secret, name })); setTimeout(() => res(u), 400); }; });
}
let fail = 0; const ok = (c, m) => { console.log((c ? "OK   " : "FAIL ") + m); if (!c) fail++; };
const a = { code: rnd(8), secret: rnd(32) }, b = { code: rnd(8), secret: rnd(32) };
const A = await open(a.code, a.secret, "A"), B = await open(b.code, b.secret, "B");
A.ws.send(JSON.stringify({ t: "request", code: b.code })); await sleep(500);
B.ws.send(JSON.stringify({ t: "accept", code: a.code })); await sleep(700);
ok(A.last.friends.length === 1 && B.last.friends.length === 1, "フレンドになれる");
A.ws.send(JSON.stringify({ t: "deleteMe" })); await sleep(800);
ok(A.closed === 4006, "削除すると 4006 で切断される");
ok(B.last.friends.length === 0, "相手の一覧からも消える");
const A2 = await open(a.code, a.secret + "x", "A2"); await sleep(300);
ok(A2.closed == null && A2.last && A2.last.friends.length === 0, "消した後は空の箱(別の秘密でも作れる=前のデータは残っていない)");
A2.ws.close(); B.ws.close();
console.log(fail ? "SOME FAILED" : "ALL PASSED"); process.exit(fail ? 1 : 0);
