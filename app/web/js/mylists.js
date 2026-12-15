// マイリスト(自分用。このPCに保存し、部屋には送らない)
// 保存するのは動画IDとリスト名だけ。タイトルなどは SO.meta のキャッシュから表示する。
window.SO = window.SO || {};

SO.mylists = (() => {
  const KEY = "mylists";
  const listeners = new Set();
  let data = load();

  function load() {
    try {
      const d = JSON.parse(localStorage.getItem(KEY));
      if (d && Array.isArray(d.lists)) return d;
    } catch { /* 壊れていたら作り直す */ }
    return { lists: [{ id: newId(), name: "お気に入り", items: [] }], selected: null };
  }
  function save() { localStorage.setItem(KEY, JSON.stringify(data)); listeners.forEach((fn) => fn()); }
  function newId() { return Math.random().toString(36).slice(2, 10); }
  const find = (id) => data.lists.find((l) => l.id === id);

  return {
    all: () => data.lists,
    selected() { return find(data.selected) || data.lists[0] || null; },
    select(id) { data.selected = id; save(); },
    create(name) { const l = { id: newId(), name, items: [] }; data.lists.push(l); data.selected = l.id; save(); return l; },
    rename(id, name) { const l = find(id); if (l) { l.name = name; save(); } },
    duplicate(id) {
      const l = find(id); if (!l) return;
      const c = { id: newId(), name: l.name + " のコピー", items: l.items.map((x) => ({ ...x, id: newId() })) };
      data.lists.push(c); data.selected = c.id; save();
    },
    remove(id) {
      data.lists = data.lists.filter((l) => l.id !== id);
      if (data.lists.length === 0) data.lists.push({ id: newId(), name: "お気に入り", items: [] });
      data.selected = data.lists[0].id; save();
    },
    // 同じリストにすでに入っている動画は入れない(入れた数を返す)
    addItems(id, videoIds) {
      const l = find(id); if (!l) return 0;
      const have = new Set(l.items.map((x) => x.videoId));
      let n = 0;
      for (const v of videoIds) {
        if (have.has(v)) continue;
        have.add(v);
        l.items.push({ id: newId(), videoId: v });
        n++;
      }
      if (n) save();
      return n;
    },
    has(id, videoId) { return !!find(id)?.items.some((x) => x.videoId === videoId); },
    removeItem(id, itemId) {
      const l = find(id); if (!l) return null;
      const idx = l.items.findIndex((x) => x.id === itemId);
      if (idx < 0) return null;
      const [it] = l.items.splice(idx, 1); save();
      return { item: it, index: idx };
    },
    restoreItem(id, item, index) { const l = find(id); if (l) { l.items.splice(index, 0, item); save(); } },
    moveItem(id, itemId, delta) {
      const l = find(id); if (!l) return;
      const i = l.items.findIndex((x) => x.id === itemId);
      const j = Math.max(0, Math.min(l.items.length - 1, i + delta));
      if (i < 0 || i === j) return;
      const [it] = l.items.splice(i, 1); l.items.splice(j, 0, it); save();
    },
    onChange(fn) { listeners.add(fn); },
  };
})();
