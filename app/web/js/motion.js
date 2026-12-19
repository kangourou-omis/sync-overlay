// 画面の動き。
//  2026-12-17 「ふわっと光る」で決定 → 2026-12-19 ユーザー「AIっぽい、人間みを」→ 比較サンプルで「手ざわり」に決定:
//  ・光らせない、光の粒も出さない(画面の切り替えだけは前に決めた動きのまま)
//  ・物の重さと「ため」: 押すと沈む、動く前に一瞬だけ逆へ、止まるときに少しつぶれる
//  ・毎回ほんの少しだけ違う(角度・強さ・間合いに小さな揺らぎ)
// prefers-reduced-motion のときは動かさない。
(() => {
  const SO = (window.SO ||= {});
  const reduce = matchMedia("(prefers-reduced-motion: reduce)");
  const still = () => reduce.matches;
  const EASE = "cubic-bezier(.2,.8,.2,1)", IN = "cubic-bezier(.5,0,.75,.2)", SETTLE = "cubic-bezier(.3,.9,.3,1)";
  const jit = (n) => (Math.random() * 2 - 1) * n; // 人の手の揺らぎ

  // 質量1・stiffness・damping のバネを計算して CSS の linear() にする
  function spring(stiffness, damping) {
    let x = 0, v = 0, t = 0;
    const dt = 1 / 240, pts = [];
    while (t < 2) {
      v += (-stiffness * (x - 1) - damping * v) * dt; x += v * dt; t += dt;
      pts.push(x);
      if (t > 0.1 && Math.abs(x - 1) < 0.001 && Math.abs(v) < 0.01) break;
    }
    const n = 40, out = ["0"];
    for (let i = 1; i < n; i++) out.push(pts[Math.floor(i / n * pts.length)].toFixed(3));
    out.push("1");
    return { easing: `linear(${out.join(",")})`, duration: Math.round(t * 1000) };
  }
  // 指を離したときの戻り。毎回どれか1つ(少しずつ違う)
  const RELEASE = [spring(700, 26), spring(700, 30), spring(700, 34)];

  // ---- 画面の切り替え(2026-12-17 決定のまま) ----
  let gen = 0;
  function appear(el) {
    if (still()) return;
    el.animate([
      { opacity: 0, transform: "scale(1.03)", filter: "brightness(1.25)" },
      { opacity: 1, transform: "none", filter: "none" },
    ], { duration: 280, easing: EASE });
    const b = document.createElement("div");
    b.className = "bloom";
    document.body.append(b);
    b.animate([{ opacity: 0 }, { opacity: 1, offset: 0.25 }, { opacity: 0 }], { duration: 650, easing: "ease-out" })
      .finished.finally(() => b.remove());
  }
  /** from を隠して to を出す(連続で呼ばれたら最後の指定が勝つ) */
  function swap(from, to) {
    const g = ++gen;
    for (const el of [from, to]) el.getAnimations().forEach((a) => a.cancel());
    if (still() || from.hidden) { from.hidden = true; to.hidden = false; appear(to); return; }
    from.animate([{ opacity: 1, transform: "none" }, { opacity: 0, transform: "scale(.96)" }], { duration: 150, easing: IN, fill: "forwards" })
      .finished.then(() => {
        from.getAnimations().forEach((a) => a.cancel());
        if (g !== gen) return;
        from.hidden = true; to.hidden = false;
        appear(to);
      }).catch(() => {});
  }

  // ---- タブ: 丸が一瞬ためてから移動し、着いて止まる ----
  function pillTabs(bar) {
    if (!bar || bar.querySelector(".tabPill")) return;
    const pill = document.createElement("i");
    pill.className = "tabPill";
    bar.classList.add("hasPill");
    bar.prepend(pill);
    let shown = null;
    const place = (anim) => {
      const t = bar.querySelector(".tab.active:not([hidden])");
      if (!t || !bar.offsetWidth) { pill.style.opacity = "0"; shown = null; return; }
      const to = { left: t.offsetLeft + "px", top: t.offsetTop + "px", width: t.offsetWidth + "px", height: t.offsetHeight + "px" };
      const from = { left: pill.style.left, top: pill.style.top, width: pill.style.width, height: pill.style.height };
      Object.assign(pill.style, to, { opacity: "1" });
      if (anim && shown && shown !== t && !still()) {
        const l0 = parseFloat(from.left) || 0, l1 = t.offsetLeft, dir = Math.sign(l1 - l0) || 1;
        pill.animate([
          { ...from, scale: "1", easing: "ease-out" },
          { ...from, left: l0 - dir * 3 + "px", scale: ".96 1", offset: 0.2, easing: SETTLE }, // ため
          { ...to, scale: "1" },
        ], { duration: 300 + Math.min(160, Math.abs(l1 - l0) / 100 * 40) });
      }
      shown = t;
    };
    new MutationObserver(() => place(true)).observe(bar, { subtree: true, attributes: true, attributeFilter: ["class", "hidden"] });
    new ResizeObserver(() => place(false)).observe(bar);
    requestAnimationFrame(() => place(false));
  }

  // ---- タブの中身: 出てきたら上から順に浮かび上がる ----
  function staggerOnShow(body) {
    let wasHidden = body.hidden;
    new MutationObserver(() => {
      const nowHidden = body.hidden;
      if (wasHidden && !nowHidden) stagger(body);
      wasHidden = nowHidden;
    }).observe(body, { attributes: true, attributeFilter: ["hidden"] });
  }
  function stagger(box) {
    if (still()) return;
    requestAnimationFrame(() => {
      const items = [...box.children].filter((c) => c.offsetParent !== null).slice(0, 12);
      items.forEach((el, k) => el.animate([
        { opacity: 0, transform: "translateY(10px)" },
        { opacity: 1, transform: "none" },
      ], { duration: 280, delay: k * 45 + jit(8), easing: EASE, fill: "backwards" }));
    });
  }

  // ---- ボタン: 押すと沈み、離すと戻る(光らない) ----
  let lastPress = null, lastPressAt = 0, held = null;
  document.addEventListener("pointerdown", (e) => {
    const b = e.target.closest?.("button");
    if (b) { lastPress = b; lastPressAt = Date.now(); }
    if (still() || !b || b.disabled || b.closest(".hasPill")) return;
    held = b;
    b._sink?.cancel();
    b._sink = b.animate([{ translate: "0 0", filter: "brightness(1)" }, { translate: "0 2px", filter: "brightness(.92)" }],
      { duration: 60, easing: "ease-out", fill: "forwards" });
  }, true);
  const release = () => {
    const b = held; held = null;
    if (!b?._sink) return;
    b._sink.cancel(); b._sink = null;
    b.animate([{ translate: "0 2px", filter: "brightness(.92)" }, { translate: "0 0", filter: "brightness(1)" }],
      RELEASE[Math.floor(Math.random() * RELEASE.length)]);
  };
  document.addEventListener("pointerup", release, true);
  document.addEventListener("pointercancel", release, true);

  // ---- スイッチ: 一瞬逆へためて進み、端で少しつぶれる ----
  document.addEventListener("change", (e) => {
    const s = e.target;
    if (still() || !s.matches?.("input.switch")) return;
    const on = s.checked;
    const [a, back, b] = on ? ["0 0", "-2px 0", "18px 0"] : ["18px 0", "20px 0", "0 0"];
    s.animate([
      { translate: a, easing: "ease-out" },
      { translate: back, offset: 0.18, easing: SETTLE },
      { translate: b },
    ], { duration: 260, pseudoElement: "::before" });
    s.animate([
      { scale: "1 1" }, { scale: "1 1", offset: 0.6 }, { scale: ".86 1.08", offset: 0.75 }, { scale: "1 1" },
    ], { duration: 360, pseudoElement: "::before" });
  });

  // いま押されたボタン(クリックの処理から、どのボタンを動かすか知るため)
  const pressed = () => (Date.now() - lastPressAt < 1500 && lastPress?.isConnected ? lastPress : null);

  // ---- 再生 ⇄ 一時停止: アイコンが軽く押し込まれて入れ替わる ----
  function iconSwap(svg) {
    if (still() || !svg) return;
    svg.animate([
      { scale: ".6", rotate: `${jit(8)}deg`, opacity: 0.4, easing: "ease-out" },
      { scale: "1.06", rotate: "0deg", opacity: 1, offset: 0.65, easing: SETTLE },
      { scale: "1", rotate: "0deg", opacity: 1 },
    ], { duration: 240 });
  }

  // ---- 現れる(バッジ・参加者のアイコン): 少し上から落ちて、着地で少しつぶれる ----
  function pop(el, delay = 0) {
    if (still() || !el) return;
    el.animate([
      { translate: "0 -10px", scale: ".7", opacity: 0, easing: "cubic-bezier(.5,0,.9,.5)" },
      { translate: "0 0", scale: "1.06 .94", opacity: 1, offset: 0.6, easing: SETTLE },
      { translate: "0 0", scale: "1", opacity: 1 },
    ], { duration: 340 + jit(30), delay: Math.max(0, delay + jit(25)), fill: "backwards" });
  }

  // ---- ハンコを押すように入る(保存の★・コピーのチェック) ----
  function stamp(el) {
    if (still() || !el) return;
    el.animate([
      { scale: "1.9", rotate: `${-14 + jit(6)}deg`, opacity: 0, easing: "ease-in" },
      { scale: ".92", rotate: `${3 + jit(2)}deg`, opacity: 1, offset: 0.6, easing: "ease-out" },
      { scale: "1", rotate: "0deg", opacity: 1 },
    ], { duration: 320 });
  }
  const wobble = (btn) => { if (!still()) btn.animate([{ rotate: "0deg" }, { rotate: `${jit(1.5)}deg` }, { rotate: "0deg" }], { duration: 250 }); };

  // ---- 一時的に表示を変える(コピー済み)。ms 後に元へ戻す。after を渡すと元の代わりにそれを出す ----
  function flash(btn, nodes, ms = 2000, after = null) {
    if (!btn) return;
    if (!btn._orig) btn._orig = [...btn.childNodes];
    clearTimeout(btn._flashT);
    btn.replaceChildren(...nodes);
    btn.classList.add("flashed");
    btn._flashT = setTimeout(() => { btn.replaceChildren(...(after || btn._orig)); btn._orig = null; btn.classList.remove("flashed"); }, ms);
  }
  const svgIcon = (d) => {
    const ns = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(ns, "svg");
    svg.setAttribute("viewBox", "0 0 24 24"); svg.setAttribute("aria-hidden", "true"); svg.classList.add("fx");
    const p = document.createElementNS(ns, "path"); p.setAttribute("d", d); svg.append(p);
    return svg;
  };
  const CHECK = "M5 12.5l4.5 4.5L19 7.5";
  function copied(btn) {
    if (!btn) return;
    const check = svgIcon(CHECK);
    const label = btn.classList.contains("icon") ? [] : [document.createTextNode("コピー済み")];
    flash(btn, [check, ...label]);
    stamp(check); wobble(btn);
  }

  // ---- マイリストに保存: ★がハンコのように入って「保存済み」になる ----
  const starLabel = (text) => { const s = document.createElement("span"); s.className = "star"; s.textContent = "★"; return [s, document.createTextNode(" " + text)]; };
  function saved(btn) {
    if (!btn) return;
    clearTimeout(btn._flashT); btn._orig = null; btn.classList.remove("flashed");
    btn.replaceChildren(...starLabel("保存済み"));
    stamp(btn.firstChild); wobble(btn);
  }

  // ---- もう済んでいる(保存済みをもう一度押した): ★が軽く沈む ----
  function nudge(btn) {
    if (still() || !btn) return;
    const star = btn.querySelector(".star") || btn;
    star.animate([{ scale: "1", translate: "0 0" }, { scale: ".8", translate: "0 2px" }, { scale: "1", translate: "0 0" }], { duration: 200, easing: "ease-out" });
  }

  // ---- 招待が届いた: お知らせが下から上がって少し行き過ぎ、ベルが小さく揺れる ----
  function ring(box) {
    if (!box) return;
    const bell = svgIcon("M6 16V11a6 6 0 0 1 12 0v5l1.5 2h-15zM10 20a2 2 0 0 0 4 0");
    bell.classList.add("bell");
    box.prepend(bell);
    if (still()) return;
    box.animate([
      { translate: "0 14px", opacity: 0, easing: "ease-out" },
      { translate: "0 -2px", opacity: 1, offset: 0.7, easing: SETTLE },
      { translate: "0 0", opacity: 1 },
    ], { duration: 340 });
    bell.animate([{ rotate: "0deg" }, { rotate: `${-12 + jit(3)}deg` }, { rotate: "8deg" }, { rotate: "0deg" }], { duration: 450, delay: 200, easing: "ease-out" });
  }

  // ---- 読み込み中: 光の粒が順に回る ----
  function dotRing() {
    const r = document.createElement("span");
    r.className = "dotRing"; r.setAttribute("aria-hidden", "true");
    for (let k = 0; k < 8; k++) { const b = document.createElement("b"); b.style.setProperty("--k", k); r.append(b); }
    return r;
  }

  SO.motion = { swap, appear, stagger, iconSwap, pop, flash, copied, saved, nudge, ring, dotRing, pressed, starLabel };

  addEventListener("DOMContentLoaded", () => {
    for (const id of ["homeTabs", "tabs"]) pillTabs(document.getElementById(id));
    document.querySelectorAll(".tabBody").forEach(staggerOnShow);
  });
})();
