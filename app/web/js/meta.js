// 動画のタイトル・長さの取得とキャッシュ
//
// - タイトルは YouTube の oEmbed(公開されている簡易取得口。APIキー不要)で取る。
// - 長さは oEmbed では取れないため、プレイヤーで再生したときに覚える。
// - YouTube の規約上、保存したデータは30日以内に取り直す(または消す)必要があるので、
//   取得日時を持っておき、30日を過ぎたものは表示時に取り直す。動画そのものは保存しない。
window.SO = window.SO || {};

SO.meta = (() => {
  const KEY = "meta:";
  const MAX_AGE = 30 * 24 * 3600 * 1000;
  const pending = new Map();
  const listeners = new Set();

  const read = (id) => { try { return JSON.parse(localStorage.getItem(KEY + id)) || null; } catch { return null; } };
  const write = (id, v) => localStorage.setItem(KEY + id, JSON.stringify(v));
  const notify = (id) => listeners.forEach((fn) => fn(id));

  // 古いキャッシュの掃除(起動時に1回)
  for (let i = localStorage.length - 1; i >= 0; i--) {
    const k = localStorage.key(i);
    if (!k?.startsWith(KEY)) continue;
    const v = read(k.slice(KEY.length));
    if (!v || Date.now() - (v.at || 0) > MAX_AGE) localStorage.removeItem(k);
  }

  async function fetchTitle(id) {
    if (pending.has(id)) return pending.get(id);
    const p = (async () => {
      try {
        const ctl = new AbortController();
        const t = setTimeout(() => ctl.abort(), 5000);
        const r = await fetch(`https://www.youtube.com/oembed?format=json&url=${encodeURIComponent("https://www.youtube.com/watch?v=" + id)}`, { signal: ctl.signal });
        clearTimeout(t);
        if (!r.ok) return null; // 非公開・削除済み・埋め込み不可などでは取れない
        const j = await r.json();
        const cur = read(id) || {};
        write(id, { ...cur, title: j.title || "", author: j.author_name || "", at: Date.now() });
        notify(id);
        return j.title || "";
      } catch { return null; } finally { pending.delete(id); }
    })();
    pending.set(id, p);
    return p;
  }

  return {
    thumb: (id) => `https://i.ytimg.com/vi/${id}/mqdefault.jpg`,
    // すぐ返せる情報を返し、足りない・古い場合は裏で取りに行く(取れたら onChange で知らせる)
    get(id, fallbackTitle = "") {
      const v = read(id);
      if (!v || !v.title || Date.now() - (v.at || 0) > MAX_AGE) fetchTitle(id);
      return { title: v?.title || fallbackTitle || "(タイトル取得中)", dur: v?.dur || 0 };
    },
    async title(id) {
      const v = read(id);
      if (v?.title && Date.now() - (v.at || 0) <= MAX_AGE) return v.title;
      return (await fetchTitle(id)) ?? "";
    },
    setDuration(id, dur) {
      if (!dur || dur <= 0) return;
      const cur = read(id) || { at: Date.now() };
      if (Math.abs((cur.dur || 0) - dur) < 1) return;
      write(id, { ...cur, dur });
      notify(id);
    },
    onChange(fn) { listeners.add(fn); },
  };
})();
