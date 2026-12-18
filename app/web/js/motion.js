// 画面の動き(「ふわっと光る」で揃える)。2026-12-17 ユーザーとサンプルで決定:
//  ・ホーム⇔部屋: 今の画面が少し奥へ沈んで消え、次の画面が手前からほんのり光りながら現れる
//  ・タブ: ライラックの丸が押したタブへ滑って移動し、着いたところで少し光る。中身は上から順に浮かび上がる
//  ・ボタン: 押した瞬間、周りがほんのり光って消える
// prefers-reduced-motion のときは動かさない。
(() => {
  const SO = (window.SO ||= {});
  const reduce = matchMedia("(prefers-reduced-motion: reduce)");
  const still = () => reduce.matches;
  const EASE = "cubic-bezier(.2,.8,.2,1)", IN = "cubic-bezier(.5,0,.75,.2)";
  const GLOW = "201,188,255"; // --accent
  const MINT = "143,227,200"; // --ok

  // ---- バネ(2026-12-18 試作ページで決定: ui-moments の見本を Motion のバネで動かしたもの) ----
  // 質量1・stiffness・damping のバネを計算して CSS の linear() にする(ライブラリなしで同じ動き)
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
  const PRESS = spring(520, 14), ICON = spring(380, 18), KNOB = spring(500, 22), PILL = spring(380, 24), POP = spring(420, 16);
  document.documentElement.style.setProperty("--knob-ease", KNOB.easing);
  document.documentElement.style.setProperty("--knob-dur", KNOB.duration + "ms");
  const glow = (el, rgb, size = 22, ms = 700, delay = 0) => el.animate([
    { boxShadow: `0 0 0 0 rgba(${rgb},0)` },
    { boxShadow: `0 0 ${size}px ${Math.round(size / 5)}px rgba(${rgb},.5)`, offset: 0.35 },
    { boxShadow: `0 0 0 0 rgba(${rgb},0)` },
  ], { duration: ms, delay, easing: "ease-out" });

  // ---- 画面の切り替え ----
  let gen = 0;
  function appear(el) {
    if (still()) return;
    el.animate([
      { opacity: 0, transform: "scale(1.03)", filter: "brightness(1.25)" },
      { opacity: 1, transform: "none", filter: "none" },
    ], { duration: 280, easing: EASE });
    // 画面の真ん中からほんのり光が広がって消える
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

  // ---- タブ: 滑って移動する丸 ----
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
        pill.animate([from, to], PILL); // バネで少し行き過ぎて戻る
        pill.animate([
          { boxShadow: `0 0 0 0 rgba(${GLOW},0)` },
          { boxShadow: `0 0 0 4px rgba(${GLOW},.28), 0 0 18px 4px rgba(${GLOW},.35)`, offset: 0.6 },
          { boxShadow: `0 0 0 8px rgba(${GLOW},0), 0 0 26px 8px rgba(${GLOW},0)` },
        ], { duration: 620, delay: 120, easing: "ease-out" });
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
    // 中身を描き直す処理が終わってから(同じタイミングで並べ替えられるため)
    requestAnimationFrame(() => {
      const items = [...box.children].filter((c) => c.offsetParent !== null).slice(0, 12);
      items.forEach((el, k) => el.animate([
        { opacity: 0, transform: "translateY(10px)" },
        { opacity: 1, transform: "none" },
      ], { duration: 280, delay: k * 45, easing: EASE, fill: "backwards" }));
    });
  }

  // ---- ボタン: 押した瞬間バネで少し沈んで戻り、ほんのり光る ----
  let lastPress = null, lastPressAt = 0;
  document.addEventListener("pointerdown", (e) => {
    const b = e.target.closest?.("button");
    if (b) { lastPress = b; lastPressAt = Date.now(); }
    if (still()) return;
    if (!b || b.disabled) return;
    if (!b.closest(".hasPill")) b.animate([{ scale: ".94" }, { scale: "1" }], PRESS);
    b.animate([
      { boxShadow: `0 0 0 0 rgba(${GLOW},0)` },
      { boxShadow: `0 0 0 5px rgba(${GLOW},.32), 0 0 22px 5px rgba(${GLOW},.32)`, offset: 0.3 },
      { boxShadow: `0 0 0 10px rgba(${GLOW},0), 0 0 30px 10px rgba(${GLOW},0)` },
    ], { duration: 420, easing: "ease-out" });
  }, true);

  // いま押されたボタン(クリックの処理から、どのボタンを光らせるか知るため)
  const pressed = () => (Date.now() - lastPressAt < 1500 && lastPress?.isConnected ? lastPress : null);

  // ---- 再生 ⇄ 一時停止: アイコンが回りながら入れ替わる ----
  function iconSwap(svg) {
    if (still() || !svg) return;
    svg.animate([{ rotate: "-90deg", scale: ".4", opacity: 0 }, { rotate: "0deg", scale: "1", opacity: 1 }], ICON);
  }

  // ---- 弾んで現れる(バッジ・参加者のアイコン) ----
  function pop(el, delay = 0) {
    if (still() || !el) return;
    el.animate([{ scale: "0", opacity: 0, translate: "0 10px" }, { scale: "1", opacity: 1, translate: "0 0" }], { ...POP, delay, fill: "backwards" });
  }

  // ---- 一時的に表示を変える(コピーしました・保存しました)。ms 後に元へ戻す ----
  // after を渡すと、元に戻す代わりに after の表示にする(保存した → 保存済み)
  function flash(btn, nodes, ms = 2000, rgb = MINT, after = null) {
    if (!btn) return;
    if (!btn._orig) btn._orig = [...btn.childNodes];
    clearTimeout(btn._flashT);
    btn.replaceChildren(...nodes);
    btn.classList.add("flashed");
    btn._flashT = setTimeout(() => { btn.replaceChildren(...(after || btn._orig)); btn._orig = null; btn.classList.remove("flashed"); }, ms);
    if (still()) return;
    btn.animate([{ scale: ".92" }, { scale: "1" }], PRESS);
    btn.firstElementChild?.animate([{ scale: "0", rotate: "-45deg" }, { scale: "1", rotate: "0deg" }], POP);
    glow(btn, rgb, 22, 800);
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
    const label = btn.classList.contains("icon") ? [] : [document.createTextNode("コピー済み")];
    flash(btn, [svgIcon(CHECK), ...label]);
  }

  // ---- マイリストに保存: 光の粒がはじける ----
  const starLabel = (text) => { const s = document.createElement("span"); s.className = "star"; s.textContent = "★"; return [s, document.createTextNode(" " + text)]; };
  function burst(btn, after = null) {
    if (!btn) return;
    flash(btn, starLabel("保存しました"), 1800, "255,210,122", after);
    if (still()) return;
    const r = btn.getBoundingClientRect();
    const colors = ["#FFD27A", "#C9BCFF", "#8FE3C8"];
    for (let i = 0; i < 8; i++) {
      const sp = document.createElement("i");
      sp.className = "spark";
      sp.style.left = r.left + 14 + "px"; sp.style.top = r.top + r.height / 2 + "px"; sp.style.background = colors[i % 3];
      document.body.append(sp);
      const a = (i / 8) * Math.PI * 2;
      sp.animate([
        { translate: "0 0", scale: "1.2", opacity: 1 },
        { translate: `${Math.cos(a) * 26}px ${Math.sin(a) * 26}px`, scale: "0", opacity: 0 },
      ], { duration: 700, delay: i * 15, easing: "cubic-bezier(.2,.8,.2,1)", fill: "backwards" }).finished.finally(() => sp.remove());
    }
  }

  // ---- もう済んでいる(保存済みをもう一度押した): 小さく首を振る ----
  function nudge(el) {
    if (still() || !el) return;
    el.animate([{ translate: "0 0" }, { translate: "-5px 0" }, { translate: "4px 0" }, { translate: "-2px 0" }, { translate: "0 0" }], { duration: 360, easing: "ease-out" });
  }

  // ---- 招待が届いた: ベルが揺れて、お知らせがほんのり光る ----
  function ring(box) {
    if (!box) return;
    const bell = svgIcon("M6 16V11a6 6 0 0 1 12 0v5l1.5 2h-15zM10 20a2 2 0 0 0 4 0");
    bell.classList.add("bell");
    box.prepend(bell);
    if (still()) return;
    bell.animate([{ rotate: "0deg" }, { rotate: "-22deg" }, { rotate: "18deg" }, { rotate: "-12deg" }, { rotate: "7deg" }, { rotate: "-3deg" }, { rotate: "0deg" }], { duration: 800, delay: 150, easing: "ease-out" });
    glow(box, GLOW, 28, 900, 100);
  }

  // ---- 読み込み中: 光の粒が順に回る ----
  function dotRing() {
    const r = document.createElement("span");
    r.className = "dotRing"; r.setAttribute("aria-hidden", "true");
    for (let k = 0; k < 8; k++) { const b = document.createElement("b"); b.style.setProperty("--k", k); r.append(b); }
    return r;
  }

  SO.motion = { swap, appear, stagger, iconSwap, pop, flash, copied, burst, nudge, ring, dotRing, pressed, starLabel };

  addEventListener("DOMContentLoaded", () => {
    for (const id of ["homeTabs", "tabs"]) pillTabs(document.getElementById(id));
    document.querySelectorAll(".tabBody").forEach(staggerOnShow);
  });
})();
