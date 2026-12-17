// 再生リストが空のときのスキップ: 先頭へ戻さず、その位置で止める
//   node test/skip-last-test.mjs [ws://127.0.0.1:8787]
const BASE = process.argv[2] ?? "ws://127.0.0.1:8787";
const CH = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
const code = Array.from({ length: 6 }, () => CH[Math.floor(Math.random() * CH.length)]).join("");
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const ws = new WebSocket(`${BASE}/rooms/${code}/ws`);
const msgs = [];
ws.onmessage = (e) => msgs.push(JSON.parse(e.data));
await new Promise((r) => (ws.onopen = r));
const send = (m) => ws.send(JSON.stringify(m));
send({ t: "hello", name: "Sさん", clientId: "clientSKIP", create: true });
await sleep(600);
send({ t: "playNow", videoId: "M7lc1UVf-VE", title: "t" });
await sleep(2000);
send({ t: "skip" });
await sleep(600);
const st = msgs.filter((m) => m.t === "state").at(-1).state;
const ok = !st.playing && st.idle && st.videoId === "M7lc1UVf-VE" && st.pos >= 1.5 && st.pos < 4;
console.log(`${ok ? "OK  " : "FAIL"} 空のときのスキップはその位置で止まる (pos=${st.pos.toFixed(2)} idle=${st.idle})`);
console.log(ok ? "\nALL PASSED" : "\n1 FAILED");
ws.close(); process.exit(ok ? 0 : 1);
