using System.Numerics;
using Valve.VR;

namespace SyncOverlay;

/// <summary>OpenVR の 3x4 行列(回転+移動)まわりの計算。</summary>
internal static class VrMath
{
    public static readonly HmdMatrix34_t Identity = new() { m0 = 1, m5 = 1, m10 = 1 };

    public static Vector3 Pos(in HmdMatrix34_t m) => new(m.m3, m.m7, m.m11);
    public static Vector3 AxisX(in HmdMatrix34_t m) => new(m.m0, m.m4, m.m8);
    public static Vector3 AxisY(in HmdMatrix34_t m) => new(m.m1, m.m5, m.m9);
    public static Vector3 AxisZ(in HmdMatrix34_t m) => new(m.m2, m.m6, m.m10);

    public static HmdMatrix34_t Mul(in HmdMatrix34_t a, in HmdMatrix34_t b) => new()
    {
        m0 = a.m0 * b.m0 + a.m1 * b.m4 + a.m2 * b.m8,
        m1 = a.m0 * b.m1 + a.m1 * b.m5 + a.m2 * b.m9,
        m2 = a.m0 * b.m2 + a.m1 * b.m6 + a.m2 * b.m10,
        m3 = a.m0 * b.m3 + a.m1 * b.m7 + a.m2 * b.m11 + a.m3,
        m4 = a.m4 * b.m0 + a.m5 * b.m4 + a.m6 * b.m8,
        m5 = a.m4 * b.m1 + a.m5 * b.m5 + a.m6 * b.m9,
        m6 = a.m4 * b.m2 + a.m5 * b.m6 + a.m6 * b.m10,
        m7 = a.m4 * b.m3 + a.m5 * b.m7 + a.m6 * b.m11 + a.m7,
        m8 = a.m8 * b.m0 + a.m9 * b.m4 + a.m10 * b.m8,
        m9 = a.m8 * b.m1 + a.m9 * b.m5 + a.m10 * b.m9,
        m10 = a.m8 * b.m2 + a.m9 * b.m6 + a.m10 * b.m10,
        m11 = a.m8 * b.m3 + a.m9 * b.m7 + a.m10 * b.m11 + a.m11,
    };

    /// <summary>回転+移動だけの行列の逆行列。</summary>
    public static HmdMatrix34_t InvRigid(in HmdMatrix34_t m)
    {
        var r = new HmdMatrix34_t
        {
            m0 = m.m0, m1 = m.m4, m2 = m.m8,
            m4 = m.m1, m5 = m.m5, m6 = m.m9,
            m8 = m.m2, m9 = m.m6, m10 = m.m10,
        };
        r.m3 = -(r.m0 * m.m3 + r.m1 * m.m7 + r.m2 * m.m11);
        r.m7 = -(r.m4 * m.m3 + r.m5 * m.m7 + r.m6 * m.m11);
        r.m11 = -(r.m8 * m.m3 + r.m9 * m.m7 + r.m10 * m.m11);
        return r;
    }

    public static HmdMatrix34_t WithPos(HmdMatrix34_t m, Vector3 p) { m.m3 = p.X; m.m7 = p.Y; m.m11 = p.Z; return m; }

    /// <summary>X軸まわりに回し、移動する行列(手首のチップ用)。</summary>
    public static HmdMatrix34_t RotX(float deg, Vector3 p)
    {
        var a = deg * MathF.PI / 180f;
        float c = MathF.Cos(a), s = MathF.Sin(a);
        return new HmdMatrix34_t { m0 = 1, m5 = c, m6 = -s, m9 = s, m10 = c, m3 = p.X, m7 = p.Y, m11 = p.Z };
    }

    /// <summary>
    /// 光線(手の先から正面へ)と板の当たり判定。板は行列 m の中心にあり、横幅 width・縦横比 aspect(高さ/幅)。
    /// 当たったら u(左0→右1)・v(上0→下1)と距離を返す。
    /// </summary>
    public static bool Hit(in HmdMatrix34_t m, float width, float aspect, Vector3 origin, Vector3 dir,
        out float u, out float v, out float dist, out Vector3 point)
    {
        u = v = dist = 0; point = default;
        var n = AxisZ(m);
        var denom = Vector3.Dot(dir, n);
        if (MathF.Abs(denom) < 1e-5f) return false;
        var c = Pos(m);
        var t = Vector3.Dot(c - origin, n) / denom;
        if (t <= 0 || t > 20) return false;
        point = origin + dir * t;
        var d = point - c;
        var height = width * aspect;
        u = Vector3.Dot(d, AxisX(m)) / width + 0.5f;
        v = 0.5f - Vector3.Dot(d, AxisY(m)) / height;
        dist = t;
        return u is >= 0 and <= 1 && v is >= 0 and <= 1;
    }
}
