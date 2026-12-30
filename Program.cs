using System.Runtime.InteropServices;
using System.Text.Json;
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
                "RealOverlay", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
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

internal sealed partial class MainForm : Form
{
    private const string OverlayKey = "erish.realoverlay.greenscreen";
    private const string OverlayName = "RealOverlay Green Screen";

    private readonly Settings _settings = LoadSettings();
    private readonly Label _status = new() { AutoSize = false, Height = 42, Dock = DockStyle.Top, Padding = new Padding(4, 6, 4, 0) };
    private readonly RadioButton _rectRadio = new() { Text = "四角", AutoSize = true };
    private readonly RadioButton _circleRadio = new() { Text = "円形（楕円）", AutoSize = true };
    private readonly Panel _colorPreview = new() { Width = 44, Height = 24, BorderStyle = BorderStyle.FixedSingle };
    private readonly CheckBox _upright = new() { Text = "垂直に立てる（頭の傾きに合わせない）", AutoSize = true };
    private readonly Button _toggleButton = new() { Text = "表示する", Width = 130, Height = 34 };
    private readonly Button _panelButton = new() { Text = "VRパネル", Width = 110, Height = 34 };
    private readonly System.Windows.Forms.Timer _eventTimer = new() { Interval = 100 };

    private NumericUpDown _width = null!, _height = null!, _alpha = null!;
    private NumericUpDown _distance = null!, _rightOffset = null!, _upOffset = null!;
    private NumericUpDown _posX = null!, _posY = null!, _posZ = null!;
    private NumericUpDown _yaw = null!, _pitch = null!, _roll = null!;

    private bool _connected;
    private bool _visible;
    private bool _suppress;
    private ulong _handle = OpenVR.k_ulOverlayHandleInvalid;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    private const uint ModAlt = 0x0001, ModControl = 0x0002;
    private const int HotkeyToggle = 1, HotkeyPlace = 2, HotkeyPanel = 3;

    public MainForm()
    {
        Text = "RealOverlay - SteamVR グリーンバック";
        ClientSize = new Size(540, 740);
        MinimumSize = new Size(500, 640);
        Font = new Font("Yu Gothic UI", 10f);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(10) };
        root.Controls.Add(_status);
        root.Controls.Add(BuildShapeGroup());
        root.Controls.Add(BuildPlacementGroup());
        root.Controls.Add(BuildFineGroup());
        root.Controls.Add(new Label
        {
            AutoSize = true,
            Padding = new Padding(4, 8, 4, 0),
            Text = "配置後は SteamVR 空間（Standing 原点）に固定され、頭を回転・移動しても動きません。\n" +
                   "SteamVR内パネル: コントローラーを向けてトリガーで操作（ダッシュボードにも表示）\n" +
                   "ホットキー: Ctrl+Alt+G 表示/非表示、Ctrl+Alt+R 正面に再配置、Ctrl+Alt+C VRパネル\n" +
                   "Virtual Desktop 側でパススルーのクロマキー色をこの色に合わせてください。"
        });
        Controls.Add(root);

        ApplySettingsToControls();
        WireEvents();

        _eventTimer.Tick += (_, _) => PollEvents();
        Shown += (_, _) =>
        {
            RegisterHotKey(Handle, HotkeyToggle, ModControl | ModAlt, (uint)Keys.G);
            RegisterHotKey(Handle, HotkeyPlace, ModControl | ModAlt, (uint)Keys.R);
            RegisterHotKey(Handle, HotkeyPanel, ModControl | ModAlt, (uint)Keys.C);
            Connect();
            _eventTimer.Start();
            _vrTimer.Start();
        };
        FormClosing += (_, _) =>
        {
            SaveSettings();
            UnregisterHotKey(Handle, HotkeyToggle);
            UnregisterHotKey(Handle, HotkeyPlace);
            UnregisterHotKey(Handle, HotkeyPanel);
            Disconnect();
        };
    }

    // ---------- UI construction ----------

    private static NumericUpDown Num(double min, double max, double step, int decimals) => new()
    {
        Minimum = (decimal)min,
        Maximum = (decimal)max,
        Increment = (decimal)step,
        DecimalPlaces = decimals,
        Width = 96
    };

    private static Control Row(string label, Control control, string unit = "")
    {
        var panel = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };
        panel.Controls.Add(new Label { Text = label, Width = 150, TextAlign = ContentAlignment.MiddleLeft, Height = 26 });
        panel.Controls.Add(control);
        if (unit.Length > 0)
            panel.Controls.Add(new Label { Text = unit, AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Height = 26 });
        return panel;
    }

    private GroupBox BuildShapeGroup()
    {
        var group = new GroupBox { Text = "形状", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10, 6, 10, 10) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };

        var shapeRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        shapeRow.Controls.Add(new Label { Text = "形", Width = 150, Height = 26, TextAlign = ContentAlignment.MiddleLeft });
        shapeRow.Controls.Add(_rectRadio);
        shapeRow.Controls.Add(_circleRadio);
        flow.Controls.Add(shapeRow);

        _width = Num(0.05, 20, 0.05, 2);
        _height = Num(0.05, 20, 0.05, 2);
        _alpha = Num(5, 100, 5, 0);
        flow.Controls.Add(Row("幅", _width, "m"));
        flow.Controls.Add(Row("高さ", _height, "m"));
        flow.Controls.Add(Row("不透明度", _alpha, "%（クロマキーは 100% 推奨）"));

        var colorRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        colorRow.Controls.Add(new Label { Text = "色", Width = 150, Height = 26, TextAlign = ContentAlignment.MiddleLeft });
        colorRow.Controls.Add(_colorPreview);
        foreach (var (name, color) in new[] { ("緑", Color.FromArgb(0, 255, 0)), ("青", Color.FromArgb(0, 0, 255)), ("マゼンタ", Color.FromArgb(255, 0, 255)) })
        {
            var b = new Button { Text = name, Width = 64, Height = 26 };
            b.Click += (_, _) => SetColor(color);
            colorRow.Controls.Add(b);
        }
        var custom = new Button { Text = "カスタム…", Width = 88, Height = 26 };
        custom.Click += (_, _) =>
        {
            using var dlg = new ColorDialog { Color = Color.FromArgb(_settings.ColorArgb), FullOpen = true };
            if (dlg.ShowDialog(this) == DialogResult.OK) SetColor(dlg.Color);
        };
        colorRow.Controls.Add(custom);
        flow.Controls.Add(colorRow);

        group.Controls.Add(flow);
        return group;
    }

    private GroupBox BuildPlacementGroup()
    {
        var group = new GroupBox { Text = "配置", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10, 6, 10, 10) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };

        _distance = Num(0.2, 20, 0.1, 2);
        _rightOffset = Num(-10, 10, 0.05, 2);
        _upOffset = Num(-5, 5, 0.05, 2);
        flow.Controls.Add(Row("正面からの距離", _distance, "m"));
        flow.Controls.Add(Row("左右オフセット", _rightOffset, "m（+で右）"));
        flow.Controls.Add(Row("上下オフセット", _upOffset, "m（+で上）"));
        flow.Controls.Add(_upright);

        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Padding = new Padding(0, 6, 0, 0) };
        var place = new Button { Text = "正面に配置", Width = 130, Height = 34 };
        place.Click += (_, _) => PlaceInFront(show: true);
        buttons.Controls.Add(place);
        _toggleButton.Click += (_, _) => SetVisible(!_visible);
        buttons.Controls.Add(_toggleButton);
        _panelButton.Click += (_, _) => ToggleVrPanel();
        buttons.Controls.Add(_panelButton);
        var reconnect = new Button { Text = "SteamVR 再接続", Width = 140, Height = 34 };
        reconnect.Click += (_, _) => { Disconnect(); Connect(); };
        buttons.Controls.Add(reconnect);
        flow.Controls.Add(buttons);

        group.Controls.Add(flow);
        return group;
    }

    private GroupBox BuildFineGroup()
    {
        var group = new GroupBox { Text = "微調整（空間座標・Standing 原点）", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10, 6, 10, 10) };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };

        _posX = Num(-20, 20, 0.01, 2);
        _posY = Num(-2, 10, 0.01, 2);
        _posZ = Num(-20, 20, 0.01, 2);
        _yaw = Num(-180, 180, 1, 1);
        _pitch = Num(-90, 90, 1, 1);
        _roll = Num(-180, 180, 1, 1);
        flow.Controls.Add(Row("位置 X / Y / Z", Triple(_posX, _posY, _posZ), "m"));
        flow.Controls.Add(Row("回転 Yaw/Pitch/Roll", Triple(_yaw, _pitch, _roll), "度"));

        group.Controls.Add(flow);
        return group;

        static Control Triple(NumericUpDown a, NumericUpDown b, NumericUpDown c)
        {
            var p = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            foreach (var n in new[] { a, b, c }) { n.Width = 82; p.Controls.Add(n); }
            return p;
        }
    }

    private void ApplySettingsToControls()
    {
        _suppress = true;
        _circleRadio.Checked = _settings.Circle;
        _rectRadio.Checked = !_settings.Circle;
        _width.Value = Clamp(_settings.Width, _width);
        _height.Value = Clamp(_settings.Height, _height);
        _alpha.Value = Clamp(_settings.AlphaPercent, _alpha);
        _distance.Value = Clamp(_settings.Distance, _distance);
        _rightOffset.Value = Clamp(_settings.RightOffset, _rightOffset);
        _upOffset.Value = Clamp(_settings.UpOffset, _upOffset);
        _upright.Checked = _settings.Upright;
        _posX.Value = Clamp(_settings.PosX, _posX);
        _posY.Value = Clamp(_settings.PosY, _posY);
        _posZ.Value = Clamp(_settings.PosZ, _posZ);
        _yaw.Value = Clamp(_settings.Yaw, _yaw);
        _pitch.Value = Clamp(_settings.Pitch, _pitch);
        _roll.Value = Clamp(_settings.Roll, _roll);
        _colorPreview.BackColor = Color.FromArgb(_settings.ColorArgb);
        _suppress = false;

        static decimal Clamp(double v, NumericUpDown n) =>
            Math.Min(n.Maximum, Math.Max(n.Minimum, (decimal)v));
    }

    private void WireEvents()
    {
        _rectRadio.CheckedChanged += (_, _) => { if (!_suppress && _rectRadio.Checked) { _settings.Circle = false; RefreshTexture(); SaveSettings(); } };
        _circleRadio.CheckedChanged += (_, _) => { if (!_suppress && _circleRadio.Checked) { _settings.Circle = true; RefreshTexture(); SaveSettings(); } };
        foreach (var n in new[] { _width, _height })
            n.ValueChanged += (_, _) => { if (!_suppress) { ReadShape(); RefreshTexture(); SaveSettings(); } };
        _alpha.ValueChanged += (_, _) => { if (!_suppress) { ReadShape(); ApplyAlpha(); SaveSettings(); } };
        foreach (var n in new[] { _distance, _rightOffset, _upOffset })
            n.ValueChanged += (_, _) => { if (!_suppress) { ReadPlacement(); SaveSettings(); } };
        _upright.CheckedChanged += (_, _) => { if (!_suppress) { _settings.Upright = _upright.Checked; SaveSettings(); } };
        foreach (var n in new[] { _posX, _posY, _posZ, _yaw, _pitch, _roll })
            n.ValueChanged += (_, _) =>
            {
                if (_suppress) return;
                ReadTransform();
                _settings.Placed = true;
                ApplyTransform();
                SaveSettings();
            };
    }

    private void ReadShape()
    {
        _settings.Width = (double)_width.Value;
        _settings.Height = (double)_height.Value;
        _settings.AlphaPercent = (double)_alpha.Value;
    }

    private void ReadPlacement()
    {
        _settings.Distance = (double)_distance.Value;
        _settings.RightOffset = (double)_rightOffset.Value;
        _settings.UpOffset = (double)_upOffset.Value;
    }

    private void ReadTransform()
    {
        _settings.PosX = (double)_posX.Value;
        _settings.PosY = (double)_posY.Value;
        _settings.PosZ = (double)_posZ.Value;
        _settings.Yaw = (double)_yaw.Value;
        _settings.Pitch = (double)_pitch.Value;
        _settings.Roll = (double)_roll.Value;
    }

    private void SetColor(Color color)
    {
        _settings.ColorArgb = Color.FromArgb(255, color.R, color.G, color.B).ToArgb();
        _colorPreview.BackColor = Color.FromArgb(_settings.ColorArgb);
        RefreshTexture();
        SaveSettings();
    }

    // ---------- OpenVR ----------

    private void SetStatus(string text) => _status.Text = text;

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
            OpenVR.Overlay.SetOverlayFlag(_handle, VROverlayFlags.HideLaserIntersection, true);
            OpenVR.Overlay.SetOverlaySortOrder(_handle, 100);
            RefreshTexture();
            ApplyAlpha();
            InitInputActions();
            CreateVrPanel();
            if (_settings.Placed)
            {
                ApplyTransform();
                SetStatus("SteamVR 接続済み。前回配置した空間座標に復元しました。「表示する」で表示します。");
            }
            else
            {
                SetStatus("SteamVR 接続済み。HMD を正面に向けて「正面に配置」を押してください。");
            }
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
        DestroyVrPanel();
        try
        {
            if (_handle != OpenVR.k_ulOverlayHandleInvalid)
                OpenVR.Overlay.DestroyOverlay(_handle);
        }
        catch { /* SteamVR may already be gone */ }
        _handle = OpenVR.k_ulOverlayHandleInvalid;
        _connected = false;
        _visible = false;
        _toggleButton.Text = "表示する";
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
    private string? _lastGreenTexKey;
    private bool _greenTextureDirty;
    private int _rawUploadCount;

    // SetOverlayRaw blinks on every write and SteamVR stops accepting it
    // after roughly 200 calls per process, so uploads must be rare:
    // identical textures are skipped and slider drags defer to release.
    private void RefreshTexture(bool deferUpload = false)
    {
        if (!_connected) return;

        const int texWidth = 1024;
        int texHeight = Math.Clamp((int)Math.Round(texWidth * _settings.Height / _settings.Width), 16, 4096);
        string key = $"{_settings.ColorArgb}|{_settings.Circle}|{texHeight}";
        OpenVR.Overlay.SetOverlayWidthInMeters(_handle, (float)_settings.Width);
        if (key == _lastGreenTexKey)
        {
            _greenTextureDirty = false;
            return;
        }
        if (deferUpload)
        {
            _greenTextureDirty = true;
            return;
        }
        var pixels = new byte[texWidth * texHeight * 4];
        var color = Color.FromArgb(_settings.ColorArgb);

        for (int y = 0; y < texHeight; y++)
        {
            double ny = (y + 0.5) / texHeight * 2.0 - 1.0;
            for (int x = 0; x < texWidth; x++)
            {
                bool inside = true;
                if (_settings.Circle)
                {
                    double nx = (x + 0.5) / texWidth * 2.0 - 1.0;
                    inside = nx * nx + ny * ny <= 1.0; // hard edge: no semi-transparent fringe for chroma key
                }
                int i = (y * texWidth + x) * 4;
                pixels[i + 0] = color.R;
                pixels[i + 1] = color.G;
                pixels[i + 2] = color.B;
                pixels[i + 3] = inside ? (byte)255 : (byte)0;
            }
        }

        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var err = OpenVR.Overlay.SetOverlayRaw(_handle, pinned.AddrOfPinnedObject(),
                (uint)texWidth, (uint)texHeight, 4);
            _rawUploadCount++;
            if (err != EVROverlayError.None)
            {
                Log($"SetOverlayRaw(green {texWidth}x{texHeight}) -> {err} (upload #{_rawUploadCount})");
                SetStatus($"テクスチャ設定エラー: {OpenVR.Overlay.GetOverlayErrorNameFromEnum(err)}");
            }
            else
            {
                _lastGreenTexKey = key;
                _greenTextureDirty = false;
            }
        }
        finally
        {
            pinned.Free();
        }
    }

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
        _posX.Value = ClampDec(_settings.PosX, _posX);
        _posY.Value = ClampDec(_settings.PosY, _posY);
        _posZ.Value = ClampDec(_settings.PosZ, _posZ);
        _yaw.Value = ClampDec(_settings.Yaw, _yaw);
        _pitch.Value = ClampDec(_settings.Pitch, _pitch);
        _roll.Value = ClampDec(_settings.Roll, _roll);
        _suppress = false;

        ApplyTransform();
        SaveSettings();
        if (show) SetVisible(true);
        SetStatus($"空間座標 ({center.X:F2}, {center.Y:F2}, {center.Z:F2}) m に固定配置しました。頭を動かしても動きません。");
    }

    private static decimal ClampDec(double v, NumericUpDown n) =>
        Math.Min(n.Maximum, Math.Max(n.Minimum, (decimal)v));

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
        ReadTransform();

        var (right, up, back) = BasisFromEuler(_settings.Yaw, _settings.Pitch, _settings.Roll);

        var matrix = new HmdMatrix34_t
        {
            m0 = (float)right.X, m1 = (float)up.X, m2 = (float)back.X, m3 = (float)_settings.PosX,
            m4 = (float)right.Y, m5 = (float)up.Y, m6 = (float)back.Y, m7 = (float)_settings.PosY,
            m8 = (float)right.Z, m9 = (float)up.Z, m10 = (float)back.Z, m11 = (float)_settings.PosZ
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
        _toggleButton.Text = visible ? "非表示にする" : "表示する";
    }

    protected override void WndProc(ref Message msg)
    {
        const int wmHotkey = 0x0312;
        if (msg.Msg == wmHotkey)
        {
            if (msg.WParam.ToInt32() == HotkeyToggle) SetVisible(!_visible);
            else if (msg.WParam.ToInt32() == HotkeyPlace) PlaceInFront(show: true);
            else if (msg.WParam.ToInt32() == HotkeyPanel) ToggleVrPanel();
        }
        base.WndProc(ref msg);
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
