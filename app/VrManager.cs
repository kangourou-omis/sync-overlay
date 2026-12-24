using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Valve.VR;
using Vortice.Direct3D11;

namespace SyncOverlay;

/// <summary>
/// VR表示のまとめ役。
/// ・SteamVR が「すでに」動いている時だけオーバーレイを出す(こちらから SteamVR を起動しない)
/// ・左手首に小さなチップ(手首を顔の方へ向けたときだけ出る)。指してトリガーで大きな画面を開く/閉じる(閉じている間は自分の動画だけ一時停止)
/// ・大きな画面はコントローラーで指して操作(トリガー=クリック、スティック=スクロール、グリップ=つかんで移動、両手でつかむと大きさ)
/// ・文字の欄を押すと自前のキーボードを出す(SteamVR のキーボードは打鍵音が大きいため使わない。グリップでつかんで動かせる)
/// ・SteamVR が終了したら片付け、また起動されたら出し直す
/// </summary>
internal sealed class VrManager : IDisposable
{
    // 手首のチップの置き場所(左コントローラー基準)。手の甲の少し上に、顔の方へ傾けて置く。
    private static readonly HmdMatrix34_t ChipRel = VrMath.RotX(-60, new Vector3(0f, 0.03f, 0.14f));
    private const float ChipWidth = 0.14f;   // 横14cm・縦3.5cm
    private const float ChipHitMargin = 0.006f; // 当たり判定は見た目より上下左右 6mm だけ広げる

    private readonly Form _form;
    private readonly string _key;
    private readonly string _profile;
    private readonly CoreWebView2 _core;
    private readonly SearchView _search;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly object _gate = new(); // OpenVR とキャプチャの出し入れはこの鍵の中で行う

    private VrConfig _cfg = new() { Enabled = false }; // ページから設定が届くまでは出さない
    private bool _gotConfig;
    private readonly DateTime _created = DateTime.Now;
    private bool _pageReady; // ページを読み終わるまでVRの準備を始めない(起動直後の表示を遅らせないため)
    private VrOverlay? _overlay;
    private RawOverlay? _chip, _cursor;
    private VrKeyboard? _kb;
    private VrInput? _input;
    private WindowCapture? _cap;
    private Thread? _loop;
    private volatile bool _stopLoop, _quit;
    private bool _starting;
    private bool _screenOpen;
    private bool _windowHidden;
    private bool? _sentHidden;
    private Rectangle _crop;
    private DateTime _retryAfter = DateTime.MinValue;
    private string _lastStatus = "";
    private TaskCompletionSource<ID3D11Texture2D>? _shotWait;
    private (string title, string sub, string lamp) _chipInfo = ("Sync Overlay", "", "idle");

    private readonly bool _disabled; // 起動オプションでVR表示を使わない(1台で2つ起動して試すとき用)

    public VrManager(Form form, string profile, CoreWebView2 core, SearchView search, bool disabled = false)
    {
        _disabled = disabled;
        _form = form;
        _core = core;
        _search = search;
        // プロファイルごとにキーを分ける(1台で2つ起動して試すときに重ならないように)
        _profile = profile;
        _key = new string(profile.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        if (_key.Length == 0) _key = "default";
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        _form.Resize += (_, _) => UpdateCrop();
        _form.Move += (_, _) => UpdateCrop();
    }

    private Task Run(string script) => _core.ExecuteScriptAsync(script);

    // ---- ページ(JavaScript)から ----

    private void SendAutoLaunch() =>
        _ = Run($"window.app?.vrAutoLaunch?.({{\"on\":{(AutoLaunch.Enabled ? "true" : "false")}}})");

    public void OnPageMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            switch (r.GetProperty("op").GetString())
            {
                case "config":
                    var c = new VrConfig
                    {
                        Enabled = !_disabled && r.GetProperty("enabled").GetBoolean(),
                        Width = r.GetProperty("width").GetSingle(),
                        Distance = r.GetProperty("distance").GetSingle(),
                        Height = r.GetProperty("height").GetSingle(),
                    };
                    var moved = _gotConfig && (c.Distance != _cfg.Distance || c.Height != _cfg.Height);
                    var resized = MathF.Abs(c.Width - _cfg.Width) > 0.005f;
                    _cfg = c;
                    _gotConfig = true;
                    lock (_gate)
                    {
                        if (resized) _overlay?.SetWidth(c.Width);
                        if (moved && _screenOpen) _overlay?.PlaceInFront(c);
                    }
                    Tick();
                    break;
                case "summon": // 部屋のゴーグルボタン・設定の「目の前に呼ぶ」
                    lock (_gate)
                    {
                        if (_overlay == null) break;
                        SetScreenOpen(true);
                        _overlay.PlaceInFront(_cfg);
                    }
                    Tick();
                    break;
                case "getAutoLaunch":
                    SendAutoLaunch();
                    break;
                case "autoLaunch": // 設定の「SteamVR と一緒に起動する」
                    AutoLaunch.SetEnabled(r.GetProperty("on").GetBoolean());
                    lock (_gate) if (_overlay != null) AutoLaunch.Apply(_profile, _key); // つながっていなければ、次につながった時に反映
                    SendAutoLaunch();
                    break;
                case "status":
                    _lastStatus = "";
                    Tick();
                    break;
                case "chip":
                    _chipInfo = (r.GetProperty("title").GetString() ?? "", r.GetProperty("sub").GetString() ?? "",
                        r.GetProperty("lamp").GetString() ?? "idle");
                    lock (_gate) DrawChip();
                    break;
                case "keyboard":
                    lock (_gate)
                    {
                        if (_overlay == null || !_screenOpen) break;
                        _kb?.Open(r.GetProperty("text").GetString() ?? "", r.GetProperty("desc").GetString() ?? "", KbForPage);
                    }
                    break;
                case "search":
                    _search.Search(r.GetProperty("q").GetString() ?? "");
                    break;
                case "searchRect":
                    var rect = r.GetProperty("rect");
                    if (rect.ValueKind == JsonValueKind.Null) _search.SetRect(null, null, null, null);
                    else _search.SetRect(rect.GetProperty("x").GetDouble(), rect.GetProperty("y").GetDouble(),
                        rect.GetProperty("w").GetDouble(), rect.GetProperty("h").GetDouble());
                    break;
            }
        }
        catch (Exception e) { Program.Log("VR message error: " + e.Message); }
    }

    /// <summary>ページを読み終わった(ここからVRの準備を始める)</summary>
    public void OnPageLoaded()
    {
        if (_pageReady) return;
        _pageReady = true;
        Tick();
    }

    public void SetWindowHidden(bool hidden)
    {
        _windowHidden = hidden;
        lock (_gate) _overlay?.SetVisible(_screenOpen && !hidden);
        Tick();
    }

    // ---- 定期処理(UIスレッド) ----

    private void Tick()
    {
        try { TickCore(); }
        catch (Exception e) { Program.Log("VR tick error: " + e); Status("error", "VR表示でエラーが起きました"); }
        SyncHidden();
    }

    private void TickCore()
    {
        if (!_pageReady && DateTime.Now - _created > TimeSpan.FromSeconds(5)) _pageReady = true; // 読み込みが終わらなくても5秒で始める
        if (!_gotConfig || !_pageReady) return;
        var running = IsSteamVrRunning();

        if (_overlay == null)
        {
            if (!_cfg.Enabled) { Status("disabled", "VR表示はオフです"); return; }
            if (!running) { Status("waiting", "SteamVR が起動するとVRに表示します"); return; }
            if (DateTime.Now < _retryAfter || _starting) return;
            Start();
            return;
        }

        // ここからはオーバーレイが出ている時
        if (_quit || !running || !_cfg.Enabled)
        {
            var steamVrQuit = _quit || !running;
            StopVr();
            // SteamVR から起動された時は、SteamVR の終了に合わせて閉じる
            if (steamVrQuit && Program.LaunchedBySteamVr) { Program.Log("SteamVR quit: closing"); UI(() => _form.Close()); return; }
            _retryAfter = DateTime.Now.AddSeconds(5); // 終了直後の SteamVR へすぐ繋ぎ直さない
            TickCore();
            return;
        }
        UpdateCrop();
        SyncCapture();
        if (_windowHidden) Status("hidden", "ウィンドウが最小化されているため、VRには表示していません");
        else if (!_screenOpen) Status("mini", "VRでは小さくしています（左手首を顔の方へ向けて「開く」を指し、トリガーで表示）");
        else Status("on", "VRに表示しています");
    }

    /// <summary>
    /// 自分の動画を止めておくべきか(ウィンドウが最小化されている、またはVRで画面を閉じている)をページへ伝える。
    /// YouTube の規約: 見えていないプレイヤーで再生しない。
    /// </summary>
    private void SyncHidden()
    {
        bool hidden;
        lock (_gate) hidden = _windowHidden || (_overlay != null && !_screenOpen);
        if (_sentHidden == hidden) return;
        _sentHidden = hidden;
        _ = Run($"window.app?.setHidden({(hidden ? "true" : "false")})");
    }

    private async void Start()
    {
        _starting = true;
        VrOverlay? ov = null;
        try
        {
            lock (_gate)
            {
                ov = VrOverlay.TryCreate(_key);
                if (ov != null)
                {
                    ov.SetWidth(_cfg.Width);
                    _chip = new RawOverlay($"io.github.syncoverlay.{_key}.chip", "Sync Overlay (wrist)", ChipWidth, 10);
                    _cursor = new RawOverlay($"io.github.syncoverlay.{_key}.cursor", "Sync Overlay (pointer)", 0.02f, 20);
                    using (var bmp = VrArt.Cursor()) _cursor.SetImage(bmp);
                    _kb = new VrKeyboard(new RawOverlay($"io.github.syncoverlay.{_key}.keyboard", "Sync Overlay (keyboard)", VrKeyboard.WidthMeters, 15), () => _cap);
                    _input = VrInput.TryCreate();
                }
            }
            if (ov == null)
            {
                _retryAfter = DateTime.Now.AddSeconds(10);
                Status("error", "SteamVR に接続できませんでした。少し待って再試行します");
                return;
            }
            Program.Log("VR overlay created" + (_input == null ? " (no input)" : ""));
            AutoLaunch.Apply(_profile, _key);
            UpdateCrop();
            var cap = _cap ?? await WindowCapture.StartAsync(_form.Handle);
            lock (_gate)
            {
                _overlay = ov;
                _screenOpen = false; // 最初は手首のチップだけ
                ov.SetVisible(false);
                DrawChip();
                if (_cap == null) { _cap = cap; _cap.FrameArrived += OnFrame; }
            }
            _quit = false;
            _stopLoop = false;
            _loop = new Thread(Loop) { IsBackground = true, Name = "VR input" };
            _loop.Start();
        }
        catch (Exception e)
        {
            Program.Log("VR start error: " + e);
            if (ov != null && ov != _overlay) lock (_gate) ov.Dispose();
            StopVr();
            _retryAfter = DateTime.Now.AddSeconds(10);
            Status("error", "VR表示を始められませんでした");
        }
        finally { _starting = false; }
        Tick();
    }

    private void StopVr()
    {
        _stopLoop = true;
        if (_loop != null && _loop != Thread.CurrentThread) _loop.Join(1000);
        _loop = null;
        lock (_gate)
        {
            var had = _overlay != null || _chip != null;
            _overlay?.Dispose(); _overlay = null;
            _chip?.Dispose(); _chip = null;
            _cursor?.Dispose(); _cursor = null;
            _kb?.Dispose(); _kb = null;
            _input = null;
            _screenOpen = false;
            if (had)
            {
                OpenVR.Shutdown();
                Program.Log("VR overlay closed");
            }
            if (_shotWait == null) StopCapture();
        }
    }

    private DateTime _nextBeat = DateTime.Now.AddMinutes(1);
    private int _submits;

    /// <summary>
    /// 大きな画面を開いている間だけウィンドウを取り込む(UIスレッド)。閉じている間は止めて、Windows の画面描画の負担を減らす。
    /// あわせて1分ごとに取り込みの様子を記録する(PCの画面が固まったときに、いつ何が止まったかを追えるように)。
    /// </summary>
    private void SyncCapture()
    {
        bool want;
        lock (_gate) want = _overlay != null && _screenOpen && !_windowHidden;
        try
        {
            if (_cap != null)
            {
                if (want && !_cap.Capturing) _cap.Resume();
                else if (!want && _cap.Capturing && _shotWait == null) _cap.Pause();
            }
        }
        catch (Exception e) { Program.Log("capture switch error: " + e.Message); }
        if (DateTime.Now >= _nextBeat)
        {
            _nextBeat = DateTime.Now.AddMinutes(1);
            Program.Log($"VR beat capturing={_cap?.Capturing ?? false} frames/min={_cap?.TakeFrameCount() ?? 0} submits/min={Interlocked.Exchange(ref _submits, 0)} open={_screenOpen}");
        }
    }

    private void StopCapture()
    {
        if (_cap == null) return;
        _cap.FrameArrived -= OnFrame;
        _cap.Dispose();
        _cap = null;
    }

    /// <summary>大きな画面を開く/閉じる(_gate の中で呼ぶ)</summary>
    private void SetScreenOpen(bool open)
    {
        if (_overlay == null || _screenOpen == open) return;
        _screenOpen = open;
        if (!open) CloseKeyboard();
        if (open && _overlay.NeedsReplace(4f)) _overlay.PlaceInFront(_cfg);
        _overlay.AnimateVisible(open && !_windowHidden);
        DrawChip();
        UI(() => { _lastStatus = ""; Tick(); });
    }

    private bool _chipHover;
    private int _chipMinute = -1;

    private void DrawChip()
    {
        if (_chip == null) return;
        var now = DateTime.Now;
        _chipMinute = now.Hour * 60 + now.Minute;
        using var bmp = VrArt.Chip(_chipInfo.title, _chipInfo.sub, _chipInfo.lamp, _screenOpen, _chipHover, now);
        _chip.SetImage(bmp, _cap);
    }

    // ---- 入力のループ(専用スレッド、約60回/秒) ----

    private sealed class Hand
    {
        public bool Right;
        public HandState S;
        public bool PrevClick, PrevGrab;
        public int Target;           // 0=なし 1=画面 2=チップ 3=キーボード
        public Vector2 KbUv;         // キーボード上の位置(0〜1)
        public Vector2 Px;           // 画面上の位置(クライアント座標のピクセル)
        public bool Pressing;        // 画面上でトリガーを押している
        public Vector2 PressPx;
        public Vector2? HoverPx;     // 最後にページへ送ったポインターの位置(同じ位置なら送り直さない)
        public bool Dragging;
        public bool Grabbing;
        public bool GrabbingKb;      // キーボードをつかんでいる
        public HmdMatrix34_t GrabOffset;
    }

    private void Loop()
    {
        var hands = new[] { new Hand { Right = false }, new Hand { Right = true } };
        var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        uint chipDevice = uint.MaxValue;
        float chipAlpha = 0;
        var chipLooking = false;
        var sw = Stopwatch.StartNew();
        var last = sw.Elapsed.TotalSeconds;
        Hand? active = null; // 最後に操作した手(両手で指しているときはこちらを優先)
        var widthChanged = false;
        (bool on, float dist, float width, Vector3 mid, HmdMatrix34_t mat) two = default;

        while (!_stopLoop)
        {
            // 画面を動かしている間は、ヘッドセットの表示1回ごとに更新する(ガクガクしないように)
            var moving = (_screenFollow?.On ?? false) || (_kbFollow?.On ?? false) || (_overlay?.Animating ?? false) || (_kb?.Animating ?? false);
            if (moving && OpenVR.Overlay != null && OpenVR.Overlay.WaitFrameSync(30) == EVROverlayError.None) { }
            else Thread.Sleep(12);
            var now = sw.Elapsed.TotalSeconds;
            var dt = (float)Math.Min(0.1, now - last);
            last = now;
            try
            {
                lock (_gate)
                {
                    if (_overlay == null || _chip == null || _cursor == null) continue;
                    var ev = _overlay.PumpEvents();
                    if (ev.Quit) { _quit = true; UI(Tick); return; }
                    // 手首のチップ: 左コントローラーにくっつける
                    var left = OpenVR.System.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.LeftHand);
                    if (left != chipDevice)
                    {
                        chipDevice = left;
                        if (left < OpenVR.k_unMaxTrackedDeviceCount) _chip.SetDeviceRelative(left, ChipRel);
                        else { _chip.Show(false); chipAlpha = 0; }
                    }
                    if (_input == null) continue;
                    _input.Update(ref hands[0].S, ref hands[1].S);

                    HmdMatrix34_t chipWorld = default;
                    var chipOk = false;
                    if (left < OpenVR.k_unMaxTrackedDeviceCount)
                    {
                        OpenVR.System.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, 0, poses);
                        if (poses[left].bPoseIsValid) { chipWorld = VrMath.Mul(poses[left].mDeviceToAbsoluteTracking, ChipRel); chipOk = true; }
                    }

                    // チップは「手首を見ている」ときだけ出す(腕時計を見るように手首を返したとき)。
                    // 写真を撮るときなど普段の姿勢では消えているので、誤って押さない。出入りで行ったり来たりしないよう、消す方の条件は少し緩める
                    var looking = false;
                    if (chipOk && poses[0].bPoseIsValid)
                    {
                        var head = poses[0].mDeviceToAbsoluteTracking;
                        var hp = VrMath.Pos(head);
                        var cp = VrMath.Pos(chipWorld);
                        var toHead = Vector3.Normalize(hp - cp);
                        var facing = Vector3.Dot(toHead, VrMath.AxisZ(chipWorld));  // チップの面が顔を向いている
                        var inView = Vector3.Dot(-VrMath.AxisZ(head), -toHead);      // チップが視界の真ん中寄りにある
                        var near = Vector3.Distance(hp, cp) < 0.8f;
                        looking = near && (chipLooking ? facing > 0.5f && inView > 0.55f : facing > 0.72f && inView > 0.72f);
                    }
                    chipLooking = looking;
                    var target = looking ? 1f : 0f;
                    if (chipAlpha != target)
                    {
                        var was = chipAlpha;
                        chipAlpha = looking ? Math.Min(1, chipAlpha + dt * 8) : Math.Max(0, chipAlpha - dt * 6);
                        _chip.SetAlpha(chipAlpha);
                        if (was == 0 && chipAlpha > 0) _chip.Show(true);
                        if (chipAlpha == 0) _chip.Show(false);
                    }
                    chipOk = chipOk && chipAlpha > 0.85f; // 出きっているときだけ押せる

                    // 当たり判定
                    var screenOn = _screenOpen && _overlay.Visible;
                    HmdMatrix34_t? cursorAt = null;
                    float cursorDist = 1;
                    foreach (var h in hands)
                    {
                        var prevTarget = h.Target;
                        h.Target = 0;
                        if (!h.S.Valid) { h.PrevClick = h.S.Click; h.PrevGrab = h.S.Grab; continue; }
                        float best = float.MaxValue;
                        Vector3 point = default;
                        if (screenOn && VrMath.Hit(_overlay.Transform, _overlay.Width, _overlay.Aspect, h.S.Origin, h.S.Dir, out var u, out var v, out var d, out var p))
                        {
                            best = d; h.Target = 1; point = p;
                            h.Px = new Vector2(u * _crop.Width, v * _crop.Height);
                        }
                        if (_kb is { IsOpen: true } kb && VrMath.Hit(kb.Transform, kb.Width, kb.Aspect, h.S.Origin, h.S.Dir, out var ku, out var kv, out var d3, out var p3) && d3 < best)
                        {
                            best = d3; h.Target = 3; point = p3;
                            h.KbUv = new Vector2(ku, kv);
                        }
                        if (h.Right && chipOk && VrMath.Hit(chipWorld, _chip.Width + ChipHitMargin * 2,
                            (_chip.Width * _chip.Aspect + ChipHitMargin * 2) / (_chip.Width + ChipHitMargin * 2), h.S.Origin, h.S.Dir, out _, out _, out var d2, out var p2) && d2 < best)
                        {
                            best = d2; h.Target = 2; point = p2;
                        }
                        // つかんでいる/押している間は、その画面を指していることにする
                        if (h.Pressing) h.Target = 1;
                        if (h.Target != prevTarget && h.Target != 0) _input.Buzz(h.Right);

                        HandleHand(h, h == hands[0] ? hands[1] : hands[0], dt, ref active);

                        if (h.Target != 0 && (cursorAt == null || h == active))
                        {
                            var basis = h.Target switch { 1 => _overlay.Transform, 3 => _kb!.Transform, _ => chipWorld };
                            var n = VrMath.AxisZ(basis);
                            var side = Vector3.Dot(h.S.Dir, n) > 0 ? -1f : 1f; // 見ている側へ少し浮かせる
                            cursorAt = VrMath.WithPos(basis, point + n * side * 0.004f);
                            cursorDist = best;
                        }
                        h.PrevClick = h.S.Click;
                        h.PrevGrab = h.S.Grab;
                    }
                    // 両手でつかんでいる: 手の間の距離に合わせて大きさを変え、両手の真ん中に合わせて動かす(向きはそのまま)
                    if (hands[0].Grabbing && hands[1].Grabbing && hands[0].S.Valid && hands[1].S.Valid)
                    {
                        var mid = (hands[0].S.Origin + hands[1].S.Origin) / 2;
                        var dist = Vector3.Distance(hands[0].S.Origin, hands[1].S.Origin);
                        if (_screenFollow != null) { _screenFollow.On = false; _screenFollow.Hand = null; }
                        if (!two.on)
                            two = (true, Math.Max(dist, 0.05f), _overlay.Width, mid, _overlay.Transform);
                        var scale = dist / two.dist;
                        var w = Math.Clamp(two.width * scale, 0.5f, 4f);
                        scale = w / two.width;
                        _overlay.SetWidth(w);
                        _overlay.SetTransform(VrMath.WithPos(two.mat, mid + (VrMath.Pos(two.mat) - two.mid) * scale));
                        widthChanged = true;
                    }
                    else if (two.on)
                    {
                        // 片手を離した: 残った手で、そのままの位置から持ち続ける
                        two.on = false;
                        foreach (var h in hands)
                            if (h.Grabbing)
                            {
                                h.GrabOffset = VrMath.Mul(VrMath.InvRigid(h.S.Pose), _overlay.Transform);
                                if (HandDevice(h, out _, out var sdp, predict: true)) ScreenFollow.Start(h, sdp, _overlay.Transform);
                            }
                    }

                    if (_screenFollow?.On == true) _screenFollow.Step(dt);
                    if (_kbFollow?.On == true) { if (_kb is { IsOpen: true }) _kbFollow.Step(dt); else _kbFollow.On = false; }
                    _overlay.StepAnim();
                    _kb?.StepAnim();

                    // チップ: 指しているときは明るくする。時計は分が変わったら描き直す
                    var chipHover = hands.Any(x => x.Target == 2);
                    var minute = DateTime.Now.Hour * 60 + DateTime.Now.Minute;
                    if (chipHover != _chipHover || minute != _chipMinute) { _chipHover = chipHover; DrawChip(); }

                    // キーボード: 指しているキーを明るくする(両手で指していたら最後に操作した手)
                    if (_kb is { IsOpen: true })
                    {
                        var kh = active is { Target: 3 } ? active : hands.FirstOrDefault(x => x.Target == 3);
                        _kb.Hover(kh?.KbUv);
                    }

                    if (cursorAt is { } cm)
                    {
                        _cursor.SetWidth(Math.Clamp(0.006f + cursorDist * 0.008f, 0.008f, 0.04f));
                        _cursor.SetAbsolute(cm);
                        _cursor.Show(true);
                    }
                    else _cursor.Show(false);

                    if (widthChanged && !hands[0].Grabbing && !hands[1].Grabbing)
                    {
                        widthChanged = false;
                        var w = _overlay.Width.ToString("0.00", CultureInfo.InvariantCulture);
                        UI(() => _ = Run($"window.app?.vrWidth?.({w})"));
                    }
                }
            }
            catch (Exception e) { Program.Log("VR loop error: " + e.Message); Thread.Sleep(500); }
        }
    }

    private readonly TrackedDevicePose_t[] _handPoses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];

    // ---- 画面をつかんで動かす: ふんわり追いかける ----
    // 画面は手が示す位置(目標)へ毎フレーム少しずつ近づく。手の小さな震えは吸収され、大きく動かすと滑らかに付いてくる。
    // 手首をひねっても傾かないよう、画面は常に水平に保つ。離したら最後の目標までそのまま着地する。
    private const float SmoothTau = 0.09f;   // 追いかけの速さ(秒)。大きいほどふんわり
    /// <summary>つかんだ物(画面・キーボード)を、手が示す位置へふんわり追いかけさせる</summary>
    private sealed class Follow
    {
        public bool On;
        public Hand? Hand;           // つかんでいる手(null = 離して着地中)
        public HmdMatrix34_t Rel, Target;
        public Vector3 Pos;
        public Quaternion Rot;
        public Action? Landed;       // 離した後、着地し終わったとき
        private readonly Action<HmdMatrix34_t> _set;
        public Follow(Action<HmdMatrix34_t> set) { _set = set; }

        public void Start(Hand h, HmdMatrix34_t devicePose, HmdMatrix34_t current)
        {
            Rel = VrMath.Mul(VrMath.InvRigid(devicePose), current);
            Target = Upright(current);
            if (!On) { Pos = VrMath.Pos(current); Rot = ToQuat(current); }
            Hand = h;
            On = true;
        }

        public void Aim(HmdMatrix34_t devicePose) => Target = Upright(VrMath.Mul(devicePose, Rel));

        public void Step(float dt)
        {
            var k = 1f - MathF.Exp(-Math.Max(dt, 0.001f) / SmoothTau);
            var tp = VrMath.Pos(Target);
            var tq = ToQuat(Target);
            Pos = Vector3.Lerp(Pos, tp, k);
            Rot = Quaternion.Normalize(Quaternion.Slerp(Rot, tq, k));
            _set(FromQuat(Rot, Pos));
            if (Hand == null && Vector3.Distance(Pos, tp) < 0.001f && MathF.Abs(Quaternion.Dot(Rot, tq)) > 0.99999f)
            {
                On = false;
                Landed?.Invoke();
            }
        }
    }

    private Follow? _screenFollow, _kbFollow;
    private Follow ScreenFollow => _screenFollow ??= new Follow(t => _overlay?.SetTransform(t));
    private Follow KbFollow => _kbFollow ??= new Follow(t => _kb?.SetTransform(t)) { Landed = () => _kb?.RememberPlacement() };

    /// <summary>画面の向きから「ひねり(横の傾き)」を除く: 正面の向きはそのままで、上下はいつも世界の上下に合わせる</summary>
    private static HmdMatrix34_t Upright(HmdMatrix34_t m)
    {
        var z = Vector3.Normalize(VrMath.AxisZ(m));
        var x = Vector3.Cross(Vector3.UnitY, z);
        if (x.LengthSquared() < 1e-4f) return m; // 真上/真下を向いている: そのまま
        x = Vector3.Normalize(x);
        var y = Vector3.Cross(z, x);
        return new HmdMatrix34_t
        {
            m0 = x.X, m1 = y.X, m2 = z.X, m3 = m.m3,
            m4 = x.Y, m5 = y.Y, m6 = z.Y, m7 = m.m7,
            m8 = x.Z, m9 = y.Z, m10 = z.Z, m11 = m.m11,
        };
    }

    private static Quaternion ToQuat(in HmdMatrix34_t m) => Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(
        m.m0, m.m4, m.m8, 0, m.m1, m.m5, m.m9, 0, m.m2, m.m6, m.m10, 0, 0, 0, 0, 1)));

    private static HmdMatrix34_t FromQuat(Quaternion q, Vector3 p)
    {
        var r = Matrix4x4.CreateFromQuaternion(q);
        return new HmdMatrix34_t
        {
            m0 = r.M11, m1 = r.M21, m2 = r.M31, m3 = p.X,
            m4 = r.M12, m5 = r.M22, m6 = r.M32, m7 = p.Y,
            m8 = r.M13, m9 = r.M23, m10 = r.M33, m11 = p.Z,
        };
    }

    private float _hz, _toPhotons;

    /// <summary>
    /// その手のコントローラーの番号と位置。predict=true なら、次に表示される瞬間の位置を予測して返す
    /// (今の位置を使うと、表示されるときには手が先に進んでいて遅れて見える)
    /// </summary>
    private bool HandDevice(Hand h, out uint device, out HmdMatrix34_t pose, bool predict = false)
    {
        pose = default;
        device = OpenVR.System.GetTrackedDeviceIndexForControllerRole(h.Right ? ETrackedControllerRole.RightHand : ETrackedControllerRole.LeftHand);
        if (device >= OpenVR.k_unMaxTrackedDeviceCount) return false;
        var ahead = 0f;
        if (predict)
        {
            if (_hz <= 0)
            {
                var err = ETrackedPropertyError.TrackedProp_Success;
                _hz = OpenVR.System.GetFloatTrackedDeviceProperty(0, ETrackedDeviceProperty.Prop_DisplayFrequency_Float, ref err);
                if (_hz < 30 || _hz > 240) _hz = 90;
                _toPhotons = OpenVR.System.GetFloatTrackedDeviceProperty(0, ETrackedDeviceProperty.Prop_SecondsFromVsyncToPhotons_Float, ref err);
                if (_toPhotons < 0 || _toPhotons > 0.05f) _toPhotons = 0.011f;
            }
            float since = 0; ulong frame = 0;
            OpenVR.System.GetTimeSinceLastVsync(ref since, ref frame);
            ahead = Math.Clamp(1f / _hz - since + _toPhotons, 0f, 0.05f);
        }
        OpenVR.System.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, ahead, _handPoses);
        if (!_handPoses[device].bPoseIsValid) return false;
        pose = _handPoses[device].mDeviceToAbsoluteTracking;
        return true;
    }

    /// <summary>1本の手の操作(_gate の中で呼ぶ)</summary>
    private void HandleHand(Hand h, Hand other, float dt, ref Hand? active)
    {
        var clickDown = h.S.Click && !h.PrevClick;
        var clickUp = !h.S.Click && h.PrevClick;
        var grabDown = h.S.Grab && !h.PrevGrab;
        var grabUp = !h.S.Grab && h.PrevGrab;

        // キーボードをつかむ: グリップで持って動かす。離した場所を覚え、次に開いたときもそこに出す
        if (grabDown && h.Target == 3 && _kb is { IsOpen: true } && !h.Pressing)
        {
            h.GrabbingKb = true;
            h.GrabOffset = VrMath.Mul(VrMath.InvRigid(h.S.Pose), _kb.Transform);
            if (HandDevice(h, out _, out var kdp, predict: true)) KbFollow.Start(h, kdp, _kb.Transform);
            active = h;
        }
        if (h.GrabbingKb)
        {
            if (!h.S.Grab || _kb is not { IsOpen: true })
            {
                h.GrabbingKb = false;
                // 離した: 着地し終わったら場所を覚える(KbFollow.Landed)。キーボードが閉じたならその場で覚える
                if (_kbFollow is { On: true } kf && kf.Hand == h && _kb is { IsOpen: true }) kf.Hand = null;
                else _kb?.RememberPlacement();
            }
            else
            {
                if (_kbFollow is { On: true } kf && kf.Hand == h) { if (HandDevice(h, out _, out var kdp2, predict: true)) kf.Aim(kdp2); }
                else _kb.SetTransform(VrMath.Mul(h.S.Pose, h.GrabOffset));
                return;
            }
        }

        // つかむ: グリップで画面を持って動かす。両手でつかむと、手の間の距離で大きさが変わる(両手の処理は Loop 側)
        if (grabDown && !h.Pressing && (h.Target == 1 || other.Grabbing))
        {
            h.Grabbing = true;
            h.GrabOffset = VrMath.Mul(VrMath.InvRigid(h.S.Pose), _overlay!.Transform);
            if (!other.Grabbing && HandDevice(h, out _, out var gdp, predict: true)) ScreenFollow.Start(h, gdp, _overlay.Transform);
            active = h;
        }
        if (h.Grabbing)
        {
            if (grabUp || !h.S.Grab) { h.Grabbing = false; if (_screenFollow?.Hand == h) _screenFollow.Hand = null; } // 離した: 最後の目標までふんわり着地
            else
            {
                if (!other.Grabbing)
                {
                    if (_screenFollow is { On: true } f && f.Hand == h) { if (HandDevice(h, out _, out var dp2, predict: true)) f.Aim(dp2); }
                    else _overlay!.SetTransform(VrMath.Mul(h.S.Pose, h.GrabOffset));
                }
                return;
            }
        }

        // キーボード: 指してトリガーで押す(音は出さず、コントローラーを震わせる)
        if (h.Target == 3)
        {
            if (clickDown && _kb != null)
            {
                active = h;
                _input?.Buzz(h.Right, 0.015f, 0.35f);
                var res = _kb.Press(h.KbUv);
                if (res == VrKeyboard.Result.Done) DeliverKeyboard(_kb.Text, _kb.Tag ?? KbForPage);
                else if (res == VrKeyboard.Result.Closed) UI(() => _ = Run("window.app?.vrKeyboardClosed?.()"));
            }
            return;
        }

        // チップ: 指してトリガーで開く/閉じる
        if (h.Target == 2)
        {
            if (clickDown) { SetScreenOpen(!_screenOpen); _input?.Buzz(h.Right, 0.04f, 0.5f); active = h; }
            return;
        }

        // 画面: トリガー=クリック(押した直後の小さなブレは無視)、そのまま動かすとドラッグ
        if (h.Target == 1 || h.Pressing)
        {
            if (clickDown && h.Target == 1)
            {
                h.Pressing = true; h.Dragging = false; h.PressPx = h.Px; active = h;
                Mouse("mousePressed", h.Px, 1);
                return;
            }
            if (h.Pressing)
            {
                if (!h.Dragging && Vector2.Distance(h.Px, h.PressPx) > 14 * _form.DeviceDpi / 96f) h.Dragging = true;
                var at = h.Dragging ? h.Px : h.PressPx;
                if (clickUp || !h.S.Click)
                {
                    h.Pressing = false;
                    Mouse("mouseReleased", at, 0);
                    UI(AfterClick);
                }
                else if (h.Dragging) Mouse("mouseMoved", at, 1);
                return;
            }
            if (active == null || active == h || active.Target != 1)
            {
                // ポインターが動いたときだけ送る。パソコンのマウスを使っている間は送らない
                // (毎フレーム送ると、マウスの位置が本物とレーザーの間で行き来してブルブルし、ドラッグでの範囲選択も途切れる)
                if (!DesktopMouseActive() && (h.HoverPx is not { } hp || Vector2.Distance(hp, h.Px) >= 2 * _form.DeviceDpi / 96f))
                {
                    h.HoverPx = h.Px;
                    Mouse("mouseMoved", h.Px, 0);
                }
                if (MathF.Abs(h.S.Stick.Y) > 0.25f) Wheel(h.Px, -h.S.Stick.Y * 1100 * dt);
            }
        }
    }

    // ---- ページへのマウス操作(DevTools Protocol。ウィンドウが前面になくても届く) ----

    private CoreWebView2? _pressCore, _lastClickCore;

    // パソコンのマウスが最近(2秒以内)動いたか。動いている間は、VRのポインターの位置をページへ送らない
    private Point _deskCursor;
    private long _deskMovedAt = long.MinValue / 2;
    private bool DesktopMouseActive()
    {
        var p = Cursor.Position;
        if (p != _deskCursor) { _deskCursor = p; _deskMovedAt = Environment.TickCount64; }
        return Environment.TickCount64 - _deskMovedAt < 2000;
    }
    private static readonly object KbForPage = new(), KbForSearch = new(); // キーボードが何の欄のためか

    /// <summary>キーボードで確定した文字を届ける(_gate の中で呼ぶ)</summary>
    private void DeliverKeyboard(string text, object tag)
    {
        var t = JsonSerializer.Serialize(text);
        if (tag == KbForSearch)
        {
            // 検索結果(YouTube のサイト)の欄に入力した → その言葉で検索し直し、部屋の検索欄にも同じ言葉を入れる
            UI(() =>
            {
                if (text.Trim().Length > 0) _search.Search(text.Trim());
                _ = Run($"window.app?.vrSearchText?.({t})");
            });
        }
        else UI(() => _ = Run($"window.app?.vrKeyboard?.({t})"));
    }

    /// <summary>キーボードを閉じる(_gate の中で呼ぶ)</summary>
    private void CloseKeyboard()
    {
        if (_kb is not { IsOpen: true }) return;
        _kb.Close();
        UI(() => _ = Run("window.app?.vrKeyboardClosed?.()"));
    }

    /// <summary>VRのポインターで押した直後: 文字の欄を押していたら自前のキーボードを出す。</summary>
    private async void AfterClick()
    {
        try
        {
            if (_lastClickCore == _core) { _ = Run("window.app?.vrClicked?.()"); return; }
            if (_lastClickCore == null || _lastClickCore != _search.Core) return;
            await Task.Delay(120); // 押したことで欄が選ばれるのを待つ
            var json = await _lastClickCore.ExecuteScriptAsync(
                "(() => { const e = document.activeElement; return e && e.tagName === 'INPUT' && /^(text|search|)$/.test(e.type) ? e.value : null; })()");
            if (json == "null") return;
            var text = JsonSerializer.Deserialize<string>(json) ?? "";
            lock (_gate)
            {
                if (_overlay == null || !_screenOpen) return;
                _kb?.Open(text, "YouTube で検索", KbForSearch);
            }
        }
        catch (Exception e) { Program.Log("after click error: " + e.Message); }
    }
    private Point _pressOffset;

    private Task<string?>? _pressVideo; // 検索結果で押した位置の動画(押す前に調べる)

    private void Mouse(string type, Vector2 px, int buttons)
    {
        UI(async () =>
        {
            var (core, local) = Route(px, type);
            if (core == null) return;
            if (core == _search.Core && type is "mousePressed" or "mouseReleased")
            {
                if (type == "mousePressed") _pressVideo = _search.VideoAtAsync(core, local.X, local.Y);
                var check = _pressVideo;
                var id = check == null ? null : await check;
                if (id != null)
                {
                    // 動画を押した: YouTube には押したことを送らず、部屋へ渡す
                    if (type == "mouseReleased") { _pressVideo = null; _search.PickFromVr(id); }
                    return;
                }
            }
            var payload = JsonSerializer.Serialize(new
            {
                type,
                x = local.X, y = local.Y,
                button = type == "mouseMoved" && buttons == 0 ? "none" : "left",
                buttons,
                clickCount = type == "mouseMoved" ? 0 : 1,
            });
            _ = core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", payload);
        });
    }

    private void Wheel(Vector2 px, float deltaY)
    {
        UI(() =>
        {
            var (core, local) = Route(px, "mouseWheel");
            if (core == null) return;
            var payload = JsonSerializer.Serialize(new { type = "mouseWheel", x = local.X, y = local.Y, deltaX = 0, deltaY });
            _ = core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", payload);
        });
    }

    /// <summary>画面上のピクセル位置から、送り先(部屋のページか検索結果か)と、その中での CSS 座標を決める。</summary>
    private (CoreWebView2? core, Vector2 local) Route(Vector2 px, string type)
    {
        var scale = _form.DeviceDpi / 96f;
        CoreWebView2 core;
        Point offset;
        if (_pressCore != null && type != "mousePressed")
        {
            core = _pressCore; offset = _pressOffset;
        }
        else if (_search.Bounds is { } b && b.Contains((int)px.X, (int)px.Y) && _search.Core is { } sc)
        {
            core = sc; offset = b.Location;
        }
        else { core = _core; offset = Point.Empty; }

        if (type == "mousePressed") { _pressCore = core; _pressOffset = offset; }
        if (type == "mouseReleased") { _lastClickCore = _pressCore ?? core; _pressCore = null; }
        // 検索結果は表示倍率を下げているので、その分ページの座標は大きくなる
        var zoom = core == _search.Core ? (float)_search.Zoom : 1f;
        return (core, new Vector2((px.X - offset.X) / scale / zoom, (px.Y - offset.Y) / scale / zoom));
    }

    private void UI(Action a)
    {
        try { if (_form.IsHandleCreated && !_form.IsDisposed) _form.BeginInvoke(a); }
        catch { /* 終了中 */ }
    }

    // ---- キャプチャのスレッドから ----

    private void OnFrame(ID3D11Texture2D tex)
    {
        lock (_gate)
        {
            if (_cap == null) return;
            if (_shotWait != null)
            {
                var copy = CopyRegion(_cap, tex, _crop);
                _shotWait.TrySetResult(copy);
                _shotWait = null;
            }
            if (_overlay != null && _screenOpen && !_windowHidden && _crop.Width > 0) { _overlay.Submit(_cap, tex, _crop); Interlocked.Increment(ref _submits); }
        }
    }

    // ---- 確認用: VRへ送る範囲を PNG に保存(VR機器が無くても切り抜きを確かめられる) ----

    public async Task SaveShotAsync(string path, int delayMs)
    {
        try
        {
            await Task.Delay(delayMs);
            UpdateCrop();
            var wait = new TaskCompletionSource<ID3D11Texture2D>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_cap == null)
            {
                var cap = await WindowCapture.StartAsync(_form.Handle);
                lock (_gate) { _cap = cap; _cap.FrameArrived += OnFrame; }
            }
            lock (_gate) _shotWait = wait;
            if (!_cap!.Capturing) _cap.Resume(); // 確認用の撮影は、画面を閉じていても取り込む
            _form.Invalidate(true); // 新しいフレームを出させる
            using var tex = await wait.Task.WaitAsync(TimeSpan.FromSeconds(10));
            lock (_gate) _cap!.SavePng(tex, path);
            Program.Log($"vrshot saved {path} crop={_crop}");
            lock (_gate) if (_overlay == null) StopCapture();
        }
        catch (Exception e) { Program.Log("vrshot error: " + e); }
    }

    /// <summary>確認用: 手首のチップの絵を PNG に保存する。</summary>
    public void SaveChipPng(string path)
    {
        var t = new DateTime(2026, 12, 15, 21, 45, 0);
        using var a = VrArt.Chip("【テスト】とても長い動画のタイトルがここに入ります。省略されるか確認", "ABC123 ・ 3人 ・ みんなとそろっています", "ok", false, false, t);
        using var b = VrArt.Chip("作業用BGM", "ABC123 ・ 3人 ・ みんなとそろっています", "ok", false, true, t);
        using var c = VrArt.Chip("Sync Overlay", "部屋に入っていません", "idle", true, false, t);
        using var all = new Bitmap(a.Width, a.Height * 3 + 20);
        using (var g = Graphics.FromImage(all))
        {
            g.Clear(Color.FromArgb(0x50, 0x50, 0x50));
            g.DrawImage(a, 0, 0); g.DrawImage(b, 0, a.Height + 10); g.DrawImage(c, 0, a.Height * 2 + 20);
        }
        all.Save(path);
    }

    private static ID3D11Texture2D CopyRegion(WindowCapture cap, ID3D11Texture2D src, Rectangle crop)
    {
        var d = src.Description;
        var w = (uint)Math.Clamp(crop.Width, 1, (int)d.Width - crop.X);
        var h = (uint)Math.Clamp(crop.Height, 1, (int)d.Height - crop.Y);
        var dst = cap.Device.CreateTexture2D(new Texture2DDescription(d.Format, w, h, 1, 1));
        lock (cap.ContextLock)
            cap.Context.CopySubresourceRegion(dst, 0, 0, 0, 0, src, 0,
                new Vortice.Mathematics.Box(crop.X, crop.Y, 0, crop.X + (int)w, crop.Y + (int)h, 1));
        return dst;
    }

    // ---- 補助 ----

    /// <summary>キャプチャ画像の中で、ウィンドウの中身(タイトルバーと枠を除く)がある範囲。</summary>
    private void UpdateCrop()
    {
        if (!_form.IsHandleCreated || _form.WindowState == FormWindowState.Minimized) return;
        if (DwmGetWindowAttribute(_form.Handle, DWMWA_EXTENDED_FRAME_BOUNDS, out var frame, Marshal.SizeOf<RECT>()) != 0) return;
        var origin = new POINT();
        if (!ClientToScreen(_form.Handle, ref origin)) return;
        if (!GetClientRect(_form.Handle, out var client)) return;
        var crop = new Rectangle(origin.X - frame.Left, origin.Y - frame.Top, client.Right, client.Bottom);
        crop.Intersect(new Rectangle(0, 0, frame.Right - frame.Left, frame.Bottom - frame.Top));
        lock (_gate) _crop = crop;
    }

    private static bool IsSteamVrRunning()
    {
        var ps = Process.GetProcessesByName("vrserver");
        foreach (var p in ps) p.Dispose();
        return ps.Length > 0;
    }

    private void Status(string state, string message)
    {
        var json = JsonSerializer.Serialize(new { state, message });
        if (json == _lastStatus) return;
        _lastStatus = json;
        Program.Log("VR status " + state);
        _ = Run($"window.app?.vrStatus?.({json})");
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_gate) { _shotWait = null; }
        StopVr();
        lock (_gate) StopCapture();
    }

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref POINT p);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT r);
}
