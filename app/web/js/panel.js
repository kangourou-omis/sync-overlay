// 画面(ホーム・ヘッダー・ドック・URLのプレビュー・再生リスト・マイリスト・履歴・参加者・部屋の設定)
// 案A「浮かぶドック」: 操作はプレイヤー下のドック1か所、リストは右側。
// VRのレーザーポインターでも押しやすいよう、行そのものを押すとメニューが開き、よく使う操作は行の外に出す。
(() => {
  const { $, el, ui, meta, mylists } = SO;
  const R = SO.room;

  // 参加者のアイコン(色・写真はその人のプロフィールから)
  const avatar = (m) => SO.avatarEl({ name: m.name, color: m.color, photo: R.icons[m.id], self: m.id === R.me.id }, m.role === "host");

  // ---- 共通: 動画1行 ----
  // opts: { idx, by, now, fresh, onOpen, buttons: [el...] }
  function itemRow(videoId, fallbackTitle, opts = {}) {
    const m = meta.get(videoId, fallbackTitle);
    const body = [
      el("div", { class: "thumb", style: `background-image:url(${meta.thumb(videoId)})` },
        opts.idx ? el("span", { class: "idx" }, opts.idx) : null,
        el("span", { class: "dur" }, SO.fmtDur(m.dur))),
      el("div", { class: "info" },
        el("div", { class: "title", title: m.title }, m.title),
        opts.by ? el("div", { class: "sub" }, opts.by) : null),
    ];
    return el("div", { class: "item" + (opts.now ? " now" : "") + (opts.fresh ? " fresh" : "") },
      opts.onOpen ? el("button", { class: "main", onclick: opts.onOpen, "aria-label": `${m.title} の操作` }, body) : el("div", { class: "main" }, body),
      opts.buttons?.length ? el("div", { class: "acts" }, opts.buttons) : null);
  }

  async function withTitles(videoIds) {
    return Promise.all(videoIds.map(async (v) => ({ videoId: v, title: await meta.title(v) })));
  }

  // ---- ヘッダー ----
  $("copyCode").onclick = () => { navigator.clipboard?.writeText(R.code); SO.motion.copied($("copyCode")); };
  // VR: 表示中だけ「目の前に呼ぶ」ボタンを出す
  const vrBtn = $("vrBtn");
  const showVr = (st) => { vrBtn.hidden = st.state !== "on" && st.state !== "mini"; };
  SO.vr.onChange(showVr); showVr(SO.vr.status);
  vrBtn.onclick = () => { SO.vr.summon(); ui.toast("VRの画面を目の前に呼びました", null, 2500); };

  $("leave").onclick = async () => { if (await ui.confirm("部屋から退出しますか？", "退出")) R.leave(); };

  let avatarIds = new Set();
  R.on("lobby", () => { avatarIds = new Set(); });
  function renderHeader() {
    const host = R.isHost();
    // 役割と部屋の決まりは、チップではなく短い文で伝える
    $("modeLabel").textContent = (host ? "あなたがホストです。" : "") +
      (R.mode === "open" ? "みんなで操作できる部屋" : "操作はホスト中心の部屋") + (R.locked ? "（ロック中・新しい人は入れません）" : "");
    // 新しく入った人のアイコンは1人ずつ弾んで並ぶ(部屋に入った直後は全員)
    const shown = R.members.slice(0, 6), els = shown.map(avatar);
    $("avatars").replaceChildren(...els);
    let k = 0;
    shown.forEach((m, i) => { if (!avatarIds.has(m.id)) SO.motion.pop(els[i], 110 * k++); });
    avatarIds = new Set(shown.map((m) => m.id));
    $("memberCount").textContent = `${R.members.length}人で見ています`;
    $("settingsBtn").hidden = !host;
    renderDock();
  }

  // 接続の状態(つながっているときは出さない)
  R.on("conn", (s) => {
    const c = $("conn");
    c.className = "conn " + s;
    c.lastElementChild.textContent = s === "connecting" ? "接続中…" : s === "lost" ? "再接続しています" : "";
    renderSync(lastSync);
  });

  // 参加者(ホストは「ホストを譲る」「キック」ができる)
  $("membersBtn").onclick = () => {
    const rows = R.members.map((m) => el("div", { class: "member" },
      avatar(m),
      el("span", { class: "mName" }, m.name + (m.role === "host" ? "（ホスト）" : "") + (m.id === R.me.id ? "（あなた）" : "")),
      R.isHost() && m.id !== R.me.id ? [
        el("button", { class: "small", onclick: async () => {
          if (await ui.confirm(`${m.name} さんにホストを譲りますか？`, "譲る")) R.send({ t: "transfer", targetId: m.id });
        } }, "ホストを譲る"),
        el("button", { class: "small danger", onclick: async () => {
          if (await ui.confirm(`${m.name} さんをキックしますか？\nこの部屋には戻れなくなります(ほかの部屋には入れます)。`, "キック", true)) R.send({ t: "kick", targetId: m.id });
        } }, "キック"),
      ] : null));
    ui.custom([
      el("h3", {}, `参加者 ${R.members.length}人`), ...rows,
      el("div", { class: "btns" }, el("button", { onclick: openInvite }, "フレンドを招待"), el("button", { onclick: () => ui.close() }, "閉じる")),
    ]);
  };

  // フレンドを招待(相手がこのアプリを開いているときだけ届く)
  function openInvite() {
    const F = SO.friends;
    const rows = F.friends.length
      ? F.friends.map((f) => el("div", { class: "member" },
          SO.avatarEl(F.who(f.code, f.name)), el("span", { class: "mName" }, F.who(f.code, f.name).name),
          el("button", { class: "small primary", onclick: (e) => { if (F.invite(f.code, R.code)) { e.target.textContent = "送りました"; e.target.disabled = true; } } }, "招待")))
      : [el("p", { class: "muted", style: "margin:0" }, "まだフレンドがいません。マイページの「フレンド」から追加できます。")];
    ui.custom([
      el("h3", {}, "フレンドを招待"),
      el("p", { class: "muted", style: "margin:0;font-size:13px" }, `この部屋（${R.code}）に招待します。相手がこのアプリを開いているときだけ届きます。`),
      ...rows,
      el("div", { class: "btns" }, el("button", { onclick: () => ui.close() }, "閉じる")),
    ]);
  }
  $("inviteBtn").onclick = openInvite;

  // 部屋の設定(ホストのみ)
  $("settingsBtn").onclick = () => {
    const opt = (mode, title, desc) => el("label", { class: "opt" },
      el("input", { type: "radio", name: "mode", checked: R.mode === mode, onchange: () => R.send({ t: "setMode", mode }) }),
      el("div", {}, title, el("small", {}, desc)));
    const lock = el("input", { type: "checkbox", class: "switch", checked: R.locked, onchange: () => R.send({ t: "lock", locked: lock.checked }) });
    ui.custom([
      el("h3", {}, "部屋の設定"),
      el("div", { class: "muted" }, "ゲストができること"),
      opt("open", "みんなで（おすすめ）", "ゲストも再生・停止・シーク・今すぐ再生・スキップ・並び替えができる。他の人が入れた動画の削除と全消去はホストだけ"),
      opt("host", "ホスト中心", "ゲストは再生リストへの追加と、自分が入れた動画の削除だけ"),
      el("label", { class: "opt" }, lock, el("div", {}, "部屋をロックする", el("small", {}, "新しい人が参加できなくなる(今いる人の再接続はできる)"))),
      el("div", { class: "btns" }, el("button", { onclick: () => ui.close() }, "閉じる")),
    ]);
  };

  // ---- 再生中の表示・ドック ----
  function renderNow() {
    const s = R.state;
    if (!s?.videoId) { $("nowTitle").textContent = "再生していません"; $("nowBy").textContent = ""; return; }
    if (s.idle) { // 再生リストの最後まで行って止まった: 最後の動画を残し、もう一度再生できることを伝える
      $("nowTitle").textContent = meta.get(s.videoId, s.title).title;
      $("nowBy").textContent = R.can("playNow") ? "再生リストの最後まで来ました（↻ でもう一度再生）" : "再生リストの最後まで来ました";
      return;
    }
    $("nowTitle").textContent = meta.get(s.videoId, s.title).title;
    $("nowBy").textContent = s.addedBy ? `${s.addedBy} が追加` : "";
  }
  function renderDock() {
    const s = R.state;
    const has = !!s?.videoId && !s.idle;
    const replay = !!s?.videoId && s.idle; // 最後まで再生して止まっている → ▶ は「もう一度再生」
    $("playBtn").disabled = replay ? !R.can("playNow") : !has || !R.can("control");
    const d = replay ? "M12 5V2L7 6l5 4V7a5 5 0 1 1-5 5H5a7 7 0 1 0 7-7z"
      : has && s.playing ? "M7 5h4v14H7zM13 5h4v14h-4z" : "M7 4l13 8-13 8z";
    if ($("playIcon").getAttribute("d") !== d) {
      $("playIcon").setAttribute("d", d);
      SO.motion.iconSwap($("playIcon").ownerSVGElement); // 再生 ⇄ 一時停止で回りながら入れ替わる
    }
    $("playBtn").setAttribute("aria-label", replay ? "もう一度再生" : has && s.playing ? "一時停止" : "再生");
    $("skipBtn").disabled = !R.can("skip") || !has;
    $("urlOpen").disabled = !R.can("add");
  }
  $("playBtn").onclick = () => {
    const s = R.state;
    if (s?.videoId && s.idle) R.send({ t: "playNow", videoId: s.videoId, title: s.title || "", pos: 0 }); // もう一度再生(最初から)
    else R.togglePlay();
  };

  // ---- 音量: ドックのスピーカーを押すと、ドックが大きなスライダーに変わる ----
  let volBefore = 70;
  function renderVol() {
    const v = SO.settings.get().volume;
    $("volRange").value = v;
    $("volText").textContent = v;
    $("muteBtn").textContent = v === 0 ? "消音を戻す" : "消音";
    $("volWave").style.display = v === 0 ? "none" : "";
  }
  const setVolOpen = (open) => {
    $("dock").classList.toggle("volOpen", open);
    $("volBox").hidden = !open;
    $("volBtn").setAttribute("aria-pressed", open);
    renderVol();
  };
  $("volBtn").onclick = () => setVolOpen($("volBox").hidden);
  $("volClose").onclick = () => setVolOpen(false);
  $("volRange").addEventListener("input", () => SO.settings.set({ volume: Number($("volRange").value) }));
  $("muteBtn").onclick = () => {
    const v = SO.settings.get().volume;
    if (v > 0) { volBefore = v; SO.settings.set({ volume: 0 }); } else SO.settings.set({ volume: volBefore || 50 });
  };
  SO.settings.onChange(renderVol);
  R.on("lobby", () => setVolOpen(false));
  renderVol();
  $("skipBtn").onclick = () => R.send({ t: "skip" });

  // そろい具合を色と言葉で(秒数は詳しく見たい人向けにマウスを乗せると出す)
  let lastSync = null;
  function renderSync(d) {
    lastSync = d;
    const box = $("sync"), txt = box.lastElementChild;
    if (R.conn === "lost" || R.conn === "connecting") { box.className = "sync lost"; txt.textContent = "つながっていません"; box.title = ""; return; }
    if (!d) { box.className = "sync"; txt.textContent = R.state?.videoId && !R.state.idle ? "準備中" : "待機中"; box.title = ""; return; }
    const ok = Math.abs(d.drift) <= 0.3 && !d.buffering;
    box.className = "sync " + (ok ? "ok" : "adj");
    txt.textContent = ok ? (R.members.length > 1 ? "みんなとそろっています" : "再生位置OK") : "合わせています";
    box.title = `ずれ ${d.drift >= 0 ? "+" : ""}${d.drift.toFixed(2)}秒 / 時刻差 ${d.offset.toFixed(0)}ms / 往復 ${d.rtt ?? "-"}ms`;
  }
  R.on("sync", renderSync);

  // 誰が何をしたか(自分以外の操作だけ、短く出す)
  let prevState = null, activityTimer = null;
  function showActivity(text) {
    const a = $("activity");
    a.hidden = true; void a.offsetWidth; // 出し直してアニメーションをもう一度
    a.textContent = text; a.hidden = false;
    clearTimeout(activityTimer);
    activityTimer = setTimeout(() => (a.hidden = true), 5000);
  }
  function detectActivity(prev, s) {
    if (!prev || !s || !s.by || s.by === R.me.id || s.seq === prev.seq) return;
    const who = R.memberName(s.by);
    if (!who) return;
    if (s.videoId !== prev.videoId && s.videoId) return showActivity(`${who} さんが次の動画にしました`);
    if (prev.playing && !s.playing) return showActivity(`${who} さんが止めました`);
    if (!prev.playing && s.playing) return showActivity(`${who} さんが再生しました`);
    const exp = prev.playing ? prev.pos + (s.at - prev.at) / 1000 : prev.pos;
    if (Math.abs(s.pos - exp) > 2) showActivity(`${who} さんが位置を変えました`);
  }
  R.on("state", () => {
    const s = R.state;
    // 見た動画の記録(自分用・このPCだけ)
    if (s?.videoId && !s.idle && s.videoId !== prevState?.videoId) SO.watchlog.add({ videoId: s.videoId, title: s.title, room: R.code });
    detectActivity(prevState, s); prevState = s && { ...s }; renderNow(); renderDock();
  });

  // ---- URL: 「＋ URLを貼る」→ 欄が伸びる → 貼るとプレビュー →「今すぐ/次に/最後に」 ----
  let pending = null; // { videoId, start }
  function openUrl() {
    $("urlOpen").hidden = true;
    const u = $("url");
    u.hidden = false;
    requestAnimationFrame(() => { u.classList.add("open"); u.focus(); });
  }
  function closeUrl() {
    const u = $("url");
    u.value = ""; u.classList.remove("open"); u.hidden = true;
    $("urlOpen").hidden = false;
    pending = null; $("preview").hidden = true;
  }
  async function showPreview() {
    const v = SO.parseYouTube($("url").value);
    if (!v) { pending = null; $("preview").hidden = true; return; }
    if (pending?.videoId === v.videoId) return;
    pending = v;
    $("pvThumb").style.backgroundImage = `url(${meta.thumb(v.videoId)})`;
    $("pvTitle").textContent = meta.get(v.videoId).title;
    $("addNow").disabled = !R.can("playNow");
    $("addNext").disabled = $("addEnd").disabled = !R.can("add");
    $("preview").hidden = false;
    const title = await meta.title(v.videoId);
    if (pending?.videoId === v.videoId) $("pvTitle").textContent = title;
  }
  async function sendPending(where) {
    if (!pending) { ui.toast("YouTube の動画 URL を貼り付けてください"); return; }
    const v = pending;
    closeUrl();
    const title = await meta.title(v.videoId);
    if (where === "now") R.send({ t: "playNow", videoId: v.videoId, pos: v.start, title });
    else R.send({ t: "add", items: [{ videoId: v.videoId, title }], where });
  }
  $("urlOpen").onclick = openUrl;
  $("url").addEventListener("input", showPreview);
  $("url").addEventListener("keydown", (e) => {
    if (e.key === "Enter") { e.preventDefault(); if (R.can("add")) sendPending("end"); }
    if (e.key === "Escape") closeUrl();
  });
  $("url").addEventListener("blur", () => setTimeout(() => { if (!$("url").value && !$("url").hidden) closeUrl(); }, 150));
  $("addNow").onclick = () => sendPending("now");
  $("addNext").onclick = () => sendPending("next");
  $("addEnd").onclick = () => sendPending("end");
  $("pvClose").onclick = closeUrl;

  // ---- タブ ----
  document.querySelectorAll("#tabs .tab").forEach((b) => (b.onclick = () => {
    document.querySelectorAll("#tabs .tab").forEach((x) => x.classList.toggle("active", x === b));
    for (const t of ["queue", "mylist", "history", "search"]) $("tab-" + t).hidden = t !== b.dataset.tab;
  }));

  // 検索などから動画を選んだとき: URL欄を開いてプレビューを出す(今すぐ/次に/最後に を選んでもらう)
  SO.pickVideo = (videoId) => {
    if (!R.can("add")) { ui.toast("この部屋では動画を追加できません"); return; }
    openUrl();
    $("url").value = `https://youtu.be/${videoId}`;
    showPreview();
  };

  // ---- 再生リスト(部屋で共有) ----
  const seen = new Set();   // 一度表示した行(新しく増えた行だけをふわっと出す)
  let seenReady = false;
  let undo = null;          // 消した直後の「元に戻す」 { item, index, until }
  let undoTimer = null;
  const UNDO_MS = 8000;

  function undoRow() {
    const left = Math.max(0, undo.until - Date.now());
    const ring = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    ring.setAttribute("viewBox", "0 0 24 24"); ring.setAttribute("class", "ring"); ring.setAttribute("aria-hidden", "true");
    ring.innerHTML = `<circle class="bg" cx="12" cy="12" r="10"/><circle class="fg" cx="12" cy="12" r="10" style="animation-duration:${UNDO_MS}ms;animation-delay:-${UNDO_MS - left}ms"/>`;
    const it = undo.item, index = undo.index;
    return el("div", { class: "undoRow" }, ring,
      el("span", { class: "txt" }, `「${meta.get(it.videoId, it.title).title}」を削除しました`),
      el("button", { class: "small primary", onclick: () => {
        R.send({ t: "restore", videoId: it.videoId, title: it.title, index });
        clearUndo();
      } }, "元に戻す"));
  }
  function clearUndo() { undo = null; clearTimeout(undoTimer); renderQueue(); }

  function renderQueue() {
    const q = R.lists.queue;
    $("queueCount").textContent = q.length || "";
    const tools = el("div", { class: "toolbar" },
      el("span", { class: "note" }, q.length ? `${q.length}件` : ""),
      R.lists.canUndoClear && R.can("clear") ? el("button", { class: "small", onclick: () => R.send({ t: "undoClear" }) }, "全消去を元に戻す") : null,
      R.can("clear") && q.length ? el("button", { class: "small ghost danger", onclick: async () => {
        if (await ui.confirm(`再生リストの ${q.length} 件をすべて消しますか？`, "全部消す", true)) R.send({ t: "clear" });
      } }, "全消去") : null);
    const rows = q.map((it, i) => {
      const canRemove = R.can(it.mine ? "removeOwn" : "removeAny");
      const fresh = seenReady && !seen.has(it.id);
      seen.add(it.id);
      return itemRow(it.videoId, it.title, {
        idx: i + 1, fresh,
        by: it.by + (it.mine ? "（自分）" : ""),
        onOpen: () => ui.menu(meta.get(it.videoId, it.title).title, [
          { label: "今すぐ再生", disabled: !R.can("playNow"), onClick: () => R.send({ t: "playNow", videoId: it.videoId, title: it.title }) },
          { label: "ひとつ上へ", disabled: !R.can("move") || i === 0, onClick: () => R.send({ t: "move", itemId: it.id, to: i - 1 }) },
          { label: "ひとつ下へ", disabled: !R.can("move") || i === q.length - 1, onClick: () => R.send({ t: "move", itemId: it.id, to: i + 1 }) },
          { label: "一番下へ", disabled: !R.can("move") || i === q.length - 1, onClick: () => R.send({ t: "move", itemId: it.id, to: q.length - 1 }) },
          { label: `マイリスト「${mylists.selected()?.name}」に保存`, onClick: () => saveToMylist([it.videoId]) },
        ]),
        buttons: [
          el("button", { disabled: !R.can("move") || i === 0, onclick: () => R.send({ t: "move", itemId: it.id, to: 0 }) }, "次に"),
          el("button", { class: "danger", disabled: !canRemove, onclick: () => R.send({ t: "remove", itemId: it.id }) }, "削除"),
        ],
      });
    });
    seenReady = true;
    if (undo) rows.splice(Math.min(undo.index, rows.length), 0, undoRow());
    $("tab-queue").replaceChildren(tools, ...(rows.length ? rows : [el("div", { class: "empty-note" }, "まだ何も入っていません。下の「＋ URLを貼る」か、マイリストから入れてください")]));
    renderHeader();
  }
  // 削除の「元に戻す」は、消した行の場所に出す(消した本人にだけ)
  R.on("removed", (m) => {
    undo = { item: m.item, index: m.index, until: Date.now() + UNDO_MS };
    clearTimeout(undoTimer);
    undoTimer = setTimeout(clearUndo, UNDO_MS);
    renderQueue();
  });
  R.on("lobby", () => { seen.clear(); seenReady = false; undo = null; clearTimeout(undoTimer); closeUrl(); });

  // ---- マイリスト(自分用・このPCに保存) ----
  function saveToMylist(videoIds) {
    const l = mylists.selected();
    if (!l) return;
    const btn = SO.motion.pressed();
    if (mylists.addItems(l.id, videoIds)) {
      if (btn?.classList.contains("mlBtn")) { btn.classList.add("saved"); SO.motion.saved(btn); }
      else ui.toast(`マイリスト「${l.name}」に保存しました`, null, 2500);
      // 同じ動画のほかの行のボタンも「保存済み」に
      document.querySelectorAll(".mlBtn:not(.saved)").forEach((b) => {
        if (videoIds.includes(b.dataset.vid)) { b.classList.add("saved"); b.replaceChildren(...SO.motion.starLabel("保存済み")); }
      });
    } else {
      if (btn) SO.motion.nudge(btn);
      ui.toast(`マイリスト「${l.name}」に登録済みです`, null, 2500);
    }
  }
  async function addToMylistFromInput(input) {
    const v = SO.parseYouTube(input.value);
    if (!v) { ui.toast("YouTube の動画 URL を貼り付けてください"); return; }
    input.value = "";
    const l = mylists.selected();
    if (!mylists.addItems(l.id, [v.videoId])) { ui.toast(`マイリスト「${l.name}」に登録済みです`, null, 2500); return; }
    meta.title(v.videoId);
  }
  async function sendList(where) {
    const l = mylists.selected();
    if (!l || l.items.length === 0) return;
    if (l.items.length >= 30 && !(await ui.confirm(`「${l.name}」の ${l.items.length} 件を再生リストに入れますか？`, "入れる"))) return;
    R.send({ t: "add", items: await withTitles(l.items.map((x) => x.videoId)), where });
    ui.toast(`「${l.name}」の ${l.items.length} 件を再生リストに入れました`, null, 2500);
  }

  function renderMylist(box = $("tab-mylist"), inRoom = true) {
    const l = mylists.selected();
    // マイリストを選ぶ。ドロップダウン(select)は開いた一覧が別ウィンドウになり VR に映らないため、ページ内のメニューで選ぶ
    const sel = el("button", { class: "listPick", "aria-label": "マイリストを選ぶ",
      onclick: () => ui.menu("マイリストを選ぶ", mylists.all().map((x) => ({
        label: `${x.id === l?.id ? "✓ " : ""}${x.name}（${x.items.length}）`,
        onClick: () => mylists.select(x.id),
      }))) },
      el("span", {}, l ? `${l.name}（${l.items.length}）` : ""), el("span", { class: "caret", "aria-hidden": "true" }, "▾"));
    const listMenu = () => ui.menu(`マイリスト「${l.name}」`, [
      { label: "名前を変える", onClick: async () => { const n = await ui.prompt("新しい名前", l.name); if (n) mylists.rename(l.id, n); } },
      { label: "複製する", onClick: () => mylists.duplicate(l.id) },
      { label: "このマイリストを削除", danger: true, onClick: async () => {
        if (await ui.confirm(`マイリスト「${l.name}」(${l.items.length}件)を削除しますか？`, "削除", true)) mylists.remove(l.id);
      } },
    ]);
    const urlIn = el("input", { placeholder: "URL を貼ってマイリストに追加", "aria-label": "マイリストに追加する URL" });
    urlIn.addEventListener("keydown", (e) => { if (e.key === "Enter") addToMylistFromInput(urlIn); });

    const tools = [
      el("div", { class: "toolbar" }, sel,
        el("button", { class: "small", onclick: async () => { const n = await ui.prompt("新しいマイリストの名前", "", "例: 作業用BGM"); if (n) mylists.create(n); } }, "＋ 新規"),
        el("button", { class: "small", onclick: listMenu, "aria-label": "マイリストの操作" }, "︙")),
      el("div", { class: "toolbar" }, urlIn,
        el("button", { class: "small", onclick: () => addToMylistFromInput(urlIn) }, "追加"),
        inRoom ? el("button", { class: "small", disabled: !R.state?.videoId, onclick: () => saveToMylist([R.state.videoId]) }, "今の動画") : null),
      inRoom ? el("div", { class: "toolbar" },
        el("button", { class: "primary", style: "flex:1", disabled: !R.can("add") || !l?.items.length, onclick: () => sendList("end") }, "全部を最後に追加"),
        el("button", { style: "flex:1", disabled: !R.can("add") || !l?.items.length, onclick: () => sendList("next") }, "全部を次に追加")) : null,
    ];
    const rows = (l?.items || []).map((it, i) => itemRow(it.videoId, "", {
      idx: i + 1,
      onOpen: () => ui.menu(meta.get(it.videoId).title, [
        inRoom && { label: "再生リストの次に入れる", disabled: !R.can("add"), onClick: async () => R.send({ t: "add", items: await withTitles([it.videoId]), where: "next" }) },
        inRoom && { label: "今すぐ再生", disabled: !R.can("playNow"), onClick: async () => R.send({ t: "playNow", videoId: it.videoId, title: await meta.title(it.videoId) }) },
        { label: "ひとつ上へ", disabled: i === 0, onClick: () => mylists.moveItem(l.id, it.id, -1) },
        { label: "ひとつ下へ", disabled: i === l.items.length - 1, onClick: () => mylists.moveItem(l.id, it.id, +1) },
        { label: "マイリストから削除", danger: true, onClick: () => {
          const r = mylists.removeItem(l.id, it.id);
          if (r) ui.toast("マイリストから削除しました", { label: "元に戻す", onClick: () => mylists.restoreItem(l.id, r.item, r.index) }, 8000);
        } },
      ]),
      buttons: inRoom ? [
        el("button", { disabled: !R.can("add"), onclick: async () => {
          R.send({ t: "add", items: await withTitles([it.videoId]), where: "end" });
          ui.toast("再生リストの最後に追加しました", null, 2000);
        } }, "＋ 再生リスト"),
      ] : [
        el("button", { disabled: i === 0, onclick: () => mylists.moveItem(l.id, it.id, -1), "aria-label": "ひとつ上へ" }, "上へ"),
        el("button", { disabled: i === l.items.length - 1, onclick: () => mylists.moveItem(l.id, it.id, +1), "aria-label": "ひとつ下へ" }, "下へ"),
      ],
    }));
    box.replaceChildren(...tools.filter(Boolean), ...(rows.length ? rows : [el("div", { class: "empty-note" }, inRoom ? "このマイリストは空です。URL を貼るか、再生中の動画を追加してください" : "このマイリストは空です。上の欄に YouTube の URL を貼って追加してください")]));
  }

  // ---- 履歴(直近20件) ----
  function renderHistory() {
    // 先頭は今流れている動画(再生を始めた時点で履歴に入る)
    const s = R.state;
    const rows = R.lists.history.map((it, i) => itemRow(it.videoId, it.title, {
      now: i === 0 && s?.videoId === it.videoId && !s.idle,
      by: (i === 0 && s?.videoId === it.videoId && !s.idle ? "再生中・" : "") + it.by,
      buttons: [
        el("button", { disabled: !R.can("add"), onclick: () => R.send({ t: "add", items: [{ videoId: it.videoId, title: it.title }], where: "end" }) }, "＋ 再生リスト"),
        SO.mylistButton(it.videoId),
      ],
    }));
    $("tab-history").replaceChildren(...(rows.length ? rows : [el("div", { class: "empty-note" }, "まだ履歴はありません")]));
  }

  // ---- 更新のタイミング ----
  const renderAll = () => { renderHeader(); renderNow(); renderQueue(); renderMylist(); renderHistory(); renderSync(lastSync); };
  R.on("lists", () => { renderQueue(); renderHistory(); });
  R.on("state", renderHistory);
  R.on("members", renderHeader);
  R.on("role", renderAll);
  mylists.onChange(() => renderMylist());
  SO.renderMylist = renderMylist;
  SO.itemRow = itemRow;
  SO.saveToMylist = saveToMylist;
  // 「☆ マイリスト」ボタン(選んでいるマイリストに入っていれば「★ 保存済み」)
  SO.mylistButton = (videoId) => {
    const l = mylists.selected(), saved = !!l && mylists.has(l.id, videoId);
    return el("button", { class: "mlBtn" + (saved ? " saved" : ""), "data-vid": videoId, onclick: () => saveToMylist([videoId]) },
      ...(saved ? SO.motion.starLabel("保存済み") : ["☆ マイリスト"]));
  };
  let metaTimer = null;
  meta.onChange(() => { clearTimeout(metaTimer); metaTimer = setTimeout(renderAll, 200); });
  renderAll();
})();
