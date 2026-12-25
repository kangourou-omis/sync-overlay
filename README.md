# Sync Overlay

VRChat などで雑談しながら、友だちと **YouTube の動画を同じタイミングで** 見るための Windows 用ツールです。
動画は各自の PC で YouTube 公式の埋め込みプレイヤーで再生し、SteamVR のオーバーレイとして目の前に表示します。

*English follows the Japanese section. → [English](#english) ／ [Code signing policy](#code-signing-policy)*

> 非公式ツールです。YouTube・Google・VRChat・Valve とは関係がなく、これらの会社が提供・承認しているものではありません。

---

## できること

- **同期再生**：部屋をつくって部屋コードを伝えるだけ。再生・一時停止・シーク・次の動画が全員にそろいます（ずれは通常 0.1 秒以内）
- **VR で表示**：SteamVR のオーバーレイとして表示。左手首を顔の方へ向けると出る帯から開閉、グリップでつかんで移動、両手で大きさを変更
- **VR 内で完結**：アプリ内キーボード（かな／ABC）、YouTube の検索結果から部屋へ追加
- **再生リスト**：部屋で共有する「次に流れる」、自分用のマイリスト、見た動画の履歴
- **フレンド**：フレンドコードで登録し、部屋から直接招待
- **2 つの部屋モード**：「みんなで」（全員が操作できる）／「ホスト中心」

## YouTube の扱い

- 動画は YouTube 公式の埋め込みプレイヤーで **そのまま** 再生します。広告もそのまま表示され、ブロック・スキップはしません
- プレイヤーの上には何も重ねません。画面を閉じている間は一時停止します
- VR 表示のための画面の取り込みは PC の中だけで行い、保存も送信もしません
- 同期のためにサーバーへ送るのは、部屋コード・動画 ID・再生位置などだけです（動画や音声は送りません）

## 必要なもの

- Windows 10 / 11（64bit）
- VR で使う場合：SteamVR（Quest + Virtual Desktop / Steam Link なども可）
- Microsoft Edge WebView2 ランタイム（Windows 11 には最初から入っています）

.NET は配布版に同梱しているので、別に入れる必要はありません。

## はじめかた

1. [Releases](../../releases) または [BOOTH](https://mempop.booth.pm/items/9502675)（無料）から `SyncOverlay-<バージョン>-win-x64.zip` をダウンロードして、好きな場所に展開します
2. `SyncOverlay.exe` を起動します
   - 「Windows によって PC が保護されました」と出た場合は「詳細情報」→「実行」を押してください（コード署名の準備中のため出ます）
3. 初回は名前とアイコンの色を決め、利用規約とプライバシーポリシーに同意します
4. 「部屋をつくる」で部屋を作り、部屋コードを友だちに伝えます。友だちは部屋コードを入れて「入る」を押します

VR では、SteamVR が動いていれば自動で表示されます（起動の順番はどちらが先でも大丈夫です）。
設定の「SteamVR と一緒に起動する」をオンにすると、SteamVR の起動に合わせてアプリも開き、SteamVR を閉じると一緒に閉じます。
詳しい使い方は同梱の「はじめにお読みください.txt」を見てください。

## データとプライバシー

- マイリスト・履歴・設定は PC の中だけに保存します（`%LOCALAPPDATA%\SyncOverlay`）
- フレンド機能のデータは設定画面から削除できます。1 年使わなかった場合も自動で削除されます
- 起動時に GitHub へ最新バージョンの番号を問い合わせ、新しいバージョンがあればホーム画面でお知らせします（ダウンロードや入れ替えは自動ではしません。設定の「アプリのバージョン」でオフにできます）。「更新する」を押すと、GitHub の Releases から新しいバージョンをダウンロードし、SHA-256 を確かめてから入れ替えて起動し直します
- 詳しくは [プライバシーポリシー](https://sync-overlay-server.syncoverlay.workers.dev/privacy.html) と [利用規約](https://sync-overlay-server.syncoverlay.workers.dev/terms.html) を見てください

## しくみ

```
 ┌──────────── 各自の PC ────────────┐
 │ WebView2（YouTube 公式埋め込み）   │
 │   └ 画面を取り込み → SteamVR overlay │
 └───────────────┬──────────────────┘
                 │ WebSocket（部屋コード・動画ID・再生位置）
     Cloudflare Workers + Durable Objects（同期・フレンド）
```

| フォルダ | 中身 |
|---|---|
| `app/` | Windows アプリ（C# / .NET 10, WinForms + WebView2, OpenVR, Windows.Graphics.Capture + Direct3D 11） |
| `app/web/` | アプリの画面（HTML / CSS / JavaScript）。本番では同期サーバーと同じ Worker から配信 |
| `server/` | 同期サーバー（Cloudflare Workers + Durable Objects, TypeScript） |
| `tools/` | 配布用 zip の作成・ライセンス表記の生成 |
| `poc/` | 初期の検証コード |

## 開発

**必要なもの**：.NET 10 SDK、Node.js、（VR 確認用に）SteamVR

```powershell
# 同期サーバーをローカルで起動
cd server
npm install
npx wrangler dev --port 8787

# アプリをローカルのサーバーにつないで起動
cd app
dotnet run -- --dev 1

# サーバーのテスト
node server/test/sync-test.mjs
node server/test/friends-test.mjs
node server/test/delete-test.mjs

# 配布用 zip を作る（dist/ に出力）
pwsh tools/package.ps1
```

主なオプション：`--dev 1`（ローカルのサーバーと画面を使う）、`--profile 名前`（別のユーザーとして起動。1 台で 2 人分を試すとき）、`--novr 1`（VR を使わない）。

## コード署名のポリシー（Code signing policy）

配布版の `SyncOverlay.exe` は、このリポジトリのソースから GitHub Actions（[.github/workflows/release.yml](.github/workflows/release.yml)）で自動ビルドしたものだけを署名します。署名はリリースごとに、下記の承認者が手動で承認します。

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org)

- 開発・レビュー（Committers and reviewers）：[kangourou-omis](https://github.com/kangourou-omis)
- 署名の承認（Approvers）：[kangourou-omis](https://github.com/kangourou-omis)
- プライバシー：このアプリが外部へ送る情報は [プライバシーポリシー](https://sync-overlay-server.syncoverlay.workers.dev/privacy.html) のとおりです（初回起動時に同意をいただきます）

※ 署名は準備中です。署名済みのバージョンが出るまでは、Windows やウイルス対策ソフトの警告が出ることがあります。

## 問い合わせ

- 不具合の報告・要望：[GitHub Issues](../../issues)
- そのほかの問い合わせ：X の DM（[@popcorn260126](https://x.com/popcorn260126)）

## ライセンス

[MIT License](LICENSE)。使用しているソフトウェアとフォントの権利表記は [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) にあります。

---

<a id="english"></a>

# Sync Overlay — English

A Windows tool for watching **YouTube videos in sync** with friends while hanging out in VRChat or other VR apps.
Each person plays the video in the official YouTube embedded player on their own PC, shown in front of them as a SteamVR overlay.

> This is an unofficial tool. It is not affiliated with, provided by, or endorsed by YouTube, Google, VRChat, or Valve.

## Features

- **Synced playback** — create a room and share the room code. Play, pause, seek and next video stay in sync for everyone (usually within 0.1 s)
- **VR display** — shown as a SteamVR overlay. Open and close it from a band on your left wrist, grab it with the grip to move it, use both hands to resize
- **Stays in VR** — built-in keyboard (Japanese kana / ABC), add videos from YouTube search results
- **Lists** — a shared "up next" queue per room, personal mylists, watch history
- **Friends** — add friends by friend code and invite them straight from your room
- **Two room modes** — "everyone" (anyone can control playback) or "host-led"

## How YouTube is used

- Videos play **unmodified** in the official YouTube embedded player. Ads are shown as YouTube serves them; nothing is blocked or skipped
- Nothing is drawn over the player, and playback pauses while the screen is closed
- The screen is captured only on your PC to show it in VR; it is never stored or sent anywhere
- Only the room code, video ID and playback position (and similar) go to the sync server — never video or audio

## Requirements

- Windows 10 / 11 (64-bit)
- For VR: SteamVR (Quest via Virtual Desktop or Steam Link also works)
- Microsoft Edge WebView2 Runtime (preinstalled on Windows 11)

The release build bundles .NET, so you don't need to install it.

## Getting started

1. Download `SyncOverlay-<version>-win-x64.zip` from [Releases](../../releases) or [BOOTH](https://mempop.booth.pm/items/9502675) (free) and extract it anywhere
2. Run `SyncOverlay.exe`
   - If Windows SmartScreen says "Windows protected your PC", click "More info" → "Run anyway" (code signing is in preparation)
3. On first run, pick a name and icon color, and agree to the Terms of Use and Privacy Policy
4. Click 「部屋をつくる」 (Create room) and share the room code. Friends enter the code and click 「入る」 (Join)

In VR, the overlay appears automatically while SteamVR is running (start them in any order).
Turn on "Launch with SteamVR" in the settings to have the app open when SteamVR starts and close when it exits.
The app UI is currently in Japanese only.

## Data and privacy

- Mylists, history and settings are stored only on your PC (`%LOCALAPPDATA%\SyncOverlay`)
- Friend data can be deleted from the settings screen, and is deleted automatically after one year of inactivity
- On launch the app asks GitHub for the latest release number and shows a notice on the home screen if a newer version exists (it never downloads or replaces anything by itself; you can turn this off in the settings). Pressing "Update" downloads the new release from GitHub Releases, verifies its SHA-256, replaces the files and restarts the app
- See the [Privacy Policy](https://sync-overlay-server.syncoverlay.workers.dev/privacy.html) and [Terms of Use](https://sync-overlay-server.syncoverlay.workers.dev/terms.html) (Japanese)

## Architecture

| Folder | Contents |
|---|---|
| `app/` | Windows app (C# / .NET 10, WinForms + WebView2, OpenVR, Windows.Graphics.Capture + Direct3D 11) |
| `app/web/` | App UI (HTML / CSS / JavaScript), served from the same Worker as the sync server in production |
| `server/` | Sync server (Cloudflare Workers + Durable Objects, TypeScript) |
| `tools/` | Release packaging and license notice generation |
| `poc/` | Early proof-of-concept code |

## Development

**Requirements:** .NET 10 SDK, Node.js, and SteamVR for VR testing.

```powershell
cd server; npm install; npx wrangler dev --port 8787   # local sync server
cd app; dotnet run -- --dev 1                          # app against the local server
node server/test/sync-test.mjs                         # server tests (also friends-test, delete-test)
pwsh tools/package.ps1                                 # build the release zip into dist/
```

Useful options: `--dev 1` (local server and UI), `--profile NAME` (run as a separate user, e.g. two users on one PC), `--novr 1` (no VR).

## Code signing policy

Release builds of `SyncOverlay.exe` are signed only when built automatically by GitHub Actions ([.github/workflows/release.yml](.github/workflows/release.yml)) from the source in this repository. Every release is approved manually by the approver below before it is signed.

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org)

- Committers and reviewers: [kangourou-omis](https://github.com/kangourou-omis)
- Approvers: [kangourou-omis](https://github.com/kangourou-omis)
- Privacy: the information this program sends to other systems is described in the [Privacy Policy](https://sync-overlay-server.syncoverlay.workers.dev/privacy.html), which you agree to on first launch

Note: code signing is in preparation. Until a signed release is available, Windows or antivirus software may show warnings.

## Contact

- Bug reports and requests: [GitHub Issues](../../issues)
- Other inquiries: DM on X ([@popcorn260126](https://x.com/popcorn260126))

## License

[MIT License](LICENSE). Third-party software and font notices are in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
