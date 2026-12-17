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
        pill.animate([from, to], { duration: 260, easing: EASE });
        pill.animate([
          { boxShadow: `0 0 0 0 rgba(${GLOW},0)` },
          { boxShadow: `0 0 0 4px rgba(${GLOW},.28), 0 0 18px 4px rgba(${GLOW},.35)`, offset: 0.6 },
          { boxShadow: `0 0 0 8px rgba(${GLOW},0), 0 0 26px 8px rgba(${GLOW},0)` },
        ], { duration: 520, easing: "ease-out" });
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

  // ---- ボタン: 押した瞬間ほんのり光る ----
  document.addEventListener("pointerdown", (e) => {
    if (still()) return;
    const b = e.target.closest?.("button");
    if (!b || b.disabled) return;
    b.animate([
      { boxShadow: `0 0 0 0 rgba(${GLOW},0)` },
      { boxShadow: `0 0 0 5px rgba(${GLOW},.32), 0 0 22px 5px rgba(${GLOW},.32)`, offset: 0.3 },
      { boxShadow: `0 0 0 10px rgba(${GLOW},0), 0 0 30px 10px rgba(${GLOW},0)` },
    ], { duration: 420, easing: "ease-out" });
  }, true);

  SO.motion = { swap, appear, stagger };

  addEventListener("DOMContentLoaded", () => {
    for (const id of ["homeTabs", "tabs"]) pillTabs(document.getElementById(id));
    document.querySelectorAll(".tabBody").forEach(staggerOnShow);
  });
})();
