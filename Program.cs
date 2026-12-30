using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using Valve.VR;

namespace RealOverlay;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // A second instance would fight over the same overlay keys and every
        // call on the adopted handles fails with RequestFailed.
        using var mutex = new Mutex(true, "RealOverlay.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("RealOverlay は既に起動しています。既存のウインドウを使ってください。",
                "RealOverlay", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            MainWindow.Log($"unhandled exception: {e.ExceptionObject}");
        var app = new Application();
        app.DispatcherUnhandledException += (_, e) =>
            MainWindow.Log($"thread exception: {e.Exception}");
        app.Run(new MainWindow());
    }
}

/// <summary>Simple 3D vector in OpenVR tracking space (X right, Y up, Z toward the viewer / back).</summary>
internal readonly struct Vec3
{
    public readonly double X, Y, Z;
    public Vec3(double x, double y, double z) { X = x; Y = y; Z = z; }
    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator *(Vec3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public Vec3 Normalized()
    {
        double len = Length;
        return len < 1e-9 ? new Vec3(0, 0, 0) : new Vec3(X / len, Y / len, Z / len);
    }
    public static Vec3 Cross(Vec3 a, Vec3 b) => new(
        a.Y * b.Z - a.Z * b.Y,
        a.Z * b.X - a.X * b.Z,
        a.X * b.Y - a.Y * b.X);
}

internal sealed class Settings
{
    public bool Circle { get; set; }
    public double Width { get; set; } = 1.2;
    public double Height { get; set; } = 0.8;
    public int ColorArgb { get; set; } = unchecked((int)0xFF00FF00);
    public double AlphaPercent { get; set; } = 100;
    public double Distance { get; set; } = 1.5;
    public double RightOffset { get; set; }
    public double UpOffset { get; set; }
    public bool Upright { get; set; } = true;
    public bool Placed { get; set; }
    public double PosX { get; set; }
    public double PosY { get; set; } = 1.4;
    public double PosZ { get; set; } = -1.5;
    public double Yaw { get; set; }
    public double Pitch { get; set; }
    public double Roll { get; set; }
    public bool PanelVisible { get; set; } = true;
}

internal sealed partial class MainWindow
{
    private const string OverlayKey = "erish.realoverlay.greenscreen";
    private const string OverlayName = "RealOverlay Green Screen";

    private readonly Settings _settings = LoadSettings();

    private bool _connected;
    private bool _visible;
    private bool _suppress;
    private ulong _handle = OpenVR.k_ulOverlayHandleInvalid;

    // ---------- OpenVR ----------

    private void Connect()
    {
        if (_connected) return;
        try
        {
            var error = EVRInitError.None;
            OpenVR.Init(ref error, EVRApplicationType.VRApplication_Overlay);
            if (error != EVRInitError.None)
            {
                SetStatus($"SteamVR に接続できません: {OpenVR.GetStringForHmdError(error)}\nSteamVR を起動してから「SteamVR 再接続」を押してください。");
                OpenVR.Shutdown();
                return;
            }

            var overlayError = OpenVR.Overlay.CreateOverlay(OverlayKey, OverlayName, ref _handle);
            Log($"CreateOverlay(green) -> {overlayError} handle={_handle}");
            if (overlayError != EVROverlayError.None)
            {
                SetStatus(overlayError == EVROverlayError.KeyInUse
                    ? "同名オーバーレイが残っています。RealOverlay の別インスタンスを閉じるか SteamVR を再起動してください。"
                    : $"オーバーレイを作成できません: {OpenVR.Overlay.GetOverlayErrorNameFromEnum(overlayError)}");
                OpenVR.Shutdown();
                return;
            }

            _connected = true;
            OpenVR.Overlay.SetOverlayFlag(_handle, VROverlayFlags.NoDashboardTab, true);
            // Keep the default sort order so the green screen never draws
            // above the SteamVR dashboard overlay.
            OpenVR.Overlay.SetOverlaySortOrder(_handle, 0);
            ApplyAlpha();
            InitInputActions();
            CreateDashboardOverlayUi();
            if (_settings.Placed)
            {
                ApplyTransform();
                SetStatus("SteamVR 接続済み。前回配置した空間座標に復元しました。「表示する」で表示します。");
            }
            else
            {
                SetStatus("SteamVR 接続済み。HMD を正面に向けて「正面に配置」を押してください。");
            }
            if (_settings.PanelVisible)
                SetSettingsUi(true);
            else
                RedrawUi(force: true);
        }
        catch (DllNotFoundException)
        {
            SetStatus("openvr_api.dll が見つかりません。exe と同じフォルダに配置してください。");
        }
        catch (Exception ex)
        {
            SetStatus($"接続エラー: {ex.Message}");
        }
    }

    private void Disconnect()
    {
        if (!_connected) return;
        DestroyDashboardOverlayUi();
        try
        {
            if (_handle != OpenVR.k_ulOverlayHandleInvalid)
                OpenVR.Overlay.DestroyOverlay(_handle);
        }
        catch { /* SteamVR may already be gone */ }
        _handle = OpenVR.k_ulOverlayHandleInvalid;
        _connected = false;
        _visible = false;
        ToggleButton.Content = "表示する";
        try { OpenVR.Shutdown(); } catch { /* ignore */ }
    }

    private void PollEvents()
    {
        if (!_connected) return;
        try
        {
            var vrEvent = new VREvent_t();
            while (OpenVR.System.PollNextEvent(ref vrEvent, (uint)Marshal.SizeOf<VREvent_t>()))
            {
                if (vrEvent.eventType == (uint)EVREventType.VREvent_Quit)
                {
                    Disconnect();
                    SetStatus("SteamVR が終了しました。再度起動したら「SteamVR 再接続」を押してください。");
                    return;
                }
            }
        }
        catch
        {
            Disconnect();
            SetStatus("SteamVR との接続が切れました。「SteamVR 再接続」を押してください。");
        }
    }

    /// <summary>Uploads a solid-color square, or an ellipse with transparent corners, as the overlay texture.</summary>
    private void ApplyAlpha()
    {
        if (_connected)
            OpenVR.Overlay.SetOverlayAlpha(_handle, (float)(_settings.AlphaPercent / 100.0));
    }

    /// <summary>
    /// Places the overlay in front of the HMD once, then locks it to that absolute
    /// Standing-space transform. It is never parented to the HMD, so head rotation
    /// and movement do not move it.
    /// </summary>
    private void PlaceInFront(bool show)
    {
        if (!_connected)
        {
            Connect();
            if (!_connected) return;
        }
        ReadPlacement();

        var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        OpenVR.System.GetDeviceToAbsoluteTrackingPose(
            ETrackingUniverseOrigin.TrackingUniverseStanding, 0f, poses);
        var hmd = poses[OpenVR.k_unTrackedDeviceIndex_Hmd];
        if (!hmd.bPoseIsValid)
        {
            SetStatus("HMD の姿勢を取得できません。HMD がトラッキングされているか確認してください。");
            return;
        }

        var m = hmd.mDeviceToAbsoluteTracking;
        var right = new Vec3(m.m0, m.m4, m.m8).Normalized();
        var up = new Vec3(m.m1, m.m5, m.m9).Normalized();
        var back = new Vec3(m.m2, m.m6, m.m10).Normalized();
        var hmdPos = new Vec3(m.m3, m.m7, m.m11);

        if (_settings.Upright)
        {
            var forwardH = new Vec3(-back.X, 0, -back.Z);
            if (forwardH.Length < 1e-4) forwardH = new Vec3(0, 0, -1);
            forwardH = forwardH.Normalized();
            back = forwardH * -1;
            right = Vec3.Cross(new Vec3(0, 1, 0), back).Normalized();
            up = Vec3.Cross(back, right).Normalized();
        }

        var forward = back * -1;
        var center = hmdPos
                     + forward * _settings.Distance
                     + right * _settings.RightOffset
                     + up * _settings.UpOffset;

        _settings.PosX = center.X;
        _settings.PosY = center.Y;
        _settings.PosZ = center.Z;
        _settings.Yaw = RadToDeg(Math.Atan2(back.X, back.Z));
        _settings.Pitch = RadToDeg(Math.Asin(Math.Clamp(-back.Y, -1, 1)));
        _settings.Roll = RadToDeg(Math.Atan2(right.Y, up.Y));
        _settings.Placed = true;

        _suppress = true;
        PosXBox.Value = _settings.PosX;
        PosYBox.Value = _settings.PosY;
        PosZBox.Value = _settings.PosZ;
        YawBox.Value = _settings.Yaw;
        PitchBox.Value = _settings.Pitch;
        RollBox.Value = _settings.Roll;
        _suppress = false;

        ApplyTransform();
        SaveSettings();
        if (show) SetVisible(true);
        SetStatus($"空間座標 ({center.X:F2}, {center.Y:F2}, {center.Z:F2}) m に固定配置しました。頭を動かしても動きません。");
    }

    private static double RadToDeg(double r) => r * 180.0 / Math.PI;
    private static double DegToRad(double d) => d * Math.PI / 180.0;

    /// <summary>Rotation basis for R = Ry(yaw) * Rx(pitch) * Rz(roll); columns are right / up / back.</summary>
    private static (Vec3 Right, Vec3 Up, Vec3 Back) BasisFromEuler(double yawDeg, double pitchDeg, double rollDeg)
    {
        double yaw = DegToRad(yawDeg), pitch = DegToRad(pitchDeg), roll = DegToRad(rollDeg);
        double cy = Math.Cos(yaw), sy = Math.Sin(yaw);
        double cp = Math.Cos(pitch), sp = Math.Sin(pitch);
        double cr = Math.Cos(roll), sr = Math.Sin(roll);
        return (
            new Vec3(cy * cr + sy * sp * sr, cp * sr, -sy * cr + cy * sp * sr),
            new Vec3(-cy * sr + sy * sp * cr, cp * cr, sy * sr + cy * sp * cr),
            new Vec3(sy * cp, -sp, cy * cp));
    }

    /// <summary>Applies the absolute Standing-space transform from the fine-adjust values.</summary>
    private void ApplyTransform()
    {
        if (!_connected) return;

        var (right, up, back) = BasisFromEuler(_settings.Yaw, _settings.Pitch, _settings.Roll);

        // While the settings UI is shown the texture canvas extends above
        // the green screen to hold the move handle, so the canvas center
        // sits half the margin above the green-screen center.
        var center = new Vec3(_settings.PosX, _settings.PosY, _settings.PosZ)
                     + up * (_settings.Height / PanelTexH * (CanvasMargin / 2.0));

        var matrix = new HmdMatrix34_t
        {
            m0 = (float)right.X, m1 = (float)up.X, m2 = (float)back.X, m3 = (float)center.X,
            m4 = (float)right.Y, m5 = (float)up.Y, m6 = (float)back.Y, m7 = (float)center.Y,
            m8 = (float)right.Z, m9 = (float)up.Z, m10 = (float)back.Z, m11 = (float)center.Z
        };

        var err = OpenVR.Overlay.SetOverlayTransformAbsolute(
            _handle, ETrackingUniverseOrigin.TrackingUniverseStanding, ref matrix);
        if (err != EVROverlayError.None)
        {
            Log($"SetOverlayTransformAbsolute(green) -> {err}");
            SetStatus($"配置エラー: {OpenVR.Overlay.GetOverlayErrorNameFromEnum(err)}");
        }
    }

    private void SetVisible(bool visible)
    {
        if (!_connected)
        {
            Connect();
            if (!_connected) return;
        }
        if (!_settings.Placed)
        {
            PlaceInFront(show: false);
            if (!_settings.Placed) return;
        }
        var err = visible ? OpenVR.Overlay.ShowOverlay(_handle) : OpenVR.Overlay.HideOverlay(_handle);
        if (err != EVROverlayError.None)
        {
            Log($"{(visible ? "ShowOverlay" : "HideOverlay")}(green) -> {err}");
            SetStatus($"表示切替エラー: {OpenVR.Overlay.GetOverlayErrorNameFromEnum(err)}");
            return;
        }
        _visible = visible;
        ToggleButton.Content = visible ? "非表示にする" : "表示する";
        if (!visible && _settingsUiVisible)
            SetSettingsUi(false);
    }

    // ---------- settings persistence ----------

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RealOverlay", "settings.json");

    private static Settings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) ?? new Settings();
        }
        catch { /* fall back to defaults */ }
        return new Settings();
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath,
                JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* settings are best-effort */ }
    }
}
