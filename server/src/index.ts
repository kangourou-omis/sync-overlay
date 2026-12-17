// 同期中継サーバー
//
// 1部屋 = 1 Durable Object。部屋の状態をサーバーが正として持ち、権限を確認してから全員に配る。
// 動画そのものは一切扱わない。
//
// 部屋が持つデータ(プライバシーポリシーに書く内容):
//   - 部屋コード、再生状態(videoId・位置・再生/停止)、再生リストと直近の履歴(videoId・タイトル・追加した人の表示名)
//   - 参加者の表示名(本人が入力したもの)、アプリ固定ID(重複接続の整理とキックのため)
//   - いずれも部屋に誰もいなくなった時点で削除する。ログには残さない。
//
//   - アイコンの色と写真(96px程度の小さな画像。同じ部屋の人にだけ送り、抜けたら消す)
//
// フレンド(1人 = 1 Durable Object の「受け取り箱」。フレンドコードで呼び分ける):
//   - フレンドコード、本人確認用の秘密の値のハッシュ、表示名・アイコンの色と写真、フレンド一覧(コード・表示名・色・写真)、届いた申請・送った申請
//   - 写真はフレンドにだけ渡す(フレンドをやめると相手の箱からも消える)
//   - 届けるのは「フレンド申請」「承認」「部屋への招待」だけ。オンラインかどうか・どの部屋にいるかは記録も表示もしない
//   - 招待は相手がアプリを開いているときだけ届く(保存しない)
//   - 本人がアプリの設定から消せる。最後に使ってから1年たつと自動で消える
//
// エンドポイント: GET /rooms/{code}/ws  (WebSocket)
//                 GET /users/{friendCode}/ws  (WebSocket。本人だけが接続できる)

export interface Env {
  ROOMS: DurableObjectNamespace;
  USERS: DurableObjectNamespace;
}
// つなげてよいページ(ブラウザは Origin を必ず付ける)。他のサイトから同期サーバーを使われて無料枠を食われないように。
// ・自分自身(本番: この Worker が配るアプリの画面)
// ・アプリ内の仮想ドメイン(開発・本番に繋がらないときの予備)
// ・ローカル開発(wrangler dev)
// Origin が無い接続(ブラウザ以外: テスト用スクリプトなど)はそのまま通す。
const APP_ORIGINS = new Set(["https://io.github.syncoverlay.app", "http://127.0.0.1:8787", "http://localhost:8787"]);
function originAllowed(req: Request, url: URL): boolean {
  const o = req.headers.get("Origin");
  return !o || o === url.origin || APP_ORIGINS.has(o);
}

const FRIEND_CODE = /^[A-Z0-9]{8}$/;
const COLOR = /^#[0-9A-Fa-f]{6}$/;
const ICON_MAX = 16 * 1024;
const ICON_DATA = /^data:image\/(jpeg|webp|png);base64,[A-Za-z0-9+/=]+$/;
const MAX_FRIENDS = 200;
const MAX_REQUESTS = 50;
const KEEP_MS = 365 * 24 * 60 * 60 * 1000; // フレンドのデータは最後に使ってから1年で消す

const ROOM_CODE = /^[A-Z0-9]{6}$/;
const VIDEO_ID = /^[A-Za-z0-9_-]{11}$/;
const CLIENT_ID = /^[A-Za-z0-9_-]{8,32}$/;
const MAX_MESSAGE_BYTES = 64 * 1024; // マイリストをまとめて追加する分
const MAX_MEMBERS = 50;
const MAX_QUEUE = 300;
const MAX_HISTORY = 20;
const RATE_PER_SEC = 20; // 時刻合わせの ping(6回)と操作が重なっても届く余裕を持たせる
const NAME_MAX = 24;
const TITLE_MAX = 200;

export default {
  async fetch(req: Request, env: Env): Promise<Response> {
    const url = new URL(req.url);
    if ((url.pathname.startsWith("/users/") || url.pathname.startsWith("/rooms/")) && !originAllowed(req, url))
      return new Response("forbidden origin", { status: 403 });
    const u = url.pathname.match(/^\/users\/([^/]+)\/ws$/);
    if (u) {
      const fc = u[1].toUpperCase();
      if (!FRIEND_CODE.test(fc)) return new Response("bad friend code", { status: 400 });
      if (req.headers.get("Upgrade") !== "websocket") return new Response("expected websocket", { status: 426 });
      return env.USERS.get(env.USERS.idFromName(fc)).fetch(req);
    }
    const m = url.pathname.match(/^\/rooms\/([^/]+)\/ws$/);
    if (!m) {
      if (url.pathname === "/") return new Response("sync-overlay-server", { status: 200 });
      return new Response("not found", { status: 404 });
    }
    const code = m[1].toUpperCase();
    if (!ROOM_CODE.test(code)) return new Response("bad room code", { status: 400 });
    if (req.headers.get("Upgrade") !== "websocket") return new Response("expected websocket", { status: 426 });
    const stub = env.ROOMS.get(env.ROOMS.idFromName(code));
    return stub.fetch(req);
  },
};

// ---- 権限 ----
// mode "open"(みんなで・既定) / "host"(ホスト中心)
type Mode = "open" | "host";
type Action =
  | "control"    // 再生・一時停止・シーク
  | "playNow"    // 今すぐ再生(割り込み)
  | "skip"       // 次の曲へ
  | "add"        // 再生リストに追加
  | "move"       // 並び替え
  | "removeOwn"  // 自分が追加した曲の削除
  | "removeAny"  // 他人が追加した曲の削除
  | "clear";     // 全消去
const GUEST_ALLOWED: Record<Mode, Action[]> = {
  open: ["control", "playNow", "skip", "add", "move", "removeOwn"],
  host: ["add", "removeOwn"],
};

type Role = "host" | "guest";

interface Item {
  id: string;
  videoId: string;
  title: string;
  by: string;      // 追加した人の表示名
  owner: string;   // 追加した人のアプリ固定ID(自分の曲かどうかの判定用。他の人には送らない)
}
type PublicItem = Omit<Item, "owner"> & { mine?: boolean };

interface PlaybackState {
  videoId: string | null;
  title: string;
  addedBy: string;
  playing: boolean;
  pos: number;  // 秒。at の時点での再生位置
  at: number;   // サーバー時刻(ms)
  seq: number;
  by: string | null; // 最後に操作した人の接続ID
  idle: boolean;      // 何も再生していない(まだ一度も再生していない・最後まで再生して止まった)。一時停止中は false
}

interface Attachment {
  id: string;
  name: string;
  color?: string;
  role: Role;
  clientId: string;
  joinedAt: number;
  gone?: boolean;
  winStart: number;
  winCount: number;
}

interface RoomMeta {
  hostToken: string;
  hostId: string | null;
  mode: Mode;
  locked: boolean;
  banned: string[]; // キックされたアプリ固定ID
}

interface Lists {
  queue: Item[];
  history: Item[];
  cleared: Item[] | null; // 直前の全消去を元に戻す用
}

const randomId = (bytes = 9) => {
  const a = new Uint8Array(bytes);
  crypto.getRandomValues(a);
  return btoa(String.fromCharCode(...a)).replace(/[+/=]/g, (c) => ({ "+": "-", "/": "_", "=": "" })[c]!);
};
const cleanTitle = (t: unknown) => (typeof t === "string" ? t.slice(0, TITLE_MAX) : "");

export class Room implements DurableObject {
  constructor(private ctx: DurableObjectState, private env: Env) {
    // 生存確認("ka")は DO を起こさずに応答する(無料枠の消費を抑える)
    ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair("ka", "ka"));
  }

  async fetch(_req: Request): Promise<Response> {
    if (this.live().length >= MAX_MEMBERS) return new Response("room full", { status: 503 });
    const pair = new WebSocketPair();
    const [client, server] = Object.values(pair);
    this.ctx.acceptWebSocket(server);
    const att: Attachment = { id: randomId(6), name: "", role: "guest", clientId: "", joinedAt: Date.now(), winStart: 0, winCount: 0 };
    server.serializeAttachment(att);
    return new Response(null, { status: 101, webSocket: client });
  }

  // ---- ストレージ(部屋が空になったら全削除) ----
  private async getState(): Promise<PlaybackState> {
    return (await this.ctx.storage.get<PlaybackState>("state")) ??
      { videoId: null, title: "", addedBy: "", playing: false, pos: 0, at: Date.now(), seq: 0, by: null, idle: true };
  }
  private async getMeta(): Promise<RoomMeta | undefined> {
    return this.ctx.storage.get<RoomMeta>("meta");
  }
  private async getLists(): Promise<Lists> {
    return (await this.ctx.storage.get<Lists>("lists")) ?? { queue: [], history: [], cleared: null };
  }

  private live() {
    return this.ctx.getWebSockets().filter((w) => !(w.deserializeAttachment() as Attachment).gone);
  }
  private members() {
    return this.live().map((ws) => {
      const a = ws.deserializeAttachment() as Attachment;
      return { id: a.id, name: a.name, role: a.role, color: a.color };
    }).filter((m) => m.name !== "");
  }
  private findById(id: string) {
    return this.live().find((w) => (w.deserializeAttachment() as Attachment).id === id);
  }
  private send(ws: WebSocket, msg: unknown) {
    try { ws.send(JSON.stringify(msg)); } catch { /* 切断済み */ }
  }
  private broadcast(msg: unknown) {
    const s = JSON.stringify(msg);
    for (const ws of this.live()) { try { ws.send(s); } catch { /* 切断済み */ } }
  }
  private roomInfo(meta: RoomMeta) {
    return { t: "room", mode: meta.mode, locked: meta.locked };
  }
  // 再生リストは「自分の曲か」を人ごとに付けて送る(アプリ固定IDは他人に渡さない)
  private sendLists(lists: Lists, only?: WebSocket) {
    const pub = (items: Item[], clientId: string): PublicItem[] =>
      items.map(({ owner, ...rest }) => ({ ...rest, mine: !!clientId && owner === clientId }));
    for (const ws of only ? [only] : this.live()) {
      const a = ws.deserializeAttachment() as Attachment;
      if (!a.name) continue;
      this.send(ws, { t: "lists", queue: pub(lists.queue, a.clientId), history: pub(lists.history, a.clientId), canUndoClear: !!lists.cleared });
    }
  }

  private can(att: Attachment, meta: RoomMeta, action: Action) {
    return att.role === "host" || GUEST_ALLOWED[meta.mode].includes(action);
  }

  // 再生する動画を切り替える。履歴には「再生を始めた時点」で入れる(今流れている動画が先頭)。item が無ければ止める
  private startItem(st: PlaybackState, lists: Lists, item: Item | null, byConn: string, pos = 0) {
    if (item) {
      lists.history.unshift({ id: randomId(6), videoId: item.videoId, title: item.title, by: item.by, owner: "" });
      lists.history = lists.history.slice(0, MAX_HISTORY);
    }
    if (item) {
      st.videoId = item.videoId; st.title = item.title; st.addedBy = item.by; st.playing = true; st.pos = pos; st.idle = false;
    } else {
      // 再生リストが空 → 止める(最後の動画は、いま映っている位置で停止状態のまま残す。先頭へ戻さない)
      if (st.playing) st.pos += Math.max(0, Date.now() - st.at) / 1000;
      st.playing = false; st.idle = true;
    }
    st.at = Date.now(); st.seq++; st.by = byConn;
  }

  async webSocketMessage(ws: WebSocket, raw: string | ArrayBuffer) {
    if (typeof raw !== "string" || raw.length > MAX_MESSAGE_BYTES) return ws.close(1009, "message too large");

    const att = ws.deserializeAttachment() as Attachment;
    if (att.gone) return;
    const now = Date.now();
    if (now - att.winStart > 1000) { att.winStart = now; att.winCount = 0; }
    if (++att.winCount > RATE_PER_SEC) return ws.close(1008, "rate limit");
    ws.serializeAttachment(att);

    let msg: any;
    try { msg = JSON.parse(raw); } catch { return; }
    if (typeof msg !== "object" || msg === null) return;

    if (msg.t === "ping") return this.send(ws, { t: "pong", c: msg.c, s: Date.now() });
    if (msg.t === "hello") return this.onHello(ws, att, msg);
    if (!att.name) return; // hello 前の操作は無視

    const meta = await this.getMeta();
    if (!meta) return;
    const deny = () => this.send(ws, { t: "error", code: "forbidden", op: msg.t });

    switch (msg.t) {
      // ---- 再生操作 ----
      case "play":
      case "pause":
      case "seek": {
        if (!this.can(att, meta, "control")) return deny();
        const pos = Number(msg.pos);
        if (!Number.isFinite(pos) || pos < 0 || pos > 86400) return;
        const st = await this.getState();
        if (!st.videoId) return;
        if (msg.t === "play") { st.playing = true; st.idle = false; }
        if (msg.t === "pause") st.playing = false;
        st.pos = pos; st.at = Date.now(); st.seq++; st.by = att.id;
        await this.ctx.storage.put("state", st);
        return this.broadcast({ t: "state", state: st });
      }

      // 今すぐ再生(単発。再生リストの順番は変えない)
      case "playNow": {
        if (!this.can(att, meta, "playNow")) return deny();
        if (typeof msg.videoId !== "string" || !VIDEO_ID.test(msg.videoId)) return this.send(ws, { t: "error", code: "bad_video" });
        const pos = Math.max(0, Math.min(86400, Number(msg.pos) || 0));
        const st = await this.getState();
        const lists = await this.getLists();
        this.startItem(st, lists, { id: randomId(6), videoId: msg.videoId, title: cleanTitle(msg.title), by: att.name, owner: att.clientId }, att.id, pos);
        await this.ctx.storage.put({ state: st, lists });
        this.broadcast({ t: "state", state: st });
        return this.sendLists(lists);
      }

      // 次の曲へ(skip は操作、ended は動画が最後まで行ったときの自動送り)
      case "skip":
      case "ended": {
        const st = await this.getState();
        if (msg.t === "skip" && !this.can(att, meta, "skip")) return deny();
        // ended は同じ動画について1回だけ(最初に届いたもの)処理する
        if (msg.t === "ended" && (msg.seq !== st.seq || !st.playing)) return;
        const lists = await this.getLists();
        const next = lists.queue.shift() ?? null;
        if (!next && msg.t === "ended") {
          // 最後まで再生した → その位置で止める
          st.playing = false; st.idle = true; st.pos = Math.max(0, Number(msg.pos) || st.pos); st.at = Date.now(); st.seq++; st.by = att.id;
        } else {
          this.startItem(st, lists, next, att.id);
        }
        await this.ctx.storage.put({ state: st, lists });
        this.broadcast({ t: "state", state: st });
        return this.sendLists(lists);
      }

      // ---- 再生リスト ----
      case "add": {
        if (!this.can(att, meta, "add")) return deny();
        const src: unknown[] = Array.isArray(msg.items) ? msg.items : [];
        const items: Item[] = src
          .filter((x: any) => x && typeof x.videoId === "string" && VIDEO_ID.test(x.videoId))
          .map((x: any) => ({ id: randomId(6), videoId: x.videoId, title: cleanTitle(x.title), by: att.name, owner: att.clientId }));
        if (items.length === 0) return this.send(ws, { t: "error", code: "bad_video" });
        const lists = await this.getLists();
        if (lists.queue.length + items.length > MAX_QUEUE) return this.send(ws, { t: "error", code: "queue_full" });
        if (msg.where === "next") lists.queue.unshift(...items);
        else lists.queue.push(...items);
        // 何も再生していないとき(部屋を作った直後・最後まで再生して止まっているとき)は、そのまま再生を始める。
        // 一時停止中は勝手に始めない
        const st = await this.getState();
        if (st.idle) {
          this.startItem(st, lists, lists.queue.shift()!, att.id);
          await this.ctx.storage.put("state", st);
          this.broadcast({ t: "state", state: st });
        }
        await this.ctx.storage.put("lists", lists);
        return this.sendLists(lists);
      }

      // 並び替え: to は移動先の位置(0 = 次に再生)
      case "move": {
        if (!this.can(att, meta, "move")) return deny();
        const lists = await this.getLists();
        const from = lists.queue.findIndex((x) => x.id === msg.itemId);
        if (from < 0) return;
        const to = Math.max(0, Math.min(lists.queue.length - 1, Number(msg.to) | 0));
        const [it] = lists.queue.splice(from, 1);
        lists.queue.splice(to, 0, it);
        await this.ctx.storage.put("lists", lists);
        return this.sendLists(lists);
      }

      case "remove": {
        const lists = await this.getLists();
        const idx = lists.queue.findIndex((x) => x.id === msg.itemId);
        if (idx < 0) return;
        const own = lists.queue[idx].owner === att.clientId && !!att.clientId;
        if (!this.can(att, meta, own ? "removeOwn" : "removeAny")) return deny();
        const [it] = lists.queue.splice(idx, 1);
        await this.ctx.storage.put("lists", lists);
        this.sendLists(lists);
        // 消した本人にだけ「元に戻す」用の情報を返す
        return this.send(ws, { t: "removed", item: { videoId: it.videoId, title: it.title }, index: idx });
      }

      // 削除の取り消し(元の位置に戻す)
      case "restore": {
        if (!this.can(att, meta, "add")) return deny();
        if (typeof msg.videoId !== "string" || !VIDEO_ID.test(msg.videoId)) return;
        const lists = await this.getLists();
        if (lists.queue.length >= MAX_QUEUE) return;
        const idx = Math.max(0, Math.min(lists.queue.length, Number(msg.index) | 0));
        lists.queue.splice(idx, 0, { id: randomId(6), videoId: msg.videoId, title: cleanTitle(msg.title), by: att.name, owner: att.clientId });
        await this.ctx.storage.put("lists", lists);
        return this.sendLists(lists);
      }

      case "clear": {
        if (!this.can(att, meta, "clear")) return deny();
        const lists = await this.getLists();
        if (lists.queue.length === 0) return;
        lists.cleared = lists.queue;
        lists.queue = [];
        await this.ctx.storage.put("lists", lists);
        return this.sendLists(lists);
      }

      case "undoClear": {
        if (!this.can(att, meta, "clear")) return deny();
        const lists = await this.getLists();
        if (!lists.cleared) return;
        lists.queue = [...lists.cleared, ...lists.queue].slice(0, MAX_QUEUE);
        lists.cleared = null;
        await this.ctx.storage.put("lists", lists);
        return this.sendLists(lists);
      }

      // ---- ホスト専用 ----
      case "setMode": {
        if (att.role !== "host") return deny();
        if (msg.mode !== "open" && msg.mode !== "host") return;
        meta.mode = msg.mode;
        await this.ctx.storage.put("meta", meta);
        return this.broadcast(this.roomInfo(meta));
      }
      case "lock": {
        if (att.role !== "host") return deny();
        meta.locked = msg.locked === true;
        await this.ctx.storage.put("meta", meta);
        return this.broadcast(this.roomInfo(meta));
      }
      case "transfer": {
        if (att.role !== "host") return deny();
        const target = typeof msg.targetId === "string" ? this.findById(msg.targetId) : undefined;
        if (!target || target === ws) return;
        const ta = target.deserializeAttachment() as Attachment;
        att.role = "guest"; ws.serializeAttachment(att);
        ta.role = "host"; target.serializeAttachment(ta);
        meta.hostId = ta.id; meta.hostToken = randomId(18);
        await this.ctx.storage.put("meta", meta);
        this.send(ws, { t: "role", role: "guest" });
        this.send(target, { t: "role", role: "host", hostToken: meta.hostToken });
        return this.broadcast({ t: "members", members: this.members() });
      }
      case "kick": {
        if (att.role !== "host") return deny();
        const target = typeof msg.targetId === "string" ? this.findById(msg.targetId) : undefined;
        if (!target || target === ws) return;
        const ta = target.deserializeAttachment() as Attachment;
        if (ta.clientId && !meta.banned.includes(ta.clientId)) meta.banned.push(ta.clientId);
        await this.ctx.storage.put("meta", meta);
        ta.gone = true; target.serializeAttachment(ta);
        await this.dropIcon(ta.id);
        try { target.close(4001, "kicked"); } catch { /* 切断済み */ }
        return this.broadcast({ t: "members", members: this.members() });
      }
    }
  }

  private async onHello(ws: WebSocket, att: Attachment, msg: any) {
    const name = String(msg.name ?? "").trim().slice(0, NAME_MAX) || "名無し";
    const clientId = typeof msg.clientId === "string" && CLIENT_ID.test(msg.clientId) ? msg.clientId : "";
    let meta = await this.getMeta();
    const tokenOk = !!meta && typeof msg.hostToken === "string" && msg.hostToken === meta.hostToken;
    const reject = (code: number, reason: string) => { att.gone = true; ws.serializeAttachment(att); ws.close(code, reason); };

    // 部屋を新しく作れるのは「部屋をつくる」(create: true)だけ。「入る」は誰かがいる部屋にだけ入れる
    // (打ち間違えたコードで空の部屋に入ってしまうのを防ぐ。部屋は最後の1人が抜けると消える)
    if (!meta && msg.create !== true) return reject(4004, "not_found");
    if (meta) {
      // キックされたアプリは、この部屋には入れない
      if (clientId && meta.banned.includes(clientId)) return reject(4001, "kicked");
      // ロック中は新しい人は入れない(再接続とホストは入れる)
      const rejoining = !!clientId && this.live().some((w) => w !== ws && (w.deserializeAttachment() as Attachment).clientId === clientId);
      if (meta.locked && !tokenOk && !rejoining) return reject(4003, "locked");
    }

    let inheritHost = false;
    if (clientId) {
      // 同じアプリからの古い接続(再接続の取り残し)を閉じる。ホストだったなら新しい接続が引き継ぐ
      for (const other of this.live()) {
        if (other === ws) continue;
        const oa = other.deserializeAttachment() as Attachment;
        if (oa.clientId !== clientId) continue;
        if (meta && meta.hostId === oa.id) inheritHost = true;
        await this.dropIcon(oa.id);
        oa.gone = true;
        other.serializeAttachment(oa);
        try { other.close(4000, "replaced"); } catch { /* 切断済み */ }
      }
    }
    att.clientId = clientId;

    let hostToken: string | undefined;
    if (!meta) {
      meta = { hostToken: randomId(18), hostId: att.id, mode: "open", locked: false, banned: [] };
      hostToken = meta.hostToken;
      att.role = "host";
    } else if (inheritHost || tokenOk) {
      this.demoteCurrentHost(meta);
      meta.hostId = att.id;
      att.role = "host";
      hostToken = meta.hostToken;
    } else if (!meta.hostId || !this.findById(meta.hostId)) {
      meta.hostToken = randomId(18);
      meta.hostId = att.id;
      att.role = "host";
      hostToken = meta.hostToken;
    }
    await this.ctx.storage.put("meta", meta);
    att.name = name;
    if (typeof msg.color === "string" && COLOR.test(msg.color)) att.color = msg.color;
    ws.serializeAttachment(att);
    // アイコン写真: 新しく来た人には今いる人の分をまとめて、今いる人には新しい人の分だけ送る
    const icon = typeof msg.icon === "string" && msg.icon.length <= ICON_MAX && ICON_DATA.test(msg.icon) ? msg.icon : null;
    if (icon) await this.ctx.storage.put("icon:" + att.id, icon);
    this.send(ws, { t: "welcome", you: { id: att.id, role: att.role }, hostToken, state: await this.getState(), now: Date.now() });
    this.send(ws, this.roomInfo(meta));
    this.sendLists(await this.getLists(), ws);
    this.broadcast({ t: "members", members: this.members() });
    const icons = Object.fromEntries([...(await this.ctx.storage.list<string>({ prefix: "icon:" }))].map(([k, v]) => [k.slice(5), v]));
    if (Object.keys(icons).length) this.send(ws, { t: "icons", icons });
    if (icon) for (const w of this.live()) if (w !== ws) this.send(w, { t: "icons", icons: { [att.id]: icon } });
  }

  private async dropIcon(id: string) { await this.ctx.storage.delete("icon:" + id); }

  private demoteCurrentHost(meta: RoomMeta) {
    if (!meta.hostId) return;
    const cur = this.findById(meta.hostId);
    if (!cur) return;
    const a = cur.deserializeAttachment() as Attachment;
    a.role = "guest";
    cur.serializeAttachment(a);
    this.send(cur, { t: "role", role: "guest" });
  }

  async webSocketClose(ws: WebSocket, code: number) {
    // 閉じる合図に応える(応えないと、相手側では異常終了 1006 になる)
    try { ws.close(code === 1005 || code === 1006 ? 1000 : code, "bye"); } catch { /* 閉じ済み */ }
    await this.onLeave(ws);
  }
  async webSocketError(ws: WebSocket) { await this.onLeave(ws); }

  private async onLeave(ws: WebSocket) {
    const left = ws.deserializeAttachment() as Attachment;
    if (left.gone) return; // 置き換え・キック・拒否済みの接続。後処理は済んでいる
    left.gone = true;
    try { ws.serializeAttachment(left); } catch { /* 閉じた接続 */ }
    const rest = this.live();
    await this.dropIcon(left.id);
    if (rest.length === 0) {
      // 誰もいなくなったら部屋の情報をすべて消す(キックの記録も含む)
      await this.ctx.storage.deleteAll();
      return;
    }
    const meta = await this.getMeta();
    if (meta && meta.hostId === left.id) {
      // ホストが抜けたら、一番古くからいる人にホストを渡す
      const next = rest
        .map((w) => ({ w, a: w.deserializeAttachment() as Attachment }))
        .filter((x) => x.a.name !== "")
        .sort((x, y) => x.a.joinedAt - y.a.joinedAt)[0];
      if (next) {
        meta.hostId = next.a.id;
        meta.hostToken = randomId(18);
        next.a.role = "host";
        next.w.serializeAttachment(next.a);
        this.send(next.w, { t: "role", role: "host", hostToken: meta.hostToken });
      } else {
        meta.hostId = null;
      }
      await this.ctx.storage.put("meta", meta);
    }
    this.broadcast({ t: "members", members: this.members() });
  }
}

// ================= フレンド(1人 = 1 つの受け取り箱) =================
// 本人のアプリだけが WebSocket でつながる(最初に接続したアプリの秘密の値で登録し、以後はそれで確かめる)。
// 他の人の箱とのやりとりは、サーバーの中で箱どうしが直接行う(外からは呼べない)。

interface Friend { code: string; name: string }
interface UserData {
  owner: string;            // 秘密の値の SHA-256(本人確認)
  name: string;
  friends: Friend[];
  incoming: Friend[];       // 届いた申請
  sent: string[];           // 送った申請(相手の承認を受け付けるため)
}
interface UserAtt { authed: boolean; winStart: number; winCount: number }
interface FProfile { name: string; color: string; photo: string | null }

const sha256 = async (s: string) =>
  Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(s))), (b) => b.toString(16).padStart(2, "0")).join("");

export class User implements DurableObject {
  private code = "";
  constructor(private ctx: DurableObjectState, private env: Env) {
    ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair("ka", "ka"));
  }

  async fetch(req: Request): Promise<Response> {
    const url = new URL(req.url);
    // 箱どうしのやりとり(Worker からは転送しないので外からは届かない)
    if (req.method === "POST" && url.pathname === "/internal") return this.onInternal(await req.json());
    const m = url.pathname.match(/^\/users\/([^/]+)\/ws$/);
    if (m) await this.ctx.storage.put("code", m[1].toUpperCase());
    if (this.ctx.getWebSockets().length >= 5) return new Response("too many", { status: 503 });
    const pair = new WebSocketPair();
    const [client, server] = Object.values(pair);
    this.ctx.acceptWebSocket(server);
    server.serializeAttachment({ authed: false, winStart: 0, winCount: 0 } satisfies UserAtt);
    return new Response(null, { status: 101, webSocket: client });
  }

  private async myCode() { return this.code || (this.code = (await this.ctx.storage.get<string>("code")) ?? ""); }
  private async data(): Promise<UserData | undefined> { return this.ctx.storage.get<UserData>("data"); }
  private async save(d: UserData) { await this.ctx.storage.put("data", d); }
  private push(msg: unknown) {
    const s = JSON.stringify(msg);
    for (const w of this.ctx.getWebSockets()) if ((w.deserializeAttachment() as UserAtt).authed) { try { w.send(s); } catch { /* 切断済み */ } }
  }
  private snapshot(d: UserData) { return { t: "friends", friends: d.friends, incoming: d.incoming, sent: d.sent }; }
  private async tell(to: string, body: unknown) {
    try { await this.env.USERS.get(this.env.USERS.idFromName(to)).fetch("https://internal/internal", { method: "POST", body: JSON.stringify(body) }); } catch { /* 届かなくてもよい */ }
  }

  async webSocketMessage(ws: WebSocket, raw: string | ArrayBuffer) {
    if (typeof raw !== "string" || raw.length > ICON_MAX + 2048) return ws.close(1009, "message too large");
    const att = ws.deserializeAttachment() as UserAtt;
    const now = Date.now();
    if (now - att.winStart > 10000) { att.winStart = now; att.winCount = 0; }
    if (++att.winCount > 30) return; // 10秒に30件まで
    ws.serializeAttachment(att);
    let msg: any;
    try { msg = JSON.parse(raw); } catch { return; }
    const me = await this.myCode();

    if (msg.t === "hello") {
      if (typeof msg.secret !== "string" || msg.secret.length < 16 || msg.secret.length > 128) return ws.close(4005, "bad secret");
      const h = await sha256(msg.secret);
      let d = await this.data();
      if (!d) d = { owner: h, name: "", friends: [], incoming: [], sent: [] };
      else if (d.owner !== h) return ws.close(4005, "taken"); // このコードは別のアプリのもの
      d.name = String(msg.name ?? "").trim().slice(0, NAME_MAX) || "名無し";
      await this.save(d);
      // 自分の色と写真。変わっていればフレンド全員の箱へ知らせる
      const prof: FProfile = {
        name: d.name,
        color: typeof msg.color === "string" && COLOR.test(msg.color) ? msg.color : "",
        photo: typeof msg.photo === "string" && msg.photo.length <= ICON_MAX && ICON_DATA.test(msg.photo) ? msg.photo : null,
      };
      const old = await this.ctx.storage.get<FProfile>("profile");
      await this.ctx.storage.put("profile", prof);
      att.authed = true; ws.serializeAttachment(att);
      // 最後に使ってから1年たったら、この箱(フレンドのデータ)を自動で消す。使うたびに延ばす
      await this.ctx.storage.setAlarm(Date.now() + KEEP_MS);
      ws.send(JSON.stringify(this.snapshot(d)));
      // フレンドの色と写真は1人ずつ送る(まとめると大きくなるため)
      for (const f of d.friends) {
        const fp = await this.ctx.storage.get<FProfile>("fp:" + f.code);
        if (fp) ws.send(JSON.stringify({ t: "fprofile", code: f.code, ...fp }));
      }
      if (!old || old.name !== prof.name || old.color !== prof.color || old.photo !== prof.photo) {
        for (const f of d.friends) await this.tell(f.code, { op: "profile", from: me, ...prof });
      }
      return;
    }
    if (!att.authed) return;
    if (msg.t === "deleteMe") { // 本人の操作: フレンド機能のデータを全部消す
      await this.wipe();
      for (const w of this.ctx.getWebSockets()) { try { w.close(4006, "deleted"); } catch { /* 切断済み */ } }
      return;
    }
    const d = (await this.data())!;
    const to = typeof msg.code === "string" ? msg.code.toUpperCase() : "";
    if (!FRIEND_CODE.test(to) || to === me) return ws.send(JSON.stringify({ t: "ferror", code: "bad_code" }));
    const isFriend = d.friends.some((f) => f.code === to);

    switch (msg.t) {
      case "request": // フレンド申請
        if (isFriend) return;
        if (d.friends.length >= MAX_FRIENDS) return ws.send(JSON.stringify({ t: "ferror", code: "too_many" }));
        // 相手からも申請が来ていれば、その場で成立させる
        if (d.incoming.some((f) => f.code === to)) return this.accept(d, to);
        if (!d.sent.includes(to)) d.sent.push(to);
        await this.save(d);
        await this.tell(to, { op: "request", from: me, name: d.name });
        return this.push(this.snapshot(d));
      case "accept":
        if (d.incoming.some((f) => f.code === to)) return this.accept(d, to);
        return;
      case "decline":
        d.incoming = d.incoming.filter((f) => f.code !== to);
        await this.save(d);
        return this.push(this.snapshot(d));
      case "cancel": // 送った申請を取り消す
        d.sent = d.sent.filter((c) => c !== to);
        await this.save(d);
        await this.tell(to, { op: "cancel", from: me });
        return this.push(this.snapshot(d));
      case "remove": // フレンドから削除(相手の一覧からも消える)
        d.friends = d.friends.filter((f) => f.code !== to);
        await this.save(d);
        await this.ctx.storage.delete("fp:" + to);
        await this.tell(to, { op: "removed", from: me });
        return this.push(this.snapshot(d));
      case "invite": { // 部屋への招待(フレンドにだけ。相手がアプリを開いていれば届く)
        if (!isFriend || typeof msg.room !== "string" || !ROOM_CODE.test(msg.room)) return;
        await this.tell(to, { op: "invite", from: me, name: d.name, room: msg.room });
        return;
      }
    }
  }

  private async accept(d: UserData, code: string) {
    const req = d.incoming.find((f) => f.code === code)!;
    d.incoming = d.incoming.filter((f) => f.code !== code);
    d.sent = d.sent.filter((c) => c !== code);
    if (!d.friends.some((f) => f.code === code)) d.friends.push({ code, name: req.name });
    await this.save(d);
    await this.tell(code, { op: "accepted", from: await this.myCode(), name: d.name });
    await this.sendProfileTo(code);
    this.push(this.snapshot(d));
  }

  // フレンドになった相手に、自分の色と写真を渡す
  private async sendProfileTo(code: string) {
    const prof = await this.ctx.storage.get<FProfile>("profile");
    if (prof) await this.tell(code, { op: "profile", from: await this.myCode(), ...prof });
  }

  // 他の人の箱からの知らせ
  private async onInternal(b: any): Promise<Response> {
    const ok = new Response("ok");
    const d = await this.data();
    if (!d || typeof b?.from !== "string" || !FRIEND_CODE.test(b.from)) return ok;
    const name = String(b.name ?? "").trim().slice(0, NAME_MAX) || "名無し";
    const friend = d.friends.find((f) => f.code === b.from);
    switch (b.op) {
      case "request":
        if (friend) return ok;
        if (d.sent.includes(b.from)) { // お互いに申請していた → 成立
          d.incoming.push({ code: b.from, name });
          await this.accept(d, b.from);
          return ok;
        }
        if (d.incoming.length >= MAX_REQUESTS || d.incoming.some((f) => f.code === b.from)) return ok;
        d.incoming.push({ code: b.from, name });
        break;
      case "cancel":
        d.incoming = d.incoming.filter((f) => f.code !== b.from);
        break;
      case "accepted": // こちらが申請していた相手が承認した(申請していないのに来たものは無視)
        if (!d.sent.includes(b.from)) return ok;
        d.sent = d.sent.filter((c) => c !== b.from);
        if (!friend && d.friends.length < MAX_FRIENDS) d.friends.push({ code: b.from, name });
        await this.save(d);
        await this.sendProfileTo(b.from);
        this.push(this.snapshot(d));
        return ok;
      case "removed":
        d.friends = d.friends.filter((f) => f.code !== b.from);
        await this.ctx.storage.delete("fp:" + b.from);
        break;
      case "profile": { // フレンドの名前・色・写真が変わった(フレンドからのものだけ受け取る)
        if (!friend) return ok;
        const fp: FProfile = {
          name,
          color: typeof b.color === "string" && COLOR.test(b.color) ? b.color : "",
          photo: typeof b.photo === "string" && b.photo.length <= ICON_MAX && ICON_DATA.test(b.photo) ? b.photo : null,
        };
        friend.name = name;
        await this.save(d);
        await this.ctx.storage.put("fp:" + b.from, fp);
        this.push({ t: "fprofile", code: b.from, ...fp });
        this.push(this.snapshot(d));
        return ok;
      }
      case "invite": // フレンドからの招待だけ届ける(保存しない)
        if (!friend) return ok;
        friend.name = name;
        await this.save(d);
        this.push({ t: "invite", from: b.from, name, room: b.room });
        return ok;
      default:
        return ok;
    }
    if (friend && b.op !== "removed") friend.name = name;
    await this.save(d);
    this.push(this.snapshot(d));
    return ok;
  }

  /** この箱を消す。フレンドの一覧からも自分を外し、送った申請は取り消す */
  private async wipe() {
    const d = await this.data();
    const me = await this.myCode();
    if (d && me) {
      for (const f of d.friends) await this.tell(f.code, { op: "removed", from: me });
      for (const c of d.sent) await this.tell(c, { op: "cancel", from: me });
    }
    await this.ctx.storage.deleteAlarm();
    await this.ctx.storage.deleteAll();
    this.code = "";
  }

  // 1年使われなかった
  async alarm() {
    if (this.ctx.getWebSockets().length > 0) { await this.ctx.storage.setAlarm(Date.now() + KEEP_MS); return; }
    await this.wipe();
  }

  async webSocketClose() { /* 何もしない(オンラインかどうかは記録しない) */ }
  async webSocketError() { /* 同上 */ }
}
