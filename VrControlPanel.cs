using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Valve.VR;

namespace RealOverlay;

/// <summary>
/// In-headset control panel. The same UI texture is shown on a world-locked
/// overlay (operated by pointing a controller at it and pulling the trigger)
/// and on a SteamVR dashboard overlay (operated with the dashboard laser).
/// </summary>
internal sealed partial class MainForm
{
    private const string PanelKey = "erish.realoverlay.control";
    private const string DashboardKey = "erish.realoverlay.dashboard";
    private const string LaserKey = "erish.realoverlay.laser";
    private const int PanelTexW = 1024;
    private const int PanelTexH = 680;

    private readonly System.Windows.Forms.Timer _vrTimer = new() { Interval = 33 };

    private ulong _panelHandle = OpenVR.k_ulOverlayHandleInvalid;
    private ulong _dashboardHandle = OpenVR.k_ulOverlayHandleInvalid;
    private ulong _thumbnailHandle = OpenVR.k_ulOverlayHandleInvalid;
    private ulong _laserHandle = OpenVR.k_ulOverlayHandleInvalid;
    private bool _panelVisible;
    private bool _vrTimerWired;

    private PointF? _pointerPx;
    private string? _hoverId;
    private string? _dragSliderId;
    private string? _heldButtonId;
    private DateTime _heldSince;
    private DateTime _lastRepeat;
    private bool _triggerWasDown;
    private bool _bothGripsWereDown;
    private string _lastPanelSignature = "";

    private sealed record PanelElement(string Id, RectangleF Rect, string Label, bool IsSlider = false);

    private List<PanelElement> PanelElements()
    {
        var list = new List<PanelElement>
        {
            new("toggle", new RectangleF(40, 84, 300, 64), _visible ? "グリーンバック: 表示中" : "グリーンバック: 非表示"),
            new("place", new RectangleF(362, 84, 300, 64), "正面に配置"),
            new("shape", new RectangleF(684, 84, 300, 64), _settings.Circle ? "形: 円形" : "形: 四角"),
        };
        string[] sliders = { "width", "height", "distance", "alpha" };
        for (int i = 0; i < sliders.Length; i++)
            list.Add(new PanelElement(sliders[i], new RectangleF(220, 168 + i * 58, 600, 44), sliders[i], IsSlider: true));

        string[] nudges = { "left", "right", "up", "down", "forward", "back" };
        string[] nudgeLabels = { "← 左", "右 →", "↑ 上", "↓ 下", "前へ", "後へ" };
        for (int i = 0; i < nudges.Length; i++)
            list.Add(new PanelElement("nudge:" + nudges[i],
                new RectangleF(40 + i * 160, 416, 148, 56), nudgeLabels[i]));

        string[] row2 = { "yaw-", "yaw+", "pitch-", "pitch+", "color:green", "color:blue", "color:magenta" };
        string[] row2Labels = { "Yaw -", "Yaw +", "Pitch -", "Pitch +", "緑", "青", "マゼンタ" };
        for (int i = 0; i < row2.Length; i++)
            list.Add(new PanelElement(row2[i],
                new RectangleF(40 + i * 137, 488, 128, 56), row2Labels[i]));

        list.Add(new PanelElement("panel-front", new RectangleF(40, 560, 300, 56), "パネルを正面へ"));
        list.Add(new PanelElement("upright", new RectangleF(362, 560, 300, 56),
            _settings.Upright ? "垂直配置: ON" : "垂直配置: OFF"));
        list.Add(new PanelElement("panel-close", new RectangleF(684, 560, 300, 56), "パネルを閉じる"));
        return list;
    }

    private (double Min, double Max, double Value, string Text) SliderInfo(string id) => id switch
    {
        "width" => (0.2, 4.0, _settings.Width, $"幅 {_settings.Width:F2} m"),
        "height" => (0.2, 3.0, _settings.Height, $"高さ {_settings.Height:F2} m"),
        "distance" => (0.3, 5.0, _settings.Distance, $"距離 {_settings.Distance:F2} m"),
        _ => (10, 100, _settings.AlphaPercent, $"不透明度 {_settings.AlphaPercent:F0} %"),
    };

    // ---------- creation / placement ----------

    private void CreateVrPanel()
    {
        if (!_vrTimerWired)
        {
            _vrTimer.Tick += (_, _) => PollVrInput();
            _vrTimerWired = true;
        }

        var err = OpenVR.Overlay.CreateOverlay(PanelKey, "RealOverlay Control", ref _panelHandle);
        if (err == EVROverlayError.KeyInUse)
            err = OpenVR.Overlay.FindOverlay(PanelKey, ref _panelHandle);
        if (err == EVROverlayError.None)
        {
            OpenVR.Overlay.SetOverlayFlag(_panelHandle, VROverlayFlags.NoDashboardTab, true);
            OpenVR.Overlay.SetOverlayFlag(_panelHandle, VROverlayFlags.HideLaserIntersection, true);
            OpenVR.Overlay.SetOverlayWidthInMeters(_panelHandle, 0.55f);
            OpenVR.Overlay.SetOverlaySortOrder(_panelHandle, 200);
        }
        else
        {
            _panelHandle = OpenVR.k_ulOverlayHandleInvalid;
        }

        err = OpenVR.Overlay.CreateDashboardOverlay(DashboardKey, "RealOverlay",
            ref _dashboardHandle, ref _thumbnailHandle);
        if (err == EVROverlayError.None)
        {
            OpenVR.Overlay.SetOverlayInputMethod(_dashboardHandle, VROverlayInputMethod.Mouse);
            var scale = new HmdVector2_t { v0 = PanelTexW, v1 = PanelTexH };
            OpenVR.Overlay.SetOverlayMouseScale(_dashboardHandle, ref scale);
            OpenVR.Overlay.SetOverlayWidthInMeters(_dashboardHandle, 0.9f);
        }
        else
        {
            _dashboardHandle = OpenVR.k_ulOverlayHandleInvalid;
            _thumbnailHandle = OpenVR.k_ulOverlayHandleInvalid;
        }

        err = OpenVR.Overlay.CreateOverlay(LaserKey, "RealOverlay Laser", ref _laserHandle);
        if (err == EVROverlayError.KeyInUse)
            err = OpenVR.Overlay.FindOverlay(LaserKey, ref _laserHandle);
        if (err == EVROverlayError.None)
        {
            OpenVR.Overlay.SetOverlayFlag(_laserHandle, VROverlayFlags.NoDashboardTab, true);
            OpenVR.Overlay.SetOverlayFlag(_laserHandle, VROverlayFlags.HideLaserIntersection, true);
            OpenVR.Overlay.SetOverlaySortOrder(_laserHandle, 300);
            UploadSolidTexture(_laserHandle, 8, 1024, Color.FromArgb(255, 0, 220, 255));
            OpenVR.Overlay.SetOverlayAlpha(_laserHandle, 0.75f);
        }
        else
        {
            _laserHandle = OpenVR.k_ulOverlayHandleInvalid;
        }

        _lastPanelSignature = "";
        RedrawPanel(force: true);

        if (_settings.PanelVisible && _panelHandle != OpenVR.k_ulOverlayHandleInvalid)
            PlacePanelInFront();
        UpdatePanelButton();
    }

    private void DestroyVrPanel()
    {
        foreach (var handle in new[] { _panelHandle, _dashboardHandle, _laserHandle })
        {
            if (handle == OpenVR.k_ulOverlayHandleInvalid) continue;
            try { OpenVR.Overlay.DestroyOverlay(handle); } catch { /* SteamVR may be gone */ }
        }
        _panelHandle = _dashboardHandle = _thumbnailHandle = _laserHandle = OpenVR.k_ulOverlayHandleInvalid;
        _panelVisible = false;
        _pointerPx = null;
        _hoverId = null;
        _dragSliderId = null;
        _heldButtonId = null;
        _triggerWasDown = false;
        UpdatePanelButton();
    }

    private void UpdatePanelButton() =>
        _panelButton.Text = _panelVisible ? "VRパネル非表示" : "VRパネル表示";

    private void ToggleVrPanel()
    {
        if (!_connected)
        {
            Connect();
            if (!_connected) return;
        }
        if (_panelVisible)
        {
            HideVrPanel();
        }
        else
        {
            PlacePanelInFront();
        }
    }

    private void HideVrPanel()
    {
        if (_panelHandle != OpenVR.k_ulOverlayHandleInvalid)
            OpenVR.Overlay.HideOverlay(_panelHandle);
        if (_laserHandle != OpenVR.k_ulOverlayHandleInvalid)
            OpenVR.Overlay.HideOverlay(_laserHandle);
        _panelVisible = false;
        _settings.PanelVisible = false;
        _pointerPx = null;
        _hoverId = null;
        SaveSettings();
        UpdatePanelButton();
    }

    /// <summary>Places the control panel in front of the HMD, slightly below eye level, world-locked.</summary>
    private void PlacePanelInFront()
    {
        if (_panelHandle == OpenVR.k_ulOverlayHandleInvalid) return;

        var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        OpenVR.System.GetDeviceToAbsoluteTrackingPose(
            ETrackingUniverseOrigin.TrackingUniverseStanding, 0f, poses);
        var hmd = poses[OpenVR.k_unTrackedDeviceIndex_Hmd];

        Vec3 center;
        double yawDeg;
        if (hmd.bPoseIsValid)
        {
            var m = hmd.mDeviceToAbsoluteTracking;
            var back = new Vec3(m.m2, m.m6, m.m10).Normalized();
            var forwardH = new Vec3(-back.X, 0, -back.Z);
            if (forwardH.Length < 1e-4) forwardH = new Vec3(0, 0, -1);
            forwardH = forwardH.Normalized();
            var hmdPos = new Vec3(m.m3, m.m7, m.m11);
            center = hmdPos + forwardH * 0.7 + new Vec3(0, -0.18, 0);
            yawDeg = RadToDeg(Math.Atan2(-forwardH.X, -forwardH.Z));
        }
        else
        {
            center = new Vec3(0, 1.3, -0.7);
            yawDeg = 0;
        }

        var (right, up, backVec) = BasisFromEuler(yawDeg, -18, 0);
        var matrix = new HmdMatrix34_t
        {
            m0 = (float)right.X, m1 = (float)up.X, m2 = (float)backVec.X, m3 = (float)center.X,
            m4 = (float)right.Y, m5 = (float)up.Y, m6 = (float)backVec.Y, m7 = (float)center.Y,
            m8 = (float)right.Z, m9 = (float)up.Z, m10 = (float)backVec.Z, m11 = (float)center.Z
        };
        OpenVR.Overlay.SetOverlayTransformAbsolute(
            _panelHandle, ETrackingUniverseOrigin.TrackingUniverseStanding, ref matrix);
        OpenVR.Overlay.ShowOverlay(_panelHandle);
        _panelVisible = true;
        _settings.PanelVisible = true;
        SaveSettings();
        UpdatePanelButton();
        RedrawPanel(force: true);
    }

    // ---------- drawing ----------

    private void UploadSolidTexture(ulong handle, int w, int h, Color color)
    {
        var pixels = new byte[w * h * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = color.R; pixels[i + 1] = color.G;
            pixels[i + 2] = color.B; pixels[i + 3] = color.A;
        }
        UploadRaw(handle, pixels, w, h);
    }

    private static void UploadRaw(ulong handle, byte[] rgba, int w, int h)
    {
        var pinned = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try
        {
            OpenVR.Overlay.SetOverlayRaw(handle, pinned.AddrOfPinnedObject(), (uint)w, (uint)h, 4);
        }
        finally
        {
            pinned.Free();
        }
    }

    private void RedrawPanel(bool force = false)
    {
        if (!_connected) return;
        string signature = string.Join("|",
            _visible, _settings.Circle, _settings.Upright,
            _settings.Width.ToString("F2"), _settings.Height.ToString("F2"),
            _settings.Distance.ToString("F2"), _settings.AlphaPercent.ToString("F0"),
            _settings.ColorArgb, _hoverId ?? "",
            _pointerPx is { } p ? $"{p.X:F0},{p.Y:F0}" : "");
        if (!force && signature == _lastPanelSignature) return;
        _lastPanelSignature = signature;

        using var bitmap = new Bitmap(PanelTexW, PanelTexH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.FromArgb(255, 26, 32, 44));

            using var titleFont = new Font("Yu Gothic UI", 34, FontStyle.Bold);
            using var font = new Font("Yu Gothic UI", 25, FontStyle.Bold);
            using var smallFont = new Font("Yu Gothic UI", 21);
            using var white = new SolidBrush(Color.White);
            using var gray = new SolidBrush(Color.FromArgb(180, 195, 215));
            var centerFormat = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            };

            g.DrawString("RealOverlay", titleFont, white, 40, 18);
            g.DrawString("コントローラーを向けてトリガー", smallFont, gray, 560, 30);

            foreach (var el in PanelElements())
            {
                bool hover = el.Id == _hoverId;
                if (el.IsSlider)
                {
                    var (min, max, value, text) = SliderInfo(el.Id);
                    g.DrawString(text, font, white, 40, el.Rect.Y + 4);
                    var track = new RectangleF(el.Rect.X, el.Rect.Y + 14, el.Rect.Width, 16);
                    using var trackBrush = new SolidBrush(Color.FromArgb(255, 52, 64, 84));
                    g.FillRectangle(trackBrush, track);
                    float ratio = (float)((value - min) / (max - min));
                    using var fillBrush = new SolidBrush(Color.FromArgb(255, 0, 200, 120));
                    g.FillRectangle(fillBrush, track.X, track.Y, track.Width * ratio, track.Height);
                    float knobX = track.X + track.Width * ratio;
                    using var knobBrush = new SolidBrush(hover ? Color.Cyan : Color.White);
                    g.FillEllipse(knobBrush, knobX - 14, el.Rect.Y + 8, 28, 28);
                }
                else
                {
                    using var bg = new SolidBrush(hover
                        ? Color.FromArgb(255, 61, 90, 128)
                        : Color.FromArgb(255, 46, 58, 77));
                    g.FillRectangle(bg, el.Rect);
                    if (el.Id.StartsWith("color:"))
                    {
                        var c = el.Id switch
                        {
                            "color:green" => Color.FromArgb(0, 255, 0),
                            "color:blue" => Color.FromArgb(0, 0, 255),
                            _ => Color.FromArgb(255, 0, 255)
                        };
                        using var swatch = new SolidBrush(c);
                        g.FillRectangle(swatch, el.Rect.X + 10, el.Rect.Y + 10, 26, el.Rect.Height - 20);
                    }
                    g.DrawString(el.Label, font, white, el.Rect, centerFormat);
                }
            }

            g.DrawString("両グリップ同時押し: パネル表示/非表示　移動・回転ボタンは長押しで連続",
                smallFont, gray, 40, 632);

            if (_pointerPx is { } pointer)
            {
                using var cursor = new SolidBrush(Color.Cyan);
                g.FillEllipse(cursor, pointer.X - 10, pointer.Y - 10, 20, 20);
                using var pen = new Pen(Color.White, 3);
                g.DrawEllipse(pen, pointer.X - 10, pointer.Y - 10, 20, 20);
            }
        }

        var rgba = BitmapToRgba(bitmap);
        if (_panelHandle != OpenVR.k_ulOverlayHandleInvalid)
            UploadRaw(_panelHandle, rgba, PanelTexW, PanelTexH);
        if (_dashboardHandle != OpenVR.k_ulOverlayHandleInvalid)
            UploadRaw(_dashboardHandle, rgba, PanelTexW, PanelTexH);
        if (_thumbnailHandle != OpenVR.k_ulOverlayHandleInvalid)
            UploadRaw(_thumbnailHandle, rgba, PanelTexW, PanelTexH);
    }

    private static byte[] BitmapToRgba(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var rgba = new byte[bitmap.Width * bitmap.Height * 4];
            var rowBytes = new byte[Math.Abs(data.Stride)];
            for (int y = 0; y < bitmap.Height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, rowBytes, 0, bitmap.Width * 4);
                int offset = y * bitmap.Width * 4;
                for (int x = 0; x < bitmap.Width; x++)
                {
                    int src = x * 4, dst = offset + x * 4;
                    rgba[dst] = rowBytes[src + 2];     // R
                    rgba[dst + 1] = rowBytes[src + 1]; // G
                    rgba[dst + 2] = rowBytes[src];     // B
                    rgba[dst + 3] = rowBytes[src + 3]; // A
                }
            }
            return rgba;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    // ---------- input ----------

    private void PollVrInput()
    {
        if (!_connected) return;
        try
        {
            PollDashboardEvents();
            PollControllers();
        }
        catch
        {
            // SteamVR may have exited; the event timer reports the disconnect.
        }
    }

    private void PollDashboardEvents()
    {
        if (_dashboardHandle == OpenVR.k_ulOverlayHandleInvalid) return;
        var vrEvent = new VREvent_t();
        while (OpenVR.Overlay.PollNextOverlayEvent(
                   _dashboardHandle, ref vrEvent, (uint)Marshal.SizeOf<VREvent_t>()))
        {
            var type = (EVREventType)vrEvent.eventType;
            if (type is not (EVREventType.VREvent_MouseMove
                or EVREventType.VREvent_MouseButtonDown
                or EVREventType.VREvent_MouseButtonUp))
                continue;
            // Mouse event coords are GL space: bottom-left of the texture is (0,0).
            var point = new PointF(vrEvent.data.mouse.x, PanelTexH - vrEvent.data.mouse.y);
            HandlePointer(point,
                down: type == EVREventType.VREvent_MouseButtonDown,
                up: type == EVREventType.VREvent_MouseButtonUp,
                held: _dragSliderId != null || _heldButtonId != null);
        }
    }

    private void PollControllers()
    {
        var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        OpenVR.System.GetDeviceToAbsoluteTrackingPose(
            ETrackingUniverseOrigin.TrackingUniverseStanding, 0f, poses);

        const ulong triggerMask = 1UL << (int)EVRButtonId.k_EButton_SteamVR_Trigger;
        const ulong gripMask = 1UL << (int)EVRButtonId.k_EButton_Grip;

        int gripCount = 0;
        PointF? bestPoint = null;
        float bestDistance = float.MaxValue;
        Vec3 bestOrigin = default, bestHit = default;
        bool triggerDown = false;

        for (uint i = 1; i < OpenVR.k_unMaxTrackedDeviceCount; i++)
        {
            if (OpenVR.System.GetTrackedDeviceClass(i) != ETrackedDeviceClass.Controller)
                continue;
            var state = new VRControllerState_t();
            if (!OpenVR.System.GetControllerState(i, ref state,
                    (uint)Marshal.SizeOf<VRControllerState_t>()))
                continue;
            if ((state.ulButtonPressed & gripMask) != 0) gripCount++;

            if (!_panelVisible || _panelHandle == OpenVR.k_ulOverlayHandleInvalid) continue;
            if (!poses[i].bPoseIsValid) continue;

            var m = poses[i].mDeviceToAbsoluteTracking;
            var origin = new Vec3(m.m3, m.m7, m.m11);
            var direction = new Vec3(-m.m2, -m.m6, -m.m10).Normalized();

            var prm = new VROverlayIntersectionParams_t
            {
                vSource = new HmdVector3_t { v0 = (float)origin.X, v1 = (float)origin.Y, v2 = (float)origin.Z },
                vDirection = new HmdVector3_t { v0 = (float)direction.X, v1 = (float)direction.Y, v2 = (float)direction.Z },
                eOrigin = ETrackingUniverseOrigin.TrackingUniverseStanding
            };
            var results = new VROverlayIntersectionResults_t();
            if (!OpenVR.Overlay.ComputeOverlayIntersection(_panelHandle, ref prm, ref results))
                continue;
            if (results.fDistance >= bestDistance) continue;

            bestDistance = results.fDistance;
            bestOrigin = origin;
            bestHit = new Vec3(results.vPoint.v0, results.vPoint.v1, results.vPoint.v2);
            bestPoint = new PointF(results.vUVs.v0 * PanelTexW,
                (1f - results.vUVs.v1) * PanelTexH);
            triggerDown = (state.ulButtonPressed & triggerMask) != 0 || state.rAxis1.x > 0.5f;
        }

        bool bothGrips = gripCount >= 2;
        if (bothGrips && !_bothGripsWereDown)
            ToggleVrPanel();
        _bothGripsWereDown = bothGrips;

        if (!_panelVisible)
        {
            _triggerWasDown = false;
            return;
        }

        UpdateLaser(bestPoint != null, bestOrigin, bestHit);
        HandlePointer(bestPoint,
            down: triggerDown && !_triggerWasDown,
            up: !triggerDown && _triggerWasDown,
            held: triggerDown);
        _triggerWasDown = triggerDown;
    }

    private void UpdateLaser(bool show, Vec3 origin, Vec3 hit)
    {
        if (_laserHandle == OpenVR.k_ulOverlayHandleInvalid) return;
        if (!show)
        {
            OpenVR.Overlay.HideOverlay(_laserHandle);
            return;
        }
        var dir = hit + origin * -1;
        double length = dir.Length;
        if (length < 0.05)
        {
            OpenVR.Overlay.HideOverlay(_laserHandle);
            return;
        }
        var up = dir.Normalized(); // panel local +Y runs along the ray
        var seed = Math.Abs(up.Y) < 0.9 ? new Vec3(0, 1, 0) : new Vec3(1, 0, 0);
        var right = Vec3.Cross(up, seed).Normalized();
        var back = Vec3.Cross(right, up).Normalized();
        var center = origin + dir * 0.5;

        var matrix = new HmdMatrix34_t
        {
            m0 = (float)right.X, m1 = (float)up.X, m2 = (float)back.X, m3 = (float)center.X,
            m4 = (float)right.Y, m5 = (float)up.Y, m6 = (float)back.Y, m7 = (float)center.Y,
            m8 = (float)right.Z, m9 = (float)up.Z, m10 = (float)back.Z, m11 = (float)center.Z
        };
        OpenVR.Overlay.SetOverlayTransformAbsolute(
            _laserHandle, ETrackingUniverseOrigin.TrackingUniverseStanding, ref matrix);
        // Texture is 8x1024, so width = length * 8/1024 makes the height span the ray.
        OpenVR.Overlay.SetOverlayWidthInMeters(_laserHandle, (float)(length * 8.0 / 1024.0));
        OpenVR.Overlay.ShowOverlay(_laserHandle);
    }

    private void HandlePointer(PointF? point, bool down, bool up, bool held)
    {
        _pointerPx = point;
        var elements = PanelElements();
        var hit = point is { } p
            ? elements.FirstOrDefault(e => e.Rect.Contains(p))
            : null;
        _hoverId = hit?.Id;

        if (down && hit != null)
        {
            if (hit.IsSlider)
            {
                _dragSliderId = hit.Id;
                ApplySlider(hit, point!.Value);
            }
            else
            {
                _heldButtonId = hit.Id;
                _heldSince = DateTime.Now;
                _lastRepeat = DateTime.Now;
                ActivateButton(hit.Id);
            }
        }
        else if (held && _dragSliderId != null && point is { } dragPoint)
        {
            var slider = elements.FirstOrDefault(e => e.Id == _dragSliderId);
            if (slider != null) ApplySlider(slider, dragPoint);
        }
        else if (held && _heldButtonId != null && IsRepeatable(_heldButtonId))
        {
            var now = DateTime.Now;
            if ((now - _heldSince).TotalMilliseconds > 450 &&
                (now - _lastRepeat).TotalMilliseconds > 140)
            {
                _lastRepeat = now;
                ActivateButton(_heldButtonId);
            }
        }

        if (up)
        {
            _dragSliderId = null;
            _heldButtonId = null;
            SaveSettings();
        }
        RedrawPanel();
    }

    private static bool IsRepeatable(string id) =>
        id.StartsWith("nudge:") || id is "yaw-" or "yaw+" or "pitch-" or "pitch+";

    private void ApplySlider(PanelElement slider, PointF point)
    {
        var (min, max, _, _) = SliderInfo(slider.Id);
        double ratio = Math.Clamp((point.X - slider.Rect.X) / slider.Rect.Width, 0, 1);
        double value = min + (max - min) * ratio;
        switch (slider.Id)
        {
            case "width":
                _settings.Width = Math.Round(value, 2);
                RefreshTexture();
                break;
            case "height":
                _settings.Height = Math.Round(value, 2);
                RefreshTexture();
                break;
            case "distance":
                _settings.Distance = Math.Round(value, 2);
                SyncDesktopControls();
                PlaceInFront(show: _visible);
                break;
            case "alpha":
                _settings.AlphaPercent = Math.Round(value);
                ApplyAlpha();
                break;
        }
        SyncDesktopControls();
    }

    private void ActivateButton(string id)
    {
        switch (id)
        {
            case "toggle":
                SetVisible(!_visible);
                break;
            case "place":
                SyncDesktopControls();
                PlaceInFront(show: true);
                break;
            case "shape":
                _settings.Circle = !_settings.Circle;
                RefreshTexture();
                break;
            case "upright":
                _settings.Upright = !_settings.Upright;
                break;
            case "panel-front":
                PlacePanelInFront();
                break;
            case "panel-close":
                HideVrPanel();
                break;
            case "color:green":
                SetColor(Color.FromArgb(0, 255, 0));
                break;
            case "color:blue":
                SetColor(Color.FromArgb(0, 0, 255));
                break;
            case "color:magenta":
                SetColor(Color.FromArgb(255, 0, 255));
                break;
            case "yaw-": _settings.Yaw -= 2; ApplyTransform(); break;
            case "yaw+": _settings.Yaw += 2; ApplyTransform(); break;
            case "pitch-": _settings.Pitch -= 2; ApplyTransform(); break;
            case "pitch+": _settings.Pitch += 2; ApplyTransform(); break;
            default:
                if (id.StartsWith("nudge:"))
                    Nudge(id["nudge:".Length..]);
                break;
        }
        SyncDesktopControls();
        SaveSettings();
        RedrawPanel(force: true);
    }

    private void Nudge(string direction)
    {
        if (!_settings.Placed)
        {
            PlaceInFront(show: _visible);
            if (!_settings.Placed) return;
        }
        var (right, up, back) = BasisFromEuler(_settings.Yaw, _settings.Pitch, _settings.Roll);
        const double step = 0.05;
        var delta = direction switch
        {
            "left" => right * -step,
            "right" => right * step,
            "up" => up * step,
            "down" => up * -step,
            "forward" => back * -step,
            _ => back * step
        };
        _settings.PosX += delta.X;
        _settings.PosY += delta.Y;
        _settings.PosZ += delta.Z;
        ApplyTransform();
    }

    /// <summary>Reflects VR-side changes back into the desktop window controls.</summary>
    private void SyncDesktopControls()
    {
        ApplySettingsToControls();
        _toggleButton.Text = _visible ? "非表示にする" : "表示する";
        UpdatePanelButton();
    }
}
