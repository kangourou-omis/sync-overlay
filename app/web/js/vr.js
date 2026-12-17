// VR まわりのページ側(デスクトップアプリでだけ動く)
// ・手首のチップに出す内容(再生中のタイトル・そろい具合)を C# へ送る
// ・VRのポインターで文字の欄を押したら、アプリのVRキーボードを出す
// ・検索タブ: YouTube のサイトの検索結果を、アプリ(C#)が右パネルの検索欄の場所に重ねて表示する
(() => {
  const { $ } = SO;
  const R = SO.room;
  const webview = window.chrome?.webview;
  if (!webview) return; // ブラウザ版では何もしない
  const post = (o) => { try { webview.postMessage(JSON.stringify({ cmd: "vr", ...o })); } catch {} };
  const app = (window.app ||= {});

  // ---- 手首のチップ ----
  let lastChip = "";
  function sendChip() {
    const inRoom = document.body.classList.contains("inRoom");
    const s = R.state;
    const playing = inRoom && s?.videoId && !s.idle;
    const syncBox = $("sync");
    const lamp = !inRoom ? "idle"
      : syncBox.classList.contains("lost") ? "lost"
      : syncBox.classList.contains("adj") ? "adj"
      : syncBox.classList.contains("ok") ? "ok" : "idle";
    const chip = {
      title: !inRoom ? "Sync Overlay" : playing ? (s.title || "再生中") : "再生していません",
      sub: !inRoom ? "部屋に入っていません" : `${R.code} ・ ${R.members.length}人 ・ ${syncBox.lastElementChild.textContent}`,
      lamp,
      playing: !!(playing && s.playing),
    };
    const key = JSON.stringify(chip);
    if (key === lastChip) return;
    lastChip = key;
    post({ op: "chip", ...chip });
  }
  for (const ev of ["state", "sync", "members", "conn", "lobby"]) R.on(ev, () => setTimeout(sendChip, 0));
  setInterval(sendChip, 2000);
  sendChip();

  // ---- VRキーボード ----
  // C# は VR のポインターで押した直後に vrClicked() を呼ぶ。そのとき文字の欄が選ばれていたらキーボードを出す。
  let kbTarget = null;
  const isText = (e) => e && ((e.tagName === "INPUT" && /^(text|search|url|)$/.test(e.type)) || e.tagName === "TEXTAREA");
  // 直前に押したもの(文字の欄を押したときだけキーボードを出す。前に選んだ欄が残っているだけなら出さない)
  let lastDown = null;
  document.addEventListener("pointerdown", (e) => { lastDown = e.target; }, true);
  app.vrClicked = () => {
    const e = document.activeElement;
    if (!isText(e) || !(lastDown && (lastDown === e || e.contains(lastDown) || lastDown.contains?.(e)))) return;
    kbTarget = e;
    post({ op: "keyboard", text: e.value || "", desc: e.placeholder || e.getAttribute("aria-label") || "" });
  };
  app.vrKeyboard = (text) => {
    const e = kbTarget;
    kbTarget = null;
    if (!e || text == null) return;
    e.value = text;
    e.dispatchEvent(new Event("input", { bubbles: true }));
    if (e.hasAttribute("data-vrsubmit")) e.form?.requestSubmit();
    e.focus();
  };
  app.vrKeyboardClosed = () => { kbTarget = null; };

  // つかんで大きさを変えたとき、設定にも残す
  app.vrWidth = (w) => SO.settings.set({ vrWidth: Math.round(w * 100) / 100 });

  // ---- 検索 ----
  // 検索はVRで使っている時だけ: VRでは押す前に動画かどうか調べ、動画ページを開かずに部屋へ渡せる。
  // パソコンのマウスだと押した瞬間に動画ページが開いて再生が始まってしまうので出さない(普段のブラウザで探してURLを貼る)
  const showSearch = (st) => {
    const on = ["on", "mini"].includes(st?.state);
    const btn = $("searchTabBtn");
    if (!on && !btn.hidden && btn.classList.contains("active")) document.querySelector('.tab[data-tab="queue"]')?.click();
    btn.hidden = !on;
  };
  SO.vr.onChange(showSearch); showSearch(SO.vr.status);
  let searched = false;
  $("searchForm").addEventListener("submit", (e) => {
    e.preventDefault();
    const q = $("searchQ").value.trim();
    if (!q) return;
    searched = true;
    post({ op: "search", q });
    lastRect = ""; tickRect();
  });
  app.searchPick = (videoId) => SO.pickVideo(videoId);
  // 検索結果(YouTube のサイト)の欄にVRのキーボードで入力したとき、部屋の検索欄にも同じ言葉を入れる
  app.vrSearchText = (t) => { $("searchQ").value = t; };

  // 検索結果を重ねる場所を C# へ伝える。メニューや通知が出ている間は隠す(ページの上に重なってしまうため)
  let lastRect = "";
  function tickRect() {
    const view = $("searchView");
    const show = searched && document.body.classList.contains("inRoom") && !$("tab-search").hidden
      && $("modalBack").hidden && $("toast").hidden && document.visibilityState === "visible";
    let rect = null;
    if (show) {
      const r = view.getBoundingClientRect();
      if (r.width > 40 && r.height > 40) rect = { x: r.left, y: r.top, w: r.width, h: r.height };
    }
    const key = JSON.stringify(rect);
    if (key === lastRect) return;
    lastRect = key;
    post({ op: "searchRect", rect });
  }
  setInterval(tickRect, 200);
  window.addEventListener("resize", tickRect);
  R.on("lobby", () => { searched = false; tickRect(); });

  // 確認用: ?testsearch=言葉 で部屋に入ったあと検索タブを開いて検索する
  const tq = new URLSearchParams(location.search).get("testsearch");
  if (tq) setTimeout(() => { $("searchTabBtn").click(); $("searchQ").value = tq; $("searchForm").requestSubmit(); }, 3000);
})();
