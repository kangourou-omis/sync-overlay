using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Numerics;
using System.Text;
using Valve.VR;

namespace SyncOverlay;

/// <summary>
/// VR用の自前キーボード(SteamVR のキーボードは打鍵音が大きいため)。
/// ・音は出さず、押したときにコントローラーを小さく震わせる
/// ・英数字と、ローマ字入力のひらがな(漢字への変換はなし)
/// ・開くと、顔の正面の少し下に、こちらへ傾けて置く
/// 絵と入力の処理はこのクラス、VRへの表示は Overlay(RawOverlay)が受け持つ。
/// </summary>
internal sealed class VrKeyboard : IDisposable
{
    public const int W = 1200, H = 520;
    public const float WidthMeters = 0.72f;

    public enum Result { None, Done, Closed }

    private sealed record Key(RectangleF R, string Code, string Label, string? KanaLabel = null);

    private readonly List<Key> _keys = new();
    private readonly RawOverlay? _ov;
    private readonly StringBuilder _text = new();
    private string _romaji = "";
    private string _desc = "";
    private int _hover = -1, _flash = -1;
    private DateTime _flashUntil;

    public bool Kana { get; private set; } = true;
    public bool IsOpen { get; private set; }
    public HmdMatrix34_t Transform { get; private set; } = VrMath.Identity;
    public float Width => WidthMeters;
    public float Aspect => (float)H / W;
    /// <summary>何のための入力か(呼び出し側が使う目印)</summary>
    public object? Tag { get; private set; }

    private readonly Func<WindowCapture?>? _gpu;

    public VrKeyboard(RawOverlay? ov, Func<WindowCapture?>? gpu = null)
    {
        _ov = ov;
        _gpu = gpu;
        BuildLayout();
    }

    // ---- 配置 ----

    private const float Pad = 18, Top = 112, Gap = 8;
    private static readonly float Unit = (W - Pad * 2) / 11f;
    private const float RowH = 74;

    private void BuildLayout()
    {
        void Row(int row, params (string code, string label, float w, string? kana)[] ks)
        {
            var x = Pad;
            var y = Top + row * (RowH + Gap);
            foreach (var (code, label, w, kana) in ks)
            {
                _keys.Add(new Key(new RectangleF(x + Gap / 2, y, Unit * w - Gap, RowH), code, label, kana));
                x += Unit * w;
            }
        }
        (string, string, float, string?) K(string c, string? kana = null) => (c, c, 1, kana);
        (string, string, float, string?) S(string code, string label, float w, string? kana = null) => (code, label, w, kana);

        Row(0, K("1"), K("2"), K("3"), K("4"), K("5"), K("6"), K("7"), K("8"), K("9"), K("0"), S("bs", "⌫", 1));
        Row(1, K("q"), K("w"), K("e"), K("r"), K("t"), K("y"), K("u"), K("i"), K("o"), K("p"), S("-", "-", 1, "ー"));
        Row(2, K("a"), K("s"), K("d"), K("f"), K("g"), K("h"), K("j"), K("k"), K("l"), S("enter", "決定", 2));
        Row(3, K("z"), K("x"), K("c"), K("v"), K("b"), K("n"), K("m"), K(",", "、"), K(".", "。"), K("?", "？"), K("!", "！"));
        Row(4, S("mode", "", 2), S(" ", "スペース", 5), S("clear", "全部消す", 2), S("close", "閉じる", 2));
    }

    // ---- 開く/閉じる ----

    /// <summary>キーボードを開く。今の文字を引き継ぎ、顔の正面の少し下に置く。</summary>
    public void Open(string text, string desc, object? tag)
    {
        _text.Clear().Append(text);
        _romaji = "";
        _desc = desc;
        _hover = -1;
        Tag = tag;
        IsOpen = true;
        Place();
        Redraw();
        StartAnim(true);
    }

    public void Close()
    {
        if (!IsOpen) return;
        IsOpen = false;
        Tag = null;
        StartAnim(false);
    }

    // ---- 開く/閉じるの動き: 下からふわっと浮き上がる/沈みながら消える ----
    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    private (bool open, double t0, double dur)? _anim;
    public bool Animating => _anim != null;

    private void StartAnim(bool open)
    {
        if (_ov == null) return;
        _anim = (open, Clock.Elapsed.TotalSeconds, open ? 0.25 : 0.22);
        if (open) { Look(0f); _ov.Show(true); }
    }

    /// <summary>入力のループから毎フレーム呼ぶ</summary>
    public void StepAnim()
    {
        if (_anim is not { } a || _ov == null) return;
        var t = (float)Math.Clamp((Clock.Elapsed.TotalSeconds - a.t0) / a.dur, 0, 1);
        // k: 0=消えて少し下 / 1=いつもの場所
        var k = a.open ? 1 - MathF.Pow(1 - t, 3) : 1 - t * t;
        Look(k);
        if (t >= 1)
        {
            _anim = null;
            if (!a.open) { _ov.Show(false); Look(1f); }
        }
    }

    private void Look(float k)
    {
        if (_ov == null) return;
        _ov.SetAlpha(k);
        _ov.SetWidth(WidthMeters * (0.96f + 0.04f * k));
        // 板の面に沿って 4cm 下(手前の下)から上がってくる
        var down = Vector3.Normalize(VrMath.AxisY(Transform)) * (-0.04f * (1 - k));
        _ov.SetAbsolute(VrMath.WithPos(Transform, VrMath.Pos(Transform) + down));
    }

    // 頭(水平にした向き)から見たキーボードの置き場所。つかんで動かすと更新し、次に開いたときもそこに出す。
    // 既定: 顔の正面 0.6m・0.35m 下。手前の縁を下げ、板の面がこちらを向くよう傾ける
    private HmdMatrix34_t _rel = VrMath.RotX(-35, new Vector3(0, -0.35f, -0.6f));

    private static bool HeadFrame(out HmdMatrix34_t frame)
    {
        frame = VrMath.Identity;
        if (!VrOverlay.HeadPose(out var m)) return false;
        float fx = -m.m2, fz = -m.m10;
        var len = MathF.Sqrt(fx * fx + fz * fz);
        if (len < 1e-3f) { fx = 0; fz = -1; } else { fx /= len; fz /= len; }
        frame = new HmdMatrix34_t { m0 = -fz, m2 = -fx, m5 = 1, m8 = fx, m10 = -fz, m3 = m.m3, m7 = m.m7, m11 = m.m11 };
        return true;
    }

    private void Place()
    {
        if (HeadFrame(out var f)) SetTransform(VrMath.Mul(f, _rel));
        else SetTransform(VrMath.Mul(VrMath.WithPos(VrMath.Identity, new Vector3(0, 1.5f, 0)), _rel));
        _ov?.SetWidth(WidthMeters);
    }

    /// <summary>つかんで動かしている間の置き場所</summary>
    public void SetTransform(HmdMatrix34_t m)
    {
        Transform = m;
        _ov?.SetAbsolute(m);
    }

    /// <summary>離したとき: 今の場所を頭からの位置として覚える</summary>
    public void RememberPlacement()
    {
        if (HeadFrame(out var f)) _rel = VrMath.Mul(VrMath.InvRigid(f), Transform);
    }

    // ---- 指す/押す ----

    /// <summary>指している場所(u,v は 0〜1)。なければ null。見た目が変わったら描き直す。</summary>
    public void Hover(Vector2? uv)
    {
        var k = uv is { } p ? KeyAt(p) : -1;
        var flashEnded = _flash >= 0 && DateTime.Now > _flashUntil;
        if (flashEnded) _flash = -1;
        if (k == _hover && !flashEnded) return;
        _hover = k;
        Redraw();
    }

    /// <summary>押した。Done なら Text に確定した文字が入っている。</summary>
    public Result Press(Vector2 uv)
    {
        var i = KeyAt(uv);
        if (i < 0) return Result.None;
        _flash = i;
        _flashUntil = DateTime.Now.AddMilliseconds(120);
        var key = _keys[i];
        var r = Result.None;
        switch (key.Code)
        {
            case "bs":
                if (_romaji.Length > 0) _romaji = _romaji[..^1];
                else if (_text.Length > 0) _text.Length -= char.IsLowSurrogate(_text[^1]) && _text.Length > 1 ? 2 : 1;
                break;
            case "clear": _text.Clear(); _romaji = ""; break;
            case "mode": Flush(); Kana = !Kana; break;
            case "close": Close(); r = Result.Closed; break;
            case "enter": Flush(); IsOpen = false; _ov?.Show(false); r = Result.Done; break;
            default:
                var c = key.Code;
                if (Kana && c.Length == 1 && char.IsAsciiLetterLower(c[0])) { _romaji += c; Convert(); }
                else { Flush(); _text.Append(Kana && key.KanaLabel != null ? key.KanaLabel : c); }
                break;
        }
        if (IsOpen) Redraw();
        return r;
    }

    public string Text => _text.ToString();

    private int KeyAt(Vector2 uv)
    {
        var x = uv.X * W; var y = uv.Y * H;
        for (var i = 0; i < _keys.Count; i++)
        {
            var r = _keys[i].R;
            // 隙間も近いキーに含める(押し損じを減らす)
            if (x >= r.Left - Gap / 2 && x < r.Right + Gap / 2 && y >= r.Top - Gap / 2 && y < r.Bottom + Gap / 2) return i;
        }
        return -1;
    }

    // ---- ローマ字 → ひらがな ----

    private static readonly Dictionary<string, string> Table = BuildTable();

    private static Dictionary<string, string> BuildTable()
    {
        var t = new Dictionary<string, string>();
        void Set(string cons, string kana) // kana は あいうえお の順に5文字(使わないところは・)
        {
            var v = "aiueo";
            for (var i = 0; i < 5; i++) if (kana[i] != '・') t[cons + v[i]] = kana[i].ToString();
        }
        Set("", "あいうえお");
        Set("k", "かきくけこ"); Set("g", "がぎぐげご");
        Set("s", "さしすせそ"); Set("z", "ざじずぜぞ");
        Set("t", "たちつてと"); Set("d", "だぢづでど");
        Set("n", "なにぬねの"); Set("h", "はひふへほ");
        Set("b", "ばびぶべぼ"); Set("p", "ぱぴぷぺぽ");
        Set("m", "まみむめも"); Set("y", "や・ゆ・よ");
        Set("r", "らりるれろ"); Set("w", "わ・・・を");
        Set("x", "ぁぃぅぇぉ"); Set("l", "ぁぃぅぇぉ");
        Set("c", "か・く・こ"); Set("q", "・・く・・");
        t["shi"] = "し"; t["chi"] = "ち"; t["tsu"] = "つ"; t["fu"] = "ふ"; t["ji"] = "じ";
        t["wi"] = "うぃ"; t["we"] = "うぇ"; t["ye"] = "いぇ";
        t["fa"] = "ふぁ"; t["fi"] = "ふぃ"; t["fe"] = "ふぇ"; t["fo"] = "ふぉ";
        t["va"] = "ゔぁ"; t["vi"] = "ゔぃ"; t["vu"] = "ゔ"; t["ve"] = "ゔぇ"; t["vo"] = "ゔぉ";
        t["thi"] = "てぃ"; t["dhi"] = "でぃ"; t["twu"] = "とぅ"; t["dwu"] = "どぅ";
        t["she"] = "しぇ"; t["je"] = "じぇ"; t["che"] = "ちぇ";
        t["xtu"] = "っ"; t["ltu"] = "っ"; t["xtsu"] = "っ"; t["ltsu"] = "っ";
        t["xya"] = "ゃ"; t["xyu"] = "ゅ"; t["xyo"] = "ょ"; t["lya"] = "ゃ"; t["lyu"] = "ゅ"; t["lyo"] = "ょ";
        t["nn"] = "ん"; t["xn"] = "ん";
        foreach (var (p, k) in new[] { ("ky", "き"), ("gy", "ぎ"), ("sy", "し"), ("sh", "し"), ("zy", "じ"), ("jy", "じ"), ("j", "じ"),
            ("ty", "ち"), ("cy", "ち"), ("ch", "ち"), ("dy", "ぢ"), ("ny", "に"), ("hy", "ひ"), ("by", "び"), ("py", "ぴ"),
            ("my", "み"), ("ry", "り") })
        {
            t.TryAdd(p + "a", k + "ゃ"); t.TryAdd(p + "u", k + "ゅ"); t.TryAdd(p + "o", k + "ょ"); t.TryAdd(p + "e", k + "ぇ");
        }
        return t;
    }

    private static bool IsPrefix(string s) => Table.Keys.Any(k => k.StartsWith(s, StringComparison.Ordinal));

    /// <summary>たまったローマ字を、ひらがなにできるところまで変える。</summary>
    private void Convert()
    {
        while (_romaji.Length > 0)
        {
            if (Table.TryGetValue(_romaji, out var kana)) { _text.Append(kana); _romaji = ""; return; }
            // 同じ子音が2つ続く → っ (nn は ん)
            if (_romaji.Length >= 2 && _romaji[0] == _romaji[1] && _romaji[0] != 'n' && !"aiueo".Contains(_romaji[0]))
            { _text.Append('っ'); _romaji = _romaji[1..]; continue; }
            // n のあとに母音・y・n 以外 → ん
            if (_romaji.Length >= 2 && _romaji[0] == 'n' && !"aiueoyn".Contains(_romaji[1]))
            { _text.Append('ん'); _romaji = _romaji[1..]; continue; }
            if (IsPrefix(_romaji)) return; // まだ途中
            // どれにもならない: 先頭の1文字はそのまま
            _text.Append(_romaji[0]); _romaji = _romaji[1..];
        }
    }

    /// <summary>途中のローマ字を確定する(n は ん、それ以外はそのまま)。</summary>
    private void Flush()
    {
        if (_romaji.Length == 0) return;
        _text.Append(_romaji == "n" ? "ん" : _romaji);
        _romaji = "";
    }

    // ---- 絵 ----

    private static readonly Color Navy = Color.FromArgb(245, 0x1B, 0x1F, 0x3A);
    private static readonly Color Deep = Color.FromArgb(0x14, 0x17, 0x33);
    private static readonly Color KeyBg = Color.FromArgb(0x2A, 0x2F, 0x55);
    private static readonly Color Lilac = Color.FromArgb(0xC9, 0xBC, 0xFF);
    private static readonly Color Mint = Color.FromArgb(0x8F, 0xE3, 0xC8);
    private static readonly Color Pink = Color.FromArgb(0xFF, 0x9D, 0xB0);
    private static readonly Color Ink = Color.FromArgb(0xEE, 0xF0, 0xFF);
    private static readonly Color Muted = Color.FromArgb(0xA9, 0xAE, 0xD6);

    private void Redraw()
    {
        if (_ov == null) return;
        using var bmp = Draw();
        _ov.SetImage(bmp, _gpu?.Invoke());
    }

    public Bitmap Draw()
    {
        var bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);
        using (var path = Round(new RectangleF(2, 2, W - 4, H - 4), 34))
        {
            using var bg = new SolidBrush(Navy);
            g.FillPath(bg, path);
            using var pen = new Pen(Color.FromArgb(110, Lilac), 3);
            g.DrawPath(pen, path);
        }

        // 入力中の文字
        var box = new RectangleF(Pad + Gap / 2, 22, W - Pad * 2 - Gap, 74);
        using (var p = Round(box, 18)) { using var b = new SolidBrush(Deep); g.FillPath(b, p); }
        using var fText = new Font("Yu Gothic UI", 36, FontStyle.Regular, GraphicsUnit.Pixel);
        // 入力欄の右端に今の入力方法
        using (var fTag = new Font("Yu Gothic UI", 24, FontStyle.Bold, GraphicsUnit.Pixel))
        {
            var tag = new RectangleF(box.Right - 96, box.Y + 16, 80, box.Height - 32);
            using (var p = Round(tag, 12)) { using var b = new SolidBrush(Color.FromArgb(50, Lilac)); g.FillPath(b, p); }
            using var tb = new SolidBrush(Lilac);
            using var c = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(Kana ? "かな" : "ABC", fTag, tb, tag, c);
        }
        var inner = RectangleF.Inflate(new RectangleF(box.X, box.Y, box.Width - 100, box.Height), -22, 0);
        using var left = new StringFormat(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.None };
        var text = _text.ToString();
        if (text.Length == 0 && _romaji.Length == 0)
        {
            using var mb = new SolidBrush(Muted);
            g.DrawString(_desc.Length > 0 ? _desc : "入力してください", fText, mb, inner, left);
        }
        else
        {
            // 長いときは末尾が見えるように前を省く
            var shown = text;
            while (shown.Length > 1 && g.MeasureString(shown + _romaji + "  ", fText).Width > inner.Width) shown = shown[1..];
            if (shown.Length < text.Length) shown = "…" + shown[Math.Min(1, shown.Length)..];
            using var tb = new SolidBrush(Ink);
            g.DrawString(shown, fText, tb, inner, left);
            var w = shown.Length > 0 ? MeasureTight(g, shown, fText) : 0;
            if (_romaji.Length > 0)
            {
                using var rb = new SolidBrush(Lilac);
                var rr = new RectangleF(inner.X + w, inner.Y, inner.Width - w, inner.Height);
                g.DrawString(_romaji, fText, rb, rr, left);
                var rw = MeasureTight(g, _romaji, fText);
                using var ul = new Pen(Lilac, 2);
                g.DrawLine(ul, rr.X + 4, box.Bottom - 18, rr.X + rw, box.Bottom - 18);
                w += rw;
            }
            using var caret = new SolidBrush(Mint);
            g.FillRectangle(caret, inner.X + w + 6, box.Y + 16, 3, box.Height - 32);
        }

        using var fKey = new Font("Yu Gothic UI", 34, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fSmall = new Font("Yu Gothic UI", 26, FontStyle.Bold, GraphicsUnit.Pixel);
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        for (var i = 0; i < _keys.Count; i++)
        {
            var k = _keys[i];
            var special = k.Code is "bs" or "enter" or "mode" or "clear" or "close" or " ";
            Color bg = k.Code == "enter" ? Mint : KeyBg;
            Color fg = k.Code == "enter" ? Deep : k.Code == "close" ? Pink : Ink;
            if (i == _flash && k.Code != "mode") bg = Color.FromArgb(0xFF, 0xD2, 0x7A);
            else if (i == _hover) bg = k.Code == "enter" ? Color.White : Color.FromArgb(0x4A, 0x50, 0x88);
            if (i == _flash) fg = Deep;
            using (var p = Round(k.R, 14)) { using var b = new SolidBrush(bg); g.FillPath(b, p); }
            if (k.Code == "mode") { DrawModeKey(g, k.R, fSmall); continue; }
            var label = Kana && k.KanaLabel != null ? k.KanaLabel : k.Label;
            using var tb = new SolidBrush(fg);
            g.DrawString(label, special ? fSmall : fKey, tb, k.R, center);
        }
        return bmp;
    }

    /// <summary>かな/ABC の切り替えキー: 両方を並べ、今の入力方法の方だけ色付きにする</summary>
    private void DrawModeKey(Graphics g, RectangleF r, Font f)
    {
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        var half = (r.Width - 18) / 2;
        var left = new RectangleF(r.X + 6, r.Y + 8, half, r.Height - 16);
        var right = new RectangleF(left.Right + 6, left.Y, half, left.Height);
        foreach (var (rr, label, on) in new[] { (left, "かな", Kana), (right, "ABC", !Kana) })
        {
            if (on) { using var p = Round(rr, 11); using var b = new SolidBrush(Lilac); g.FillPath(b, p); }
            using var tb = new SolidBrush(on ? Deep : Muted);
            g.DrawString(label, f, tb, rr, center);
        }
    }

    private static float MeasureTight(Graphics g, string s, Font f)
    {
        using var sf = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.MeasureTrailingSpaces };
        return g.MeasureString(s, f, int.MaxValue, sf).Width;
    }

    private static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        var d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public void Dispose() => _ov?.Dispose();

    // ---- 確認用(VRなしで絵と入力を試す) ----

    public static void SelfTest(string pngPath)
    {
        var kb = new VrKeyboard(null);
        string Type(string keys)
        {
            kb._text.Clear(); kb._romaji = ""; kb.Kana = true;
            foreach (var ch in keys) kb.Press(kb.UvOf(ch == ' ' ? " " : ch.ToString()));
            kb.Flush();
            return kb.Text;
        }
        var cases = new[] { ("rofi", "ろふぃ"), ("kanntannna", "かんたんな"), ("gakkou", "がっこう"), ("shinkansen", "しんかんせん"),
            ("kyouha", "きょうは"), ("onnna", "おんな"), ("tyotto", "ちょっと"), ("min", "みん"), ("bgm", "bgm") };
        foreach (var (input, want) in cases)
        {
            var got = Type(input);
            Program.Log($"KBTEST {(got == want ? "OK  " : "FAIL")} {input} -> {got} (want {want})");
        }
        // 絵: 途中のローマ字が見える状態
        kb._text.Clear().Append("みりぷろ ");
        kb._romaji = "ky";
        kb._hover = kb._keys.FindIndex(k => k.Code == "enter");
        using var bmp = kb.Draw();
        bmp.Save(pngPath);
    }

    private Vector2 UvOf(string code)
    {
        var k = _keys.First(k => k.Code == code);
        return new Vector2((k.R.X + k.R.Width / 2) / W, (k.R.Y + k.R.Height / 2) / H);
    }
}
