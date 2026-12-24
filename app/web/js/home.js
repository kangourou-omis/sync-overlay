// マイページ(部屋に入る前の画面)
//  - はじめての起動ではプロフィールを作る(名前は毎回入れない)
//  - 左: 自分のカード・部屋をつくる/入る・前回の部屋・フレンドコード
//  - 右: マイリストの編集 / 見た動画 / フレンド / 設定
(() => {
  const { $, el, ui, meta } = SO;
  const R = SO.room;
  const F = SO.friends;

  // ---- 写真の位置と大きさの調整(ドラッグで移動、スライダーかホイールで拡大) ----
  //  決定ボタンは置かない。フォームの「保存」を押したときに、そのときの位置と大きさで写真を作る(result())
  function cropper(src, crop, sideButtons) {
    const S = 260;
    const canvas = el("canvas", { width: S, height: S, class: "cropCanvas", "aria-label": "ドラッグで写真の位置を調整" });
    const zoom = el("input", { type: "range", min: 1, max: 4, step: 0.01, value: crop?.z || 1, "aria-label": "写真の大きさ" });
    const st = { x: crop?.x || 0, y: crop?.y || 0, z: crop?.z || 1 };
    const img = new Image();
    const clamp = () => {
      const g = SO.cropGeom(img, S, st);
      const mx = (g.w - S) / 2 / S, my = (g.h - S) / 2 / S;
      st.x = Math.max(-mx, Math.min(mx, st.x)); st.y = Math.max(-my, Math.min(my, st.y));
    };
    const draw = () => {
      if (!img.width) return;
      clamp();
      const c = canvas.getContext("2d"), g = SO.cropGeom(img, S, st);
      c.clearRect(0, 0, S, S);
      c.drawImage(img, g.x, g.y, g.w, g.h);
      c.fillStyle = "rgba(10,12,30,.62)";
      c.beginPath(); c.rect(0, 0, S, S); c.arc(S / 2, S / 2, S / 2 - 2, 0, Math.PI * 2, true); c.fill();
      c.strokeStyle = "rgba(238,240,255,.85)"; c.lineWidth = 2;
      c.beginPath(); c.arc(S / 2, S / 2, S / 2 - 2, 0, Math.PI * 2); c.stroke();
    };
    img.onload = draw;
    img.src = src;
    let last = null;
    canvas.addEventListener("pointerdown", (e) => { canvas.setPointerCapture(e.pointerId); last = { x: e.clientX, y: e.clientY }; });
    canvas.addEventListener("pointermove", (e) => {
      if (!last) return;
      const r = canvas.getBoundingClientRect(), k = S / r.width;
      st.x += ((e.clientX - last.x) * k) / S; st.y += ((e.clientY - last.y) * k) / S;
      last = { x: e.clientX, y: e.clientY }; draw();
    });
    canvas.addEventListener("pointerup", () => (last = null));
    canvas.addEventListener("wheel", (e) => {
      e.preventDefault();
      st.z = Math.max(1, Math.min(4, st.z * (e.deltaY < 0 ? 1.08 : 1 / 1.08))); zoom.value = st.z; draw();
    }, { passive: false });
    zoom.addEventListener("input", () => { st.z = Number(zoom.value); draw(); });
    const box = el("div", { class: "cropper" },
      canvas,
      el("div", { class: "cropSide" },
        el("p", { class: "muted", style: "margin:0;font-size:13px" }, "ドラッグで位置、スライダーかホイールで大きさを調整します。丸の中がアイコンになります。"),
        el("label", { class: "field" }, el("span", {}, "大きさ"), zoom),
        el("div", { class: "pfPhoto" }, ...sideButtons)));
    // いまの位置と大きさで作ったアイコン(画像の読み込み前なら null)
    box.result = () => (img.width ? { icon: SO.renderIcon(img, st), crop: { ...st } } : null);
    return box;
  }

  // ---- 利用規約・プライバシーポリシーへの同意(内容を変えたら版を上げて、もう一度同意してもらう) ----
  const TERMS_VERSION = "2026-12-17";
  const agreed = () => localStorage.getItem("agreedTerms") === TERMS_VERSION;
  const setAgreed = () => localStorage.setItem("agreedTerms", TERMS_VERSION);
  const legalLinks = () => [
    el("a", { href: SO.LEGAL_BASE + "/terms.html", target: "_blank", rel: "noopener" }, "利用規約"), "と",
    el("a", { href: SO.LEGAL_BASE + "/privacy.html", target: "_blank", rel: "noopener" }, "プライバシーポリシー"),
  ];
  // すでにプロフィールがあるのに、まだ(今の版に)同意していない人へ
  async function askConsent() {
    while (!agreed()) {
      await ui.custom([
        el("h3", {}, "利用規約とプライバシーポリシー"),
        el("p", { style: "margin:0" }, "このアプリを使うには、", ...legalLinks(), "への同意が必要です。YouTube の動画は YouTube の利用規約に従って再生されます。"),
        el("div", { class: "btns" }, el("button", { class: "primary", onclick: () => { setAgreed(); ui.close(); } }, "同意する")),
      ]);
    }
  }

  // ---- プロフィールの入力欄(はじめての起動と、編集の両方で使う) ----
  function profileForm(p, onDone, doneLabel, needConsent = false) {
    const cur = { name: p?.name || "", color: p?.color || SO.COLORS[0], photo: p?.photo || null, photoSrc: p?.photoSrc || null, crop: p?.crop || null };
    const nameIn = el("input", { value: cur.name, maxlength: 24, placeholder: "名前", "aria-label": "名前", autocomplete: "off" });
    const preview = el("span", { class: "pfPreview" });
    const msg = el("p", { class: "msg" });
    const file = el("input", { type: "file", accept: "image/*", hidden: true });
    const photoBtn = el("button", { class: "small", onclick: () => file.click() }, "写真を選ぶ");
    const clearBtn = el("button", { class: "small ghost", onclick: () => { cur.photo = cur.photoSrc = cur.crop = null; draw(); } }, "写真を外す");
    const adjustBtn = el("button", { class: "small", onclick: () => openCrop(cur.photoSrc || cur.photo, cur.crop) }, "位置と大きさを調整");
    const cropBox = el("div", { hidden: true });
    let top; // 写真とボタンの段(調整中は隠す)
    let cropping = null; // 調整中の写真 { src, box }
    function openCrop(src, crop) {
      const box = cropper(src, crop, [
        el("button", { class: "small", onclick: () => file.click() }, "写真を選び直す"),
        el("button", { class: "small ghost", onclick: () => { cur.photo = cur.photoSrc = cur.crop = null; closeCrop(); } }, "写真を外す"),
      ]);
      cropping = { src, box };
      cropBox.replaceChildren(box);
      cropBox.hidden = false; top.hidden = true;
    }
    function closeCrop() { cropping = null; cropBox.replaceChildren(); cropBox.hidden = true; top.hidden = false; draw(); }
    // 調整中の写真を、いまの位置と大きさで確定する(保存のとき)
    function applyCrop() {
      const r = cropping?.box.result();
      if (r) { cur.photo = r.icon; cur.photoSrc = cropping.src; cur.crop = r.crop; }
    }
    const swatches = el("div", { class: "swatches", role: "radiogroup", "aria-label": "アイコンの色" });
    function draw() {
      cur.name = nameIn.value.trim();
      preview.replaceChildren(SO.avatarEl({ ...cur, name: cur.name || "?", self: true }, false, 72));
      swatches.replaceChildren(...SO.COLORS.map((c) => el("button", {
        class: "swatch" + (c === cur.color ? " on" : ""), style: `background:${c}`, role: "radio", "aria-checked": String(c === cur.color), "aria-label": c,
        onclick: () => { cur.color = c; draw(); },
      })));
      clearBtn.hidden = adjustBtn.hidden = !cur.photo;
    }
    nameIn.addEventListener("input", draw);
    file.addEventListener("change", async () => {
      if (!file.files[0]) return;
      try { openCrop(await SO.loadImage(file.files[0]), null); } catch { msg.textContent = "この画像は読み込めませんでした"; }
      file.value = "";
    });
    const consent = el("input", { type: "checkbox" });
    const done = el("button", { class: "primary", onclick: () => {
      cur.name = nameIn.value.trim();
      if (!cur.name) { msg.textContent = "名前を入れてください"; return; }
      if (needConsent && !consent.checked) { msg.textContent = "利用規約とプライバシーポリシーへの同意が必要です"; return; }
      if (needConsent) setAgreed();
      applyCrop();
      onDone({ ...cur });
    } }, doneLabel);
    nameIn.addEventListener("keydown", (e) => { if (e.key === "Enter") done.click(); });
    draw();
    top = el("div", { class: "pfTop" }, preview, el("div", { class: "pfPhoto" }, photoBtn, adjustBtn, clearBtn, file,
      el("small", { class: "muted" }, "写真は96pxに小さくして、同じ部屋の人とフレンドにだけ送られます")));
    const form = el("div", { class: "pfForm" }, top, cropBox,
      el("label", { class: "field" }, el("span", {}, "名前（部屋の参加者に表示されます）"), nameIn),
      el("div", { class: "field" }, el("span", {}, "アイコンの色"), swatches),
      needConsent ? el("label", { class: "opt" }, consent, el("div", {}, ...legalLinks(), "に同意する",
        el("small", {}, "YouTube の動画は YouTube の利用規約に従って再生されます"))) : null,
      msg, done);
    form.openCrop = openCrop; // 自動テスト用
    return form;
  }

  // ---- 画面の切り替え ----
  function show() {
    const p = SO.profile.get();
    $("setup").hidden = !!p;
    $("home").hidden = !p;
    if (!p) {
      $("setupForm").replaceChildren(profileForm(null, (np) => { SO.profile.set(np); show(); }, "はじめる", true));
      return;
    }
    if (!agreed()) askConsent();
    renderSide();
    renderTab();
  }

  function renderSide() {
    const p = SO.profile.get();
    $("meAvatar").replaceChildren(SO.avatarEl({ ...p, self: true }, false, 56));
    $("meName").textContent = p.name;
    const last = localStorage.getItem("lastRoom");
    $("lastRoom").hidden = !last;
    $("lastRoom").textContent = "前回の部屋に戻る"; // 部屋コードは見せない(覚えておく必要がないため)
    $("myFriendCode").textContent = SO.fmtCode(SO.identity.get().code);
  }
  $("editProfile").onclick = () => {
    ui.custom([el("h3", {}, "プロフィールを編集"),
      profileForm(SO.profile.get(), (np) => { SO.profile.set(np); ui.close(); renderSide(); }, "保存"),
      el("div", { class: "btns" }, el("button", { class: "ghost", onclick: () => ui.close() }, "やめる"))]);
  };
  $("lastRoom").onclick = () => R.enter(localStorage.getItem("lastRoom"));
  $("copyFriendCode").onclick = () => { navigator.clipboard?.writeText(SO.fmtCode(SO.identity.get().code)); SO.motion.copied($("copyFriendCode")); };

  // ---- タブ ----
  let tab = "mylist";
  document.querySelectorAll("#homeTabs .tab").forEach((b) => (b.onclick = () => {
    tab = b.dataset.htab;
    document.querySelectorAll("#homeTabs .tab").forEach((x) => x.classList.toggle("active", x === b));
    for (const t of ["mylist", "watched", "friends", "settings"]) $("h-" + t).hidden = t !== tab;
    renderTab();
  }));
  function renderTab() {
    if ($("home").hidden) return;
    if (tab === "mylist") SO.renderMylist($("h-mylist"), false);
    if (tab === "watched") renderWatched();
    if (tab === "friends") renderFriends();
    if (tab === "settings") renderSettings();
  }

  // ---- 見た動画 ----
  const fmtWhen = (t) => {
    const d = new Date(t), now = new Date();
    const hm = `${d.getHours()}:${String(d.getMinutes()).padStart(2, "0")}`;
    return d.toDateString() === now.toDateString() ? `今日 ${hm}` : `${d.getMonth() + 1}/${d.getDate()} ${hm}`;
  };
  function renderWatched() {
    const list = SO.watchlog.all();
    const tools = el("div", { class: "toolbar" },
      el("span", { class: "note" }, list.length ? `${list.length}件（このPCにだけ保存）` : ""),
      list.length ? el("button", { class: "small ghost danger", onclick: async () => {
        if (await ui.confirm("見た動画の記録をすべて消しますか？", "消す", true)) SO.watchlog.clear();
      } }, "記録を消す") : null);
    const rows = list.map((w) => SO.itemRow(w.videoId, w.title, {
      by: fmtWhen(w.at), // 部屋コードは出さない(部屋は誰もいなくなると消えるので、後から見ても使えない)
      buttons: [SO.mylistButton(w.videoId)],
    }));
    $("h-watched").replaceChildren(tools, ...(rows.length ? rows : [el("div", { class: "empty-note" }, "部屋で見た動画がここに残ります")]));
  }
  SO.watchlog.onChange(() => { if (tab === "watched") renderTab(); });

  // ---- フレンド ----
  function renderFriends() {
    const box = $("h-friends");
    const codeIn = el("input", { placeholder: "相手のフレンドコード(例: K7Q2-XM4P)", "aria-label": "相手のフレンドコード", maxlength: 9, autocomplete: "off" });
    const send = () => {
      const c = codeIn.value.replace(/[^A-Za-z0-9]/g, "").toUpperCase();
      if (!/^[A-Z0-9]{8}$/.test(c)) { ui.toast("フレンドコードは8文字です"); return; }
      if (c === SO.identity.get().code) { ui.toast("自分のコードです"); return; }
      if (F.request(c)) { codeIn.value = ""; ui.toast("フレンド申請を送りました", null, 2500); }
    };
    codeIn.addEventListener("keydown", (e) => { if (e.key === "Enter") send(); });
    const section = (title, nodes) => nodes.length ? [el("h4", { class: "secTitle" }, title), ...nodes] : [];
    const row = (who, sub, ...buttons) => el("div", { class: "frow" }, SO.avatarEl(who, false, 44), el("div", { class: "info" },
      el("div", { class: "title" }, who.name), sub ? el("div", { class: "sub" }, sub) : null), el("div", { class: "frBtns" }, buttons));
    box.replaceChildren(...[
      el("p", { class: "muted", style: "margin:4px 0 8px" }, "フレンドになると、部屋の中から招待を送り合えます。オンラインかどうかや、どの部屋にいるかは表示されません。"),
      el("div", { class: "toolbar" }, codeIn, el("button", { class: "primary", onclick: send }, "申請する")),
      F.ready ? null : el("p", { class: "muted" }, SO.motion.dotRing(), " フレンドのサーバーにつないでいます…"),
      ...section(`届いた申請（${F.incoming.length}）`, F.incoming.map((f) => row({ name: f.name }, SO.fmtCode(f.code),
        el("button", { class: "small primary", onclick: () => F.accept(f.code) }, "承認"),
        el("button", { class: "small ghost", onclick: () => F.decline(f.code) }, "断る")))),
      ...section(`フレンド（${F.friends.length}）`, F.friends.map((f) => row(F.who(f.code, f.name), SO.fmtCode(f.code),
        el("button", { class: "small ghost danger", onclick: async () => {
          if (await ui.confirm(`${f.name} さんをフレンドから削除しますか？\n相手のフレンド一覧からも消えます。`, "削除", true)) F.remove(f.code);
        } }, "削除")))),
      ...section(`送った申請（${F.sent.length}）`, F.sent.map((c) => row({ name: SO.fmtCode(c) }, "相手の承認待ち",
        el("button", { class: "small ghost", onclick: () => F.cancel(c) }, "取り消す")))),
      F.ready && !F.friends.length && !F.incoming.length && !F.sent.length
        ? el("div", { class: "empty-note" }, "左下の自分のフレンドコードを相手に教えるか、相手のコードを入れて申請してください") : null,
    ].filter(Boolean));
  }
  F.onChange(() => {
    const badge = $("friendBadge"), n = F.incoming.length;
    if (n > (Number(badge.textContent) || 0)) SO.motion.pop(badge); // 申請が増えたら弾む
    badge.textContent = n || "";
    if (tab === "friends") renderTab();
  });

  // ---- 設定 ----
  function renderSettings() {
    const s = SO.settings.get();
    const vol = el("input", { type: "range", min: 0, max: 100, value: s.volume, "aria-label": "音量" });
    const volText = el("span", { class: "muted" }, `${s.volume}`);
    vol.addEventListener("input", () => { volText.textContent = vol.value; SO.settings.set({ volume: Number(vol.value) }); });
    const mode = (v, label, desc) => el("label", { class: "opt" },
      el("input", { type: "radio", name: "defMode", checked: s.defaultMode === v, onchange: () => SO.settings.set({ defaultMode: v }) }),
      el("div", {}, label, el("small", {}, desc)));
    const photos = el("input", { type: "checkbox", class: "switch", checked: s.showPhotos, onchange: () => SO.settings.set({ showPhotos: photos.checked }) });
    $("h-settings").replaceChildren(el("div", { class: "settings" },
      el("h4", { class: "secTitle" }, "音量"),
      el("div", { class: "volRow" }, vol, volText),
      el("p", { class: "muted note2" }, "部屋に入ったときの動画の音量です。部屋の中でもここで変えた値が使われます。"),
      el("h4", { class: "secTitle" }, "部屋をつくるときの決まり"),
      mode("open", "みんなで（おすすめ）", "ゲストも再生・停止・シーク・スキップ・並び替えができる"),
      mode("host", "ホスト中心", "ゲストは再生リストへの追加と、自分が入れた動画の削除だけ"),
      el("h4", { class: "secTitle" }, "表示"),
      el("label", { class: "opt" }, photos, el("div", {}, "ほかの人のアイコン写真を表示する", el("small", {}, "オフにすると、色と頭文字だけで表示します"))),
      ...vrSection(s),
      ...updateSection(),
      ...dataSection(),
    ));
  }

  // アプリのバージョンと、新しいバージョンの確認(デスクトップアプリでだけ。古いアプリでは返事が来ないので出さない)
  function updateSection() {
    const u = SO.update.info;
    if (!u) return [];
    const sw = el("input", { type: "checkbox", class: "switch", checked: !!u.check, onchange: () => SO.update.setCheck(sw.checked) });
    return [
      el("h4", { class: "secTitle verTitle" }, "アプリのバージョン", el("span", { class: "verNum" }, u.current)),
      ...(u.version ? [el("p", { class: "muted note2" }, `新しいバージョン ${u.version} が出ています（ホームの左下から更新できます）`)] : []),
      el("label", { class: "opt" }, sw, el("div", {}, "起動したときに新しいバージョンがあるか確認する",
        el("small", {}, "GitHub に最新バージョンの番号を問い合わせます（送るのはアプリのバージョンだけです）。ダウンロードや入れ替えは自動ではしません"))),
    ];
  }

  // データ: 規約・プライバシーポリシーと、サーバーに保存しているデータの削除
  function dataSection() {
    const base = SO.LEGAL_BASE;
    const del = el("button", { class: "danger", onclick: async () => {
      if (!(await ui.confirm("フレンド機能のデータ（サーバーに保存しているフレンド一覧・名前・アイコン）を削除しますか？ フレンド全員の一覧からも外れ、フレンドコードは新しくなります。元には戻せません。", "削除する", true))) return;
      SO.friends.deleteMyData();
    } }, "フレンド機能のデータを削除");
    return [
      el("h4", { class: "secTitle" }, "データとプライバシー"),
      el("div", { class: "vrRow" },
        el("a", { href: base + "/terms.html", target: "_blank", rel: "noopener" }, "利用規約"),
        el("a", { href: base + "/privacy.html", target: "_blank", rel: "noopener" }, "プライバシーポリシー"),
        el("a", { href: base + "/licenses.html", target: "_blank", rel: "noopener" }, "ライセンス")),
      el("p", { class: "muted note2" }, "マイリスト・見た動画・設定はこのPCの中だけに保存しています。部屋の情報は、部屋に誰もいなくなると消えます。"),
      el("div", { class: "vrRow" }, del),
      el("p", { class: "muted note2" }, "フレンド機能のデータは、最後に使ってから1年たつと自動で消えます。"),
    ];
  }

  // VR表示の設定(SteamVR のオーバーレイ)
  const VR_TEXT = {
    unavailable: "VR表示はデスクトップアプリでだけ使えます",
    disabled: "VR表示はオフです",
    waiting: "SteamVR を起動すると、自動でVRにも表示します",
  };
  let vrLine = null;
  function vrStatusText(st) { return st.message || VR_TEXT[st.state] || ""; }
  function vrSection(s) {
    const st = SO.vr.status;
    vrLine = el("div", { class: "vrStatus", "data-state": st.state }, el("i", { "aria-hidden": "true" }), el("span", {}, vrStatusText(st)));
    if (st.state === "unavailable") return [el("h4", { class: "secTitle" }, "VR表示"), vrLine];
    const slider = (key, label, min, max, step, unit) => {
      const out = el("span", { class: "muted" }, `${s[key].toFixed(2)}${unit}`);
      const input = el("input", { type: "range", min, max, step, value: s[key], "aria-label": label });
      input.addEventListener("input", () => { const v = Number(input.value); out.textContent = `${v.toFixed(2)}${unit}`; SO.settings.set({ [key]: v }); });
      return el("div", { class: "vrRow" }, el("span", { class: "vrLabel" }, label), input, out);
    };
    const on = el("input", { type: "checkbox", class: "switch", checked: s.vrEnabled, onchange: () => SO.settings.set({ vrEnabled: on.checked }) });
    const summon = el("button", { class: "ghost small", onclick: () => { SO.vr.summon(); ui.toast("VRの画面を目の前に呼びました", null, 2500); } }, "目の前に呼ぶ");
    summon.disabled = !["on", "mini"].includes(st.state);
    vrLine.summon = summon;
    const auto = el("input", { type: "checkbox", class: "switch", checked: !!SO.vr.autoLaunch, onchange: () => SO.vr.setAutoLaunch(auto.checked) });
    vrLine.auto = auto;
    return [
      el("h4", { class: "secTitle" }, "VR表示"),
      vrLine,
      el("label", { class: "opt" }, on, el("div", {}, "SteamVR が動いているときにVRへ表示する", el("small", {}, "このアプリの画面をそのままVRの中に浮かべます。SteamVR を勝手に起動することはありません"))),
      el("label", { class: "opt" }, auto, el("div", {}, "SteamVR と一緒に起動する", el("small", {}, "SteamVR を起動すると、このアプリも自動で開きます（SteamVR を閉じると一緒に閉じます）。SteamVR につながったときに登録され、SteamVR の設定 →「起動/終了」からも切り替えられます"))),
      slider("vrWidth", "大きさ", 1, 3, 0.05, "m"),
      slider("vrDistance", "距離", 1, 4, 0.05, "m"),
      slider("vrHeight", "高さ", -0.6, 0.6, 0.05, "m"),
      el("div", { class: "vrRow" }, summon, el("span", { class: "muted" }, "いま向いている方向の正面に開きます（距離・高さを変えたときも移動します）")),
      el("p", { class: "muted note2" }, "VRに表示している間は、このウィンドウを最小化しないでください（最小化すると動画が止まり、VRからも消えます）。"),
    ];
  }
  SO.vr.onChange((st) => {
    if (!vrLine?.isConnected) return;
    vrLine.dataset.state = st.state;
    vrLine.lastChild.textContent = vrStatusText(st);
    if (vrLine.summon) vrLine.summon.disabled = !["on", "mini"].includes(st.state);
    if (vrLine.auto) vrLine.auto.checked = !!SO.vr.autoLaunch;
  });

  // ---- 新しいバージョンのお知らせ(ホーム左下) ----
  function renderUpdate() {
    const u = SO.update.info, box = $("updateBox");
    const show = !!(u?.version && u.url);
    if (!show) { box.hidden = true; return; }
    const wasHidden = box.hidden;
    const p = SO.update.progress;
    const openPage = el("button", { class: "small ghost", onclick: () => window.open(u.url, "_blank", "noopener") }, "ダウンロードページ");
    const STAGE = { download: `ダウンロードしています… ${p?.pct ?? 0}%`, verify: "ファイルを確かめています…", apply: "入れ替えています…", restart: "起動し直します…" };
    let note, buttons;
    if (p && STAGE[p.stage]) {
      // 更新中: 進み具合だけ出す(途中でほかの操作をしないように)
      note = el("small", { class: "muted", role: "status" }, STAGE[p.stage]);
      buttons = [];
    } else if (u.canInstall) {
      note = el("small", { class: p?.stage === "error" ? "upErr" : "muted", role: p?.stage === "error" ? "alert" : null },
        p?.stage === "error" ? p.message : `いまのバージョンは ${u.current} です。「更新する」を押すと、ダウンロードして入れ替え、アプリを起動し直します（マイリストや設定はそのまま残ります）`);
      buttons = [el("button", { class: "small primary", onclick: () => SO.update.install() }, p?.stage === "error" ? "もう一度" : "更新する"), openPage];
    } else {
      // 古いアプリ・書き込めない場所など: 手動で入れ替える
      note = el("small", { class: "muted" }, `いまのバージョンは ${u.current} です。ダウンロードして、展開したフォルダごと入れ替えてください（マイリストや設定はそのまま残ります）`);
      buttons = [el("button", { class: "small primary", onclick: () => window.open(u.url, "_blank", "noopener") }, "ダウンロードページを開く")];
    }
    box.replaceChildren(
      el("div", { class: "upText" }, el("b", {}, `新しいバージョン ${u.version} があります`), note),
      ...(buttons.length ? [el("div", { class: "upBtns" }, ...buttons)] : [])); // null を渡すと「null」と表示されるので渡さない
    box.hidden = false;
    if (wasHidden && !$("home").hidden) SO.motion.pop(box);
  }
  let lastInfo = null;
  SO.update.onChange((info) => {
    renderUpdate();
    if (info !== lastInfo && tab === "settings" && !$("home").hidden) renderSettings();
    lastInfo = info;
  });

  SO.profile.onChange(() => { if (!$("home").hidden) renderSide(); });
  SO.mylists.onChange(() => { if (tab === "mylist" && !$("home").hidden) renderTab(); });
  R.on("lobby", show);
  show();

  // 確認用: ?tab=settings などで最初に開くタブを選ぶ
  const firstTab = new URLSearchParams(location.search).get("tab");
  if (firstTab) document.querySelector(`#homeTabs .tab[data-htab="${CSS.escape(firstTab)}"]`)?.click();

  // 自動テスト用: ?testcrop=1 でプロフィール編集を開き、試験用の画像で調整画面を出す
  if (new URLSearchParams(location.search).get("testcrop") === "1") setTimeout(() => {
    $("editProfile").click();
    const c = document.createElement("canvas"); c.width = 400; c.height = 300;
    const g = c.getContext("2d"); const gr = g.createLinearGradient(0, 0, 400, 300);
    gr.addColorStop(0, "#C9BCFF"); gr.addColorStop(1, "#8FE3C8"); g.fillStyle = gr; g.fillRect(0, 0, 400, 300);
    g.fillStyle = "#1B1F3A"; g.beginPath(); g.arc(200, 150, 60, 0, Math.PI * 2); g.fill();
    setTimeout(() => document.querySelector("#modal .pfForm").openCrop(c.toDataURL("image/jpeg"), { x: 0.05, y: 0, z: 1.4 }), 300);
  }, 2000);
})();
