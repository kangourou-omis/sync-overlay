using System.Numerics;
using System.Runtime.InteropServices;
using Valve.VR;

namespace SyncOverlay;

/// <summary>1本の手(コントローラー)のその瞬間の状態。</summary>
internal struct HandState
{
    public bool Valid;
    public HmdMatrix34_t Pose;   // 手の先(ポインターの根元)
    public Vector3 Origin, Dir;  // 光線
    public bool Click, Grab;
    public Vector2 Stick;
}

/// <summary>SteamVR Input(ボタン割り当てはユーザーが SteamVR の設定で変えられる)。</summary>
internal sealed class VrInput
{
    private ulong _set, _click, _grab, _scroll, _poseL, _poseR, _haptic, _left, _right;
    private readonly VRActiveActionSet_t[] _sets = new VRActiveActionSet_t[1];

    /// <summary>exe に埋め込んだ VR の設定ファイルをデータフォルダへ書き出し、actions.json の場所を返す</summary>
    private static string WriteManifests()
    {
        var dir = Path.Combine(Program.DataRoot, "vr");
        Directory.CreateDirectory(dir);
        var asm = typeof(VrInput).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Where((n) => n.StartsWith("vr.")))
        {
            using var s = asm.GetManifestResourceStream(name)!;
            using var ms = new MemoryStream(); s.CopyTo(ms);
            var file = Path.Combine(dir, name[3..]);
            var bytes = ms.ToArray();
            try { if (!File.Exists(file) || !File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes)) File.WriteAllBytes(file, bytes); }
            catch (IOException) { /* 別のプロフィールが同時に書いていても、中身は同じ */ }
        }
        return Path.Combine(dir, "actions.json");
    }

    public static VrInput? TryCreate()
    {
        var path = WriteManifests();
        var e = OpenVR.Input.SetActionManifestPath(path);
        if (e != EVRInputError.None) { Program.Log("SetActionManifestPath error: " + e); return null; }
        var i = new VrInput();
        OpenVR.Input.GetActionSetHandle("/actions/main", ref i._set);
        OpenVR.Input.GetActionHandle("/actions/main/in/click", ref i._click);
        OpenVR.Input.GetActionHandle("/actions/main/in/grab", ref i._grab);
        OpenVR.Input.GetActionHandle("/actions/main/in/scroll", ref i._scroll);
        OpenVR.Input.GetActionHandle("/actions/main/in/pose_left", ref i._poseL);
        OpenVR.Input.GetActionHandle("/actions/main/in/pose_right", ref i._poseR);
        OpenVR.Input.GetActionHandle("/actions/main/out/haptic", ref i._haptic);
        OpenVR.Input.GetInputSourceHandle("/user/hand/left", ref i._left);
        OpenVR.Input.GetInputSourceHandle("/user/hand/right", ref i._right);
        i._sets[0] = new VRActiveActionSet_t { ulActionSet = i._set };
        return i;
    }

    public void Update(ref HandState left, ref HandState right)
    {
        OpenVR.Input.UpdateActionState(_sets, (uint)Marshal.SizeOf<VRActiveActionSet_t>());
        Read(_poseL, _left, ref left);
        Read(_poseR, _right, ref right);
    }

    private void Read(ulong pose, ulong hand, ref HandState h)
    {
        var p = new InputPoseActionData_t();
        OpenVR.Input.GetPoseActionDataRelativeToNow(pose, ETrackingUniverseOrigin.TrackingUniverseStanding, 0f,
            ref p, (uint)Marshal.SizeOf<InputPoseActionData_t>(), 0);
        h.Valid = p.bActive && p.pose.bPoseIsValid;
        if (h.Valid)
        {
            h.Pose = p.pose.mDeviceToAbsoluteTracking;
            h.Origin = VrMath.Pos(h.Pose);
            h.Dir = Vector3.Normalize(-VrMath.AxisZ(h.Pose));
        }
        h.Click = Digital(_click, hand);
        h.Grab = Digital(_grab, hand);
        var a = new InputAnalogActionData_t();
        OpenVR.Input.GetAnalogActionData(_scroll, ref a, (uint)Marshal.SizeOf<InputAnalogActionData_t>(), hand);
        h.Stick = a.bActive ? new Vector2(a.x, a.y) : Vector2.Zero;
    }

    private static bool Digital(ulong action, ulong hand)
    {
        var d = new InputDigitalActionData_t();
        OpenVR.Input.GetDigitalActionData(action, ref d, (uint)Marshal.SizeOf<InputDigitalActionData_t>(), hand);
        return d.bActive && d.bState;
    }

    public void Buzz(bool right, float seconds = 0.02f, float amp = 0.25f) =>
        OpenVR.Input.TriggerHapticVibrationAction(_haptic, 0, seconds, 160, amp, right ? _right : _left);

    public ulong LeftHandSource => _left;
}
