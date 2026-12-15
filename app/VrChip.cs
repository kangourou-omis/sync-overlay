using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Numerics;
using Valve.VR;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace SyncOverlay;

/// <summary>小さな画像のオーバーレイ(手首のチップ・ポインターの点)。</summary>
internal sealed class RawOverlay : IDisposable
{
    public ulong Handle;
    public float Width;
    public float Aspect = 1; // 高さ/幅
    private ID3D11Texture2D? _tex;
    private int _tw, _th;

    public RawOverlay(string key, string name, float width, uint sortOrder)
    {
        var e = OpenVR.Overlay.CreateOverlay(key, name, ref Handle);
        if (e != EVROverlayError.None) throw new InvalidOperationException("CreateOverlay " + key + ": " + e);
        Width = width;
        OpenVR.Overlay.SetOverlayWidthInMeters(Handle, width);
        OpenVR.Overlay.SetOverlaySortOrder(Handle, sortOrder);
    }

    public void SetWidth(float w) { Width = w; OpenVR.Overlay.SetOverlayWidthInMeters(Handle, w); }

    /// <summary>
    /// 絵を差し替える。cap(GPU)があればテクスチャを書き換えて送る(SetOverlayRaw は差し替えのたびに一瞬消えてちらつくため)。
    /// </summary>
    public void SetImage(Bitmap bmp, WindowCapture? cap)
    {
        if (cap == null) { SetImage(bmp); return; }
        Aspect = (float)bmp.Height / bmp.Width;
        var bits = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            lock (cap.ContextLock)
            {
                if (_tex == null || _tw != bmp.Width || _th != bmp.Height)
                {
                    _tex?.Dispose();
                    _tw = bmp.Width; _th = bmp.Height;
                    _tex = cap.Device.CreateTexture2D(new Texture2DDescription(
                        Format.B8G8R8A8_UNorm, (uint)_tw, (uint)_th, 1, 1,
                        BindFlags.ShaderResource | BindFlags.RenderTarget,
                        ResourceUsage.Default, CpuAccessFlags.None, 1, 0, ResourceOptionFlags.Shared));
                }
                cap.Context.UpdateSubresource(_tex, 0, null, bits.Scan0, (uint)bits.Stride, 0);
                cap.Context.Flush();
            }
        }
        finally { bmp.UnlockBits(bits); }
        var t = new Texture_t { handle = _tex!.NativePointer, eType = ETextureType.DirectX, eColorSpace = EColorSpace.Auto };
        var e = OpenVR.Overlay.SetOverlayTexture(Handle, ref t);
        if (e != EVROverlayError.None) Program.Log("SetOverlayTexture(raw) error: " + e);
    }

    public unsafe void SetImage(Bitmap bmp)
    {
        Aspect = (float)bmp.Height / bmp.Width;
        var bits = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            // GDI+ は BGRA、OpenVR は RGBA
            var buf = new byte[bmp.Width * bmp.Height * 4];
            fixed (byte* dst = buf)
            {
                for (var y = 0; y < bmp.Height; y++)
                {
                    var row = (byte*)bits.Scan0 + y * bits.Stride;
                    var o = dst + y * bmp.Width * 4;
                    for (var x = 0; x < bmp.Width; x++)
                    {
                        o[x * 4] = row[x * 4 + 2];
                        o[x * 4 + 1] = row[x * 4 + 1];
                        o[x * 4 + 2] = row[x * 4];
                        o[x * 4 + 3] = row[x * 4 + 3];
                    }
                }
                OpenVR.Overlay.SetOverlayRaw(Handle, (IntPtr)dst, (uint)bmp.Width, (uint)bmp.Height, 4);
            }
        }
        finally { bmp.UnlockBits(bits); }
    }

    public void Show(bool v) { if (v) OpenVR.Overlay.ShowOverlay(Handle); else OpenVR.Overlay.HideOverlay(Handle); }

    public void SetAbsolute(HmdMatrix34_t m) =>
        OpenVR.Overlay.SetOverlayTransformAbsolute(Handle, ETrackingUniverseOrigin.TrackingUniverseStanding, ref m);

    public void SetDeviceRelative(uint device, HmdMatrix34_t m) =>
        OpenVR.Overlay.SetOverlayTransformTrackedDeviceRelative(Handle, device, ref m);

    public void Dispose()
    {
        try { if (Handle != 0) OpenVR.Overlay?.DestroyOverlay(Handle); } catch { /* SteamVR 終了済み */ }
        Handle = 0;
        _tex?.Dispose(); _tex = null;
    }
}

/// <summary>手首のチップとポインターの点の絵を描く。</summary>
internal static class VrArt
{
    private static readonly Color Navy = Color.FromArgb(240, 0x1B, 0x1F, 0x3A);
    private static readonly Color Lilac = Color.FromArgb(0xC9, 0xBC, 0xFF);
    private static readonly Color Muted = Color.FromArgb(0xA9, 0xAE, 0xD6);

    public static Bitmap Chip(string title, string sub, string lamp, bool open)
    {
        const int W = 512, H = 128;
        var bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);
        using (var path = Round(new RectangleF(2, 2, W - 4, H - 4), 28))
        {
            using var bg = new SolidBrush(Navy);
            g.FillPath(bg, path);
            using var pen = new Pen(Color.FromArgb(open ? 200 : 90, Lilac), 3);
            g.DrawPath(pen, path);
        }
        var lampColor = lamp switch
        {
            "ok" => Color.FromArgb(0x8F, 0xE3, 0xC8),
            "adj" => Color.FromArgb(0xFF, 0xD2, 0x7A),
            "lost" => Color.FromArgb(0xFF, 0x9D, 0xB0),
            _ => Muted,
        };
        using (var lb = new SolidBrush(lampColor)) g.FillEllipse(lb, 28, 34, 20, 20);

        // 右端: 開く/閉じる
        using (var btn = Round(new RectangleF(W - 118, 30, 96, 68), 20))
        {
            using var b = new SolidBrush(open ? Color.FromArgb(60, Lilac) : Lilac);
            g.FillPath(b, btn);
        }
        using var fBtn = new Font("Yu Gothic UI", 20, FontStyle.Bold, GraphicsUnit.Pixel);
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using (var tb = new SolidBrush(open ? Lilac : Color.FromArgb(0x14, 0x17, 0x33)))
            g.DrawString(open ? "閉じる" : "開く", fBtn, tb, new RectangleF(W - 118, 30, 96, 68), center);

        using var ell = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter };
        using var fTitle = new Font("Yu Gothic UI", 28, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fSub = new Font("Yu Gothic UI", 21, FontStyle.Regular, GraphicsUnit.Pixel);
        using (var tb = new SolidBrush(Color.FromArgb(0xEE, 0xF0, 0xFF))) g.DrawString(title, fTitle, tb, new RectangleF(60, 22, W - 196, 40), ell);
        using (var sb = new SolidBrush(Muted)) g.DrawString(sub, fSub, sb, new RectangleF(28, 72, W - 164, 32), ell);
        return bmp;
    }

    public static Bitmap Cursor()
    {
        var bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        using (var b = new SolidBrush(Color.FromArgb(230, 255, 255, 255))) g.FillEllipse(b, 8, 8, 48, 48);
        using (var b = new SolidBrush(Lilac)) g.FillEllipse(b, 16, 16, 32, 32);
        return bmp;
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
}
