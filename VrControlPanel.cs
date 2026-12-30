using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Valve.VR;
using DrawingFontStyle = System.Drawing.FontStyle;

namespace RealOverlay;

/// <summary>
/// Settings UI drawn inside the green-screen overlay itself. Both grips
/// (or Ctrl+Alt+C) toggle it: while shown, the green screen gets a border
/// frame, takes laser mouse input, and dragging the border resizes it.
/// The same UI is also available on the SteamVR dashboard overlay.
/// </summary>
internal sealed partial class MainWindow
{
    private const string DashboardKey = "erish.realoverlay.dashboard";
    private const int PanelTexW = 1024;
    private const int PanelTexH = 680;
    private const float BorderZone = 48f; // panel-coordinate px grabbable as frame
    private const float HandleMargin = 96f; // panel-coordinate px above the green screen
    private static readonly RectangleF HandleRect = new(232, -84, 280, 66);
    private static readonly RectangleF HandleHitRect = new(212, -96, 320, 92);
    private static readonly RectangleF RotateRect = new(552, -84, 240, 66);
    private static readonly RectangleF RotateHitRect = new(542, -96, 260, 92);
    private float CanvasMargin => _settingsUiVisible ? HandleMargin : 0f;
    private float CanvasPanelH => PanelTexH + CanvasMargin;

    private readonly DispatcherTimer _vrTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };

    private ulong _dashboardHandle = OpenVR.k_ulOverlayHandleInvalid;
    private ulong _thumbnailHandle = OpenVR.k_ulOverlayHandleInvalid;
    private bool _settingsUiVisible;
    private bool _vrTimerWired;
    private int _greenTexH = PanelTexH;

    private PointF? _pointerPx;
    private PointF? _lastMousePoint;
    private readonly Dictionary<uint, PointF> _rayHitPoints = new();
    private string? _hoverId;
    private string? _dragSliderId;
    private string? _heldButtonId;
    private DateTime _heldSince;
    private DateTime _lastRepeat;
    private string _lastUiSignature = "";
    private string? _lastThumbSignature;
    private DateTime _lastRayHitAt;
    private DateTime _lastMouseEventAt = DateTime.MinValue;
    private DateTime _lastUiUploadAt = DateTime.MinValue;
    private bool _uiRedrawPending;
    private bool _dashboardWasVisible;
    private bool _hiddenForDashboard;
    private bool _greenTextureDirty;
    private int _rawUploadCount;
    private float _lastWidthMeters = -1f;
    private readonly D3DOverlayTexture _greenTexture = new();
    private readonly D3DOverlayTexture _dashboardTexture = new();
    private bool? _d3dPath; // null until first upload decides
    private int _lastMouseScaleH = -1;

    // border-drag resize state
    private bool _resizing;
    private bool _resizeLeft, _resizeRight, _resizeTop, _resizeBottom;
    private PointF _resizeStartPoint;
    private double _resizeStartWidth, _resizeStartHeight;
    private Vec3 _resizeStartCenter;

    // handle-drag move state (controller pose follows 1:1, incl. push/pull)
    private bool _draggingHandle;
    private bool _draggingRotate;
    private uint _handleControllerIndex = OpenVR.k_unMaxTrackedDeviceCount;
    private uint _pointerControllerIndex = OpenVR.k_unMaxTrackedDeviceCount;
    private uint _lastRayControllerIndex = OpenVR.k_unMaxTrackedDeviceCount;
    private Vec3 _handleGrabControllerPos;
    private Vec3 _handleStartCenter;
    private PointF _handleStartPoint;
    private Vec3 _handleGrabOffset;
    private Vec3 _grabPointerDir = new(0, 0, -1);
    private (double X, double Y, double Z, double W) _grabQuat = (0, 0, 0, 1);
    private Vec3 _handleStartBack = new(0, 0, 1);
    private Vec3 _handleStartRight = new(1, 0, 0);
    private Vec3 _handleStartUp = new(0, 1, 0);
    private double _handleGrabDistance = 1.0; // handle center minus pointer hit point at grab
    private double _handleStartYaw, _handleStartPitch;
    private double _handleGrabCtrlYaw, _handleGrabCtrlPitch;
    private double _lastAppliedYaw = double.NaN, _lastAppliedPitch = double.NaN;
    // Ray-based drag state: panel coordinates shift when the overlay
    // resizes/moves under a fixed ray, which fed back into the size and
    // made it oscillate. World-space ray/plane hits do not.
    private uint _resizeControllerIndex = OpenVR.k_unMaxTrackedDeviceCount;
    private Vec3 _resizeStartHit, _resizeBasisRight, _resizeBasisUp, _resizeBasisBack;
    private bool _resizeHasRay;
    private uint _sliderControllerIndex = OpenVR.k_unMaxTrackedDeviceCount;
    private Vec3 _sliderStartHit, _sliderRight, _sliderBack, _sliderCenter;
    private double _sliderStartRatio, _sliderTrackWorld;
    private bool _sliderHasRay;

    private sealed record PanelElement(string Id, RectangleF Rect, string Label, bool IsSlider = false);

    private List<PanelElement> PanelElements()
    {
        var list = new List<PanelElement>
        {
            new("toggle", new RectangleF(40, 84, 462, 64), _visible ? "グリーンバック: 表示中" : "グリーンバック: 非表示"),
            new("place", new RectangleF(522, 84, 462, 64), "正面に配置"),
        };
        string[] sliders = { "alpha" };
        for (int i = 0; i < sliders.Length; i++)
            list.Add(new PanelElement(sliders[i], new RectangleF(220, 168 + i * 58, 600, 44), sliders[i], IsSlider: true));

        // Position fine-tuning (nudge/Yaw/Pitch/upright) lives in the
        // desktop GUI; the freed area shows usage help (DrawPanelContent).
        string[] colors = { "color:green", "color:blue", "color:magenta" };
        string[] colorLabels = { "緑", "青", "マゼンタ" };
        for (int i = 0; i < colors.Length; i++)
            list.Add(new PanelElement(colors[i],
                new RectangleF(40 + i * 322, 500, 300, 64), colorLabels[i]));

        list.Add(new PanelElement("panel-close", new RectangleF(40, 584, 944, 64), "設定を閉じる"));
        return list;
    }

    private (double Min, double Max, double Value, string Text) SliderInfo(string id) => id switch
    {
        "width" => (0.2, 4.0, _settings.Width, $"幅 {_settings.Width:F2} m"),
        "height" => (0.2, 3.0, _settings.Height, $"高さ {_settings.Height:F2} m"),
        "distance" => (0.3, 5.0, _settings.Distance, $"距離 {_settings.Distance:F2} m"),
        _ => (10, 100, _settings.AlphaPercent, $"不透明度 {_settings.AlphaPercent:F0} %"),
    };

    // ---------- creation / settings-UI visibility ----------

    private void CreateDashboardOverlayUi()
    {
        if (!_vrTimerWired)
        {
            _vrTimer.Tick += (_, _) => PollVrInput();
            _vrTimerWired = true;
        }

        var err = OpenVR.Overlay.CreateDashboardOverlay(DashboardKey, "RealOverlay",
            ref _dashboardHandle, ref _thumbnailHandle);
        Log($"CreateDashboardOverlay -> {err} handle={_dashboardHandle} thumb={_thumbnailHandle}");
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

        _lastUiSignature = "";
        RedrawUi(force: true);
        UpdatePanelButton();
    }

    private void DestroyDashboardOverlayUi()
    {
        if (_dashboardHandle != OpenVR.k_ulOverlayHandleInvalid)
        {
            try { OpenVR.Overlay.DestroyOverlay(_dashboardHandle); } catch { /* SteamVR may be gone */ }
        }
        _dashboardHandle = _thumbnailHandle = OpenVR.k_ulOverlayHandleInvalid;
        _greenTexture.Dispose();
        _dashboardTexture.Dispose();
        _d3dPath = null;
        _lastWidthMeters = -1f;
        _lastMouseScaleH = -1;
        _settingsUiVisible = false;
        _pointerPx = null;
        _hoverId = null;
        _dragSliderId = null;
        _heldButtonId = null;
        _resizing = false;
        UpdatePanelButton();
    }

    private void UpdatePanelButton() =>
        PanelButton.Content = _settingsUiVisible ? "VR設定UI非表示" : "VR設定UI表示";

    private void ToggleSettingsUi()
    {
        if (!_connected)
        {
            Connect();
            if (!_connected) return;
        }
        SetSettingsUi(!_settingsUiVisible);
    }

    /// <summary>
    /// Shows/hides the settings UI inside the green screen. While shown the
    /// overlay takes laser input (mouse events + interactive flag); while
    /// hidden it is a plain chroma-key surface that does not steal the laser.
    /// </summary>
    private void SetSettingsUi(bool visible)
    {
        if (!_connected) return;
        if (visible)
        {
            if (!_settings.Placed)
            {
                PlaceInFront(show: false);
                if (!_settings.Placed) return;
            }
            if (!_visible) SetVisible(true);
            if (!_visible) return;
        }

        _settingsUiVisible = visible;
        _settings.PanelVisible = visible;
        if (!visible)
        {
            _pointerPx = null;
            _hoverId = null;
            _resizing = false;
            _draggingHandle = false;
        }

        // SteamVR owns the controller laser for overlays: legacy
        // GetControllerState returns no buttons, so the surface takes
        // simulated mouse events. The interactive flag keeps the laser on
        // while the UI is shown even when the dashboard is closed.
        Log($"SetOverlayInputMethod(green) -> {OpenVR.Overlay.SetOverlayInputMethod(_handle, visible ? VROverlayInputMethod.Mouse : VROverlayInputMethod.None)}");
        Log($"SetOverlayFlag(green, interactive={visible}) -> {OpenVR.Overlay.SetOverlayFlag(_handle, VROverlayFlags.MakeOverlaysInteractiveIfVisible, visible)}");

        SaveSettings();
        UpdatePanelButton();
        ApplyTransform();
        RedrawUi(force: true);
    }

    // ---------- drawing ----------

    private void UploadRaw(ulong handle, byte[] rgba, int w, int h)
    {
        var pinned = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try
        {
            var err = OpenVR.Overlay.SetOverlayRaw(handle, pinned.AddrOfPinnedObject(), (uint)w, (uint)h, 4);
            _rawUploadCount++;
            if (err != EVROverlayError.None)
                Log($"SetOverlayRaw(handle={handle} {w}x{h}) -> {err} (upload #{_rawUploadCount})");
        }
        finally
        {
            pinned.Free();
        }
    }

    /// <summary>
    /// Presents a bitmap on an overlay. Prefers the D3D11 shared-texture
    /// path (flicker-free continuous updates, like OVR Advanced Settings);
    /// falls back to SetOverlayRaw when D3D is unavailable.
    /// </summary>
    private void UploadSurface(ulong handle, D3DOverlayTexture texture, Bitmap bitmap)
    {
        var bgra = BitmapToBgra(bitmap);
        if (_d3dPath != false && texture.Upload(handle, bgra, bitmap.Width, bitmap.Height))
        {
            if (_d3dPath == null) Log("texture path: D3D11 shared texture");
            _d3dPath = true;
            return;
        }
        if (_d3dPath == null) Log("texture path: SetOverlayRaw fallback");
        _d3dPath = false;
        // BGRA -> RGBA for SetOverlayRaw
        for (int i = 0; i < bgra.Length; i += 4)
            (bgra[i], bgra[i + 2]) = (bgra[i + 2], bgra[i]);
        UploadRaw(handle, bgra, bitmap.Width, bitmap.Height);
    }

    /// <summary>
    /// Redraws the green-screen texture (key color, plus settings UI and
    /// border frame while shown) and the dashboard copy. SetOverlayRaw
    /// blinks per write and SteamVR stops accepting it after roughly 200
    /// calls per process, so identical states are skipped, redraws are
    /// throttled, and drags defer the upload until release.
    /// </summary>
    private void RedrawUi(bool force = false, bool deferUpload = false)
    {
        if (!_connected) return;
        if (Math.Abs(_lastWidthMeters - (float)_settings.Width) > 0.0001f)
        {
            _lastWidthMeters = (float)_settings.Width;
            OpenVR.Overlay.SetOverlayWidthInMeters(_handle, _lastWidthMeters);
        }
        if (_d3dPath == false && (deferUpload || (!force && _dragSliderId != null)))
        {
            // Raw fallback only: during a slider drag the physical
            // size/position follows live and the texture updates on release.
            _greenTextureDirty = true;
            return;
        }

        _greenTexH = Math.Clamp(
            (int)Math.Round(PanelTexW * _settings.Height / _settings.Width
                            * CanvasPanelH / PanelTexH), 256, 4096);
        string signature = string.Join("|",
            _settingsUiVisible, _visible, _settings.Circle, _settings.Upright,
            _settings.Width.ToString("F2"), _settings.Height.ToString("F2"),
            _settings.Distance.ToString("F2"), _settings.AlphaPercent.ToString("F0"),
            _settings.ColorArgb, _greenTexH,
            _d3dPath == false ? "" : (_hoverId ?? ""),
            _d3dPath == false ? "" : (_heldButtonId ?? ""),
            _d3dPath == false ? "" : (_draggingHandle.ToString() + _draggingRotate));
        if (!force && signature == _lastUiSignature) return;
        if (!force && (DateTime.Now - _lastUiUploadAt).TotalMilliseconds <
            (_d3dPath == false ? 120 : 33))
        {
            _uiRedrawPending = true;
            return;
        }
        _uiRedrawPending = false;
        _lastUiUploadAt = DateTime.Now;
        _lastUiSignature = signature;
        _greenTextureDirty = false;

        // Green screen: key color shape, with the settings UI inside it.
        using (var bitmap = new Bitmap(PanelTexW, _greenTexH, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                // Panel coordinates: green screen is 0..1024 x 0..680, the
                // move handle sits above it at negative y in the margin.
                g.ScaleTransform(1f, (float)_greenTexH / CanvasPanelH);
                g.TranslateTransform(0, CanvasMargin);
                using var keyBrush = new SolidBrush(Color.FromArgb(_settings.ColorArgb));
                g.FillRectangle(keyBrush, 0, 0, PanelTexW, PanelTexH);

                if (_settingsUiVisible)
                {
                    using (var backing = new SolidBrush(Color.FromArgb(175, 26, 32, 44)))
                        g.FillRectangle(backing, 0, 0, PanelTexW, PanelTexH);
                    DrawUiElements(g);

                    // Border frame around the green screen (draggable).
                    using var framePen = new Pen(Color.Cyan, 10);
                    g.DrawRectangle(framePen, 5, 5, PanelTexW - 10, PanelTexH - 10);

                    DrawHandle(g);
                }
            }
            UploadSurface(_handle, _greenTexture, bitmap);
            if (_lastMouseScaleH != _greenTexH)
            {
                _lastMouseScaleH = _greenTexH;
                var scale = new HmdVector2_t { v0 = PanelTexW, v1 = _greenTexH };
                OpenVR.Overlay.SetOverlayMouseScale(_handle, ref scale);
            }
        }

        // Dashboard copy (plain UI on dark background).
        bool dashboardVisible = _dashboardHandle != OpenVR.k_ulOverlayHandleInvalid &&
                                OpenVR.Overlay.IsDashboardVisible();
        string thumbSignature = string.Join("|", _visible, _settings.Circle,
            _settings.Width.ToString("F2"), _settings.Height.ToString("F2"),
            _settings.ColorArgb);
        bool thumbStale = _thumbnailHandle != OpenVR.k_ulOverlayHandleInvalid &&
                          thumbSignature != _lastThumbSignature;
        if (dashboardVisible || thumbStale)
        {
            using var bitmap = new Bitmap(PanelTexW, PanelTexH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.FromArgb(255, 26, 32, 44));
                DrawUiElements(g);
            }
            if (dashboardVisible)
                UploadSurface(_dashboardHandle, _dashboardTexture, bitmap);
            if (thumbStale)
            {
                _lastThumbSignature = thumbSignature;
                UploadRaw(_thumbnailHandle, BitmapToRgba(bitmap), PanelTexW, PanelTexH);
            }
        }
    }

    private void DrawHandle(Graphics g)
    {
        bool active = _draggingHandle || _hoverId == "handle";
        using var bg = new SolidBrush(active
            ? Color.FromArgb(255, 0, 150, 180)
            : Color.FromArgb(230, 38, 52, 72));
        using var border = new Pen(Color.Cyan, 4);
        g.FillRectangle(bg, HandleRect);
        g.DrawRectangle(border, HandleRect.X, HandleRect.Y, HandleRect.Width, HandleRect.Height);
        using var font = new Font("Yu Gothic UI", 26, DrawingFontStyle.Bold);
        using var white = new SolidBrush(Color.White);
        var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };
        g.DrawString("≡ 移動（前後も可）", font, white, HandleRect, format);
        bool rotateActive = _draggingRotate || _hoverId == "rotate";
        using var rotateBg = new SolidBrush(rotateActive
            ? Color.FromArgb(255, 180, 110, 0)
            : Color.FromArgb(230, 72, 52, 38));
        using var rotateBorder = new Pen(Color.Orange, 4);
        g.FillRectangle(rotateBg, RotateRect);
        g.DrawRectangle(rotateBorder, RotateRect.X, RotateRect.Y, RotateRect.Width, RotateRect.Height);
        g.DrawString("⟳ 回転", font, white, RotateRect, format);
    }

    private void DrawUiElements(Graphics g)
    {
        using var titleFont = new Font("Yu Gothic UI", 34, DrawingFontStyle.Bold);
        using var font = new Font("Yu Gothic UI", 25, DrawingFontStyle.Bold);
        using var smallFont = new Font("Yu Gothic UI", 21);
        using var white = new SolidBrush(Color.White);
        using var gray = new SolidBrush(Color.FromArgb(180, 195, 215));
        var centerFormat = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };

        g.DrawString("RealOverlay 設定", titleFont, white, 40, 18);
        g.DrawString("両グリップ: 設定UI開閉　枠線: リサイズ　上のハンドル: 移動",
            smallFont, gray, 380, 30);

        string[] help =
        {
            "・両グリップ同時押し: 設定UIの表示 / 非表示",
            "・上のハンドルを掴む: ポインタ位置へ移動（前後プッシュ/プルで奥行き、回転でYaw/Pitch）",
            "・枠線をドラッグ: サイズ変更",
            "・位置の微調整（XYZ / Yaw / Pitch / Roll / 垂直配置）はデスクトップGUIから",
        };
        for (int i = 0; i < help.Length; i++)
            g.DrawString(help[i], smallFont, gray, 40, 260 + i * 32);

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
    }

    private static byte[] BitmapToBgra(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bgra = new byte[bitmap.Width * bitmap.Height * 4];
            for (int y = 0; y < bitmap.Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, bgra,
                    y * bitmap.Width * 4, bitmap.Width * 4);
            return bgra;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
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
            bool dashboardVisible = OpenVR.Overlay.IsDashboardVisible();
            if (dashboardVisible && !_dashboardWasVisible) RedrawUi(force: true);
            _dashboardWasVisible = dashboardVisible;
            // Sort order alone does not keep a world overlay behind the
            // SteamVR dashboard (it occludes by depth when closer), so
            // hide the green screen while the dashboard is open and
            // restore it when the dashboard closes.
            if (dashboardVisible && _visible && !_hiddenForDashboard)
            {
                OpenVR.Overlay.HideOverlay(_handle);
                _hiddenForDashboard = true;
                Log("dashboard open -> green hidden");
            }
            else if (!dashboardVisible && _hiddenForDashboard)
            {
                _hiddenForDashboard = false;
                if (_visible) OpenVR.Overlay.ShowOverlay(_handle);
                Log("dashboard closed -> green restored");
            }
            if (_uiRedrawPending) RedrawUi();
            if (_settingsUiVisible) PollOverlayMouseEvents(_handle, fromGreen: true);
            PollOverlayMouseEvents(_dashboardHandle, fromGreen: false);
            PollInputActions();
            if (_draggingHandle && (_mouseDown || _actionDown))
                ApplyHandlePoseDrag();
            if (_draggingRotate && (_mouseDown || _actionDown))
                ApplyRotateDrag();
            // If the button-up event was lost (released off-panel), do not
            // leave a button stuck in the held/repeating state.
            if (_mouseDown && !_actionDown && !_draggingHandle && !_draggingRotate && !_resizing
                && _dragSliderId == null &&
                (DateTime.Now - _lastMouseEventAt).TotalMilliseconds > 1200)
            {
                Log("mouse down stuck -> synthesized up");
                _mouseDown = false;
                HandlePointer(_pointerPx, down: false, up: true, held: false, fromGreen: true);
            }
            if ((_mouseDown || _actionDown) && _pointerPx != null)
                HandlePointer(_pointerPx, down: false, up: false, held: true, fromGreen: true);
        }
        catch
        {
            // SteamVR may have exited; the event timer reports the disconnect.
        }
    }

    private void PollOverlayMouseEvents(ulong handle, bool fromGreen)
    {
        if (handle == OpenVR.k_ulOverlayHandleInvalid) return;
        var vrEvent = new VREvent_t();
        while (OpenVR.Overlay.PollNextOverlayEvent(
                   handle, ref vrEvent, (uint)Marshal.SizeOf<VREvent_t>()))
        {
            var type = (EVREventType)vrEvent.eventType;
            if (type is not (EVREventType.VREvent_MouseMove
                or EVREventType.VREvent_MouseButtonDown
                or EVREventType.VREvent_MouseButtonUp))
                continue;
            // Mouse event coords are GL space: bottom-left of the texture is
            // (0,0), scaled by the overlay mouse scale. Convert to the
            // 1024x680 panel coordinate space the UI layout uses.
            float texH = fromGreen ? _greenTexH : PanelTexH;
            float mx = vrEvent.data.mouse.x, my = vrEvent.data.mouse.y;
            if (mx <= 1.5f && my <= 1.5f) { mx *= PanelTexW; my *= texH; }
            var point = new PointF(mx, fromGreen
                ? (texH - my) / texH * CanvasPanelH - CanvasMargin
                : (texH - my) / texH * PanelTexH);
            // Click edges come from mouse events (the trigger action does
            // not update while the laser owns input), but the position
            // comes from the controller ray: mouse-event coordinates do
            // not match the visual pointer, which broke border/handle
            // grabbing while large buttons still worked.
            if (fromGreen) _lastMousePoint = point;
            // The mouse event itself names the operating controller:
            // always use that controller's ray point and position values
            // for hover, click and drag, never the other hand's.
            uint operating = vrEvent.trackedDeviceIndex;
            if (fromGreen && _settingsUiVisible &&
                operating < OpenVR.k_unMaxTrackedDeviceCount &&
                OpenVR.System.GetTrackedDeviceClass(operating) == ETrackedDeviceClass.Controller)
            {
                _lastRayControllerIndex = operating;
                _pointerControllerIndex = operating;
                if (_rayHitPoints.TryGetValue(operating, out var opPoint))
                    point = opPoint;
            }
            else if (fromGreen && _settingsUiVisible && _pointerPx is { } rayPoint &&
                (DateTime.Now - _lastRayHitAt).TotalMilliseconds < 300)
                point = rayPoint;
            bool down = type == EVREventType.VREvent_MouseButtonDown && !_mouseDown;
            bool up = type == EVREventType.VREvent_MouseButtonUp;
            _lastMouseEventAt = DateTime.Now;
            if (down) Log($"mouse down at {point} button={vrEvent.data.mouse.button} handle={handle}");
            if (up) Log($"mouse up at {point} handle={handle}");
            HandlePointer(point,
                down: down && !_actionDown,
                up: up && !_actionDown,
                held: down || _mouseDown || _actionDown,
                fromGreen: fromGreen);
            if (type == EVREventType.VREvent_MouseButtonDown) _mouseDown = true;
            if (up) _mouseDown = false;
        }
    }

    private void HandlePointer(PointF? point, bool down, bool up, bool held, bool fromGreen)
    {
        _pointerPx = point;
        var elements = PanelElements();
        var hit = point is { } p
            ? elements.FirstOrDefault(e => e.Rect.Contains(p))
            : null;
        _hoverId = fromGreen && _settingsUiVisible && point is { } hp && HandleHitRect.Contains(hp)
            ? "handle"
            : fromGreen && _settingsUiVisible && point is { } rp2 && RotateHitRect.Contains(rp2)
                ? "rotate"
                : hit?.Id;

        if (down && fromGreen && _settingsUiVisible && point is { } rdp && RotateHitRect.Contains(rdp))
        {
            StartRotateDrag();
        }
        else if (down && fromGreen && _settingsUiVisible && point is { } hdp && HandleHitRect.Contains(hdp))
        {
            StartHandleDrag(hdp);
        }
        else if (down && fromGreen && _settingsUiVisible && point is { } dp && IsBorderPoint(dp))
        {
            _resizing = true;
            // Only the nearest edge (by physical distance) resizes, so a
            // side drag never also changes the height and vice versa.
            double dLeft = dp.X / PanelTexW * _settings.Width;
            double dRight = (PanelTexW - dp.X) / PanelTexW * _settings.Width;
            double dTop = dp.Y / PanelTexH * _settings.Height;
            double dBottom = (PanelTexH - dp.Y) / PanelTexH * _settings.Height;
            double nearest = Math.Min(Math.Min(dLeft, dRight), Math.Min(dTop, dBottom));
            _resizeLeft = nearest == dLeft;
            _resizeRight = nearest == dRight;
            _resizeTop = nearest == dTop;
            _resizeBottom = nearest == dBottom;
            _resizeStartPoint = dp;
            _resizeStartWidth = _settings.Width;
            _resizeStartHeight = _settings.Height;
            _resizeStartCenter = new Vec3(_settings.PosX, _settings.PosY, _settings.PosZ);
            _resizeControllerIndex = _lastRayControllerIndex;
            (_resizeBasisRight, _resizeBasisUp, _resizeBasisBack) =
                BasisFromEuler(_settings.Yaw, _settings.Pitch, _settings.Roll);
            _resizeHasRay = TryGetControllerRay(_resizeControllerIndex, out var rOrigin, out var rDir)
                && RayPlaneHit(rOrigin, rDir, _resizeStartCenter, _resizeBasisBack, out _resizeStartHit);
            Log($"border resize start L={_resizeLeft} R={_resizeRight} T={_resizeTop} B={_resizeBottom}");
        }
        else if (down && hit != null)
        {
            if (hit.IsSlider)
            {
                _dragSliderId = hit.Id;
                _sliderControllerIndex = _lastRayControllerIndex;
                (_sliderRight, _, _sliderBack) =
                    BasisFromEuler(_settings.Yaw, _settings.Pitch, _settings.Roll);
                _sliderCenter = new Vec3(_settings.PosX, _settings.PosY, _settings.PosZ);
                _sliderStartRatio = Math.Clamp(
                    (point!.Value.X - hit.Rect.X) / hit.Rect.Width, 0, 1);
                _sliderTrackWorld = hit.Rect.Width / PanelTexW * _settings.Width;
                _sliderHasRay = TryGetControllerRay(_sliderControllerIndex, out var sOrigin, out var sDir)
                    && RayPlaneHit(sOrigin, sDir, _sliderCenter, _sliderBack, out _sliderStartHit);
                ApplySlider(hit, point!.Value);
            }
            else
            {
                _heldButtonId = hit.Id;
                Log($"button down: {hit.Id}");
                _heldSince = DateTime.Now;
                _lastRepeat = DateTime.Now;
                ActivateButton(hit.Id);
            }
        }
        else if (held && _draggingHandle &&
                 _handleControllerIndex >= OpenVR.k_unMaxTrackedDeviceCount && point is { } mp)
        {
            ApplyHandlePlaneMove(mp);
        }
        else if (held && _resizing && point is { } rp)
        {
            ApplyBorderResize(rp);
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
            if (_resizing)
            {
                _resizing = false;
                Log($"border resize end {_settings.Width:F2}x{_settings.Height:F2} m");
            }
            if (_draggingRotate)
            {
                _draggingRotate = false;
                Log($"rotate end yaw={_settings.Yaw:F1} pitch={_settings.Pitch:F1}");
                RedrawUi(force: true);
            }
            if (_draggingHandle)
            {
                _draggingHandle = false;
                Log($"handle move end pos=({_settings.PosX:F2},{_settings.PosY:F2},{_settings.PosZ:F2})");
                RedrawUi(force: true);
            }
            if (_greenTextureDirty) RedrawUi(force: true);
            SaveSettings();
        }
        RedrawUi();
    }

    private static bool IsBorderPoint(PointF p) =>
        p.X < BorderZone || p.X > PanelTexW - BorderZone ||
        p.Y < BorderZone || p.Y > PanelTexH - BorderZone;

    private void StartHandleDrag(PointF point)
    {
        _draggingHandle = true;
        _handleStartPoint = point;
        _handleStartCenter = new Vec3(_settings.PosX, _settings.PosY, _settings.PosZ);
        _handleControllerIndex = _lastRayControllerIndex;
        if (!TryGetControllerPos(_handleControllerIndex, out _handleGrabControllerPos))
        {
            // Fall back to whichever controller is nearest the green screen.
            _handleControllerIndex = OpenVR.k_unMaxTrackedDeviceCount;
            double best = double.MaxValue;
            for (uint i = 1; i < OpenVR.k_unMaxTrackedDeviceCount; i++)
            {
                if (OpenVR.System.GetTrackedDeviceClass(i) != ETrackedDeviceClass.Controller)
                    continue;
                if (!TryGetControllerPos(i, out var pos)) continue;
                double d = (pos + _handleStartCenter * -1).Length;
                if (d < best)
                {
                    best = d;
                    _handleControllerIndex = i;
                    _handleGrabControllerPos = pos;
                }
            }
        }
        _handleGrabOffset = new Vec3(0, 0, 0);
        _handleStartYaw = _settings.Yaw;
        _handleStartPitch = _settings.Pitch;
        if (TryGetControllerRay(_handleControllerIndex, out var rayOrigin, out var rayDir))
        {
            (_handleGrabCtrlYaw, _handleGrabCtrlPitch) = ControllerYawPitch(rayDir);
            var (right0, up0, back0) = BasisFromEuler(_settings.Yaw, _settings.Pitch, _settings.Roll);
            _handleStartBack = back0;
            _handleStartRight = right0;
            _handleStartUp = up0;
            _handleGrabDistance = Math.Max(0.1,
                (_handleStartCenter + _handleGrabControllerPos * -1).Length);
            // Calibrate the pointer ray from the actual grab point:
            // the device -Z axis is not the laser direction (left hand
            // hit y=2.78 for a handle at y=1.10 in the log), so derive
            // the direction from controller origin to the grabbed point
            // and rotate it by the controller's rotation delta.
            var pointerWorld = _handleStartCenter
                + right0 * ((point.X / PanelTexW - 0.5) * _settings.Width)
                + up0 * ((0.5 - point.Y / PanelTexH) * _settings.Height);
            _grabPointerDir = (pointerWorld + rayOrigin * -1).Normalized();
            if (TryGetControllerQuat(_handleControllerIndex, out var gq))
                _grabQuat = gq;
            var handleCenter = _handleStartCenter + HandleOffsetFromCenter(up0);
            if (RayPlaneHit(rayOrigin, _grabPointerDir, _handleStartCenter, back0, out var hit))
            {
                _handleGrabOffset = handleCenter + hit * -1;
                Log($"handle grab point=({point.X:F0},{point.Y:F0}) " +
                    $"hit=({hit.X:F3},{hit.Y:F3},{hit.Z:F3}) " +
                    $"handleCenter=({handleCenter.X:F3},{handleCenter.Y:F3},{handleCenter.Z:F3}) " +
                    $"offset=({_handleGrabOffset.X:F3},{_handleGrabOffset.Y:F3},{_handleGrabOffset.Z:F3}) " +
                    $"texH={_greenTexH}");
            }
        }
        Log($"handle drag start controller={_handleControllerIndex} " +
            $"role={OpenVR.System.GetControllerRoleForTrackedDeviceIndex(_handleControllerIndex)} " +
            $"size={_settings.Width:F2}x{_settings.Height:F2} yaw={_settings.Yaw:F1} pitch={_settings.Pitch:F1} " +
            $"pos=({_settings.PosX:F2},{_settings.PosY:F2},{_settings.PosZ:F2})");
        RedrawUi(force: true);
    }

    private bool TryGetControllerPos(uint index, out Vec3 pos)
    {
        pos = new Vec3(0, 0, 0);
        if (index >= OpenVR.k_unMaxTrackedDeviceCount) return false;
        var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        OpenVR.System.GetDeviceToAbsoluteTrackingPose(
            ETrackingUniverseOrigin.TrackingUniverseStanding, 0f, poses);
        if (!poses[index].bPoseIsValid) return false;
        var m = poses[index].mDeviceToAbsoluteTracking;
        pos = new Vec3(m.m3, m.m7, m.m11);
        return true;
    }

    private bool TryGetControllerRay(uint index, out Vec3 origin, out Vec3 direction)
    {
        origin = new Vec3(0, 0, 0);
        direction = new Vec3(0, 0, -1);
        if (index >= OpenVR.k_unMaxTrackedDeviceCount) return false;
        var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        OpenVR.System.GetDeviceToAbsoluteTrackingPose(
            ETrackingUniverseOrigin.TrackingUniverseStanding, 0f, poses);
        if (!poses[index].bPoseIsValid) return false;
        var m = poses[index].mDeviceToAbsoluteTracking;
        origin = new Vec3(m.m3, m.m7, m.m11);
        direction = new Vec3(-m.m2, -m.m6, -m.m10).Normalized();
        return true;
    }

    private bool TryGetControllerQuat(uint index,
        out (double X, double Y, double Z, double W) quat)
    {
        quat = (0, 0, 0, 1);
        if (index >= OpenVR.k_unMaxTrackedDeviceCount) return false;
        var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        OpenVR.System.GetDeviceToAbsoluteTrackingPose(
            ETrackingUniverseOrigin.TrackingUniverseStanding, 0f, poses);
        if (!poses[index].bPoseIsValid) return false;
        var m = poses[index].mDeviceToAbsoluteTracking;
        double trace = m.m0 + m.m5 + m.m10;
        if (trace > 0)
        {
            double t = Math.Sqrt(trace + 1) * 2;
            quat = ((m.m9 - m.m6) / t, (m.m2 - m.m8) / t, (m.m4 - m.m1) / t, t / 4);
        }
        else if (m.m0 > m.m5 && m.m0 > m.m10)
        {
            double t = Math.Sqrt(1 + m.m0 - m.m5 - m.m10) * 2;
            quat = (t / 4, (m.m1 + m.m4) / t, (m.m2 + m.m8) / t, (m.m9 - m.m6) / t);
        }
        else if (m.m5 > m.m10)
        {
            double t = Math.Sqrt(1 + m.m5 - m.m0 - m.m10) * 2;
            quat = ((m.m1 + m.m4) / t, t / 4, (m.m6 + m.m9) / t, (m.m2 - m.m8) / t);
        }
        else
        {
            double t = Math.Sqrt(1 + m.m10 - m.m0 - m.m5) * 2;
            quat = ((m.m2 + m.m8) / t, (m.m6 + m.m9) / t, t / 4, (m.m4 - m.m1) / t);
        }
        return true;
    }

    private static (double X, double Y, double Z, double W) QuatMul(
        (double X, double Y, double Z, double W) a,
        (double X, double Y, double Z, double W) b) => (
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    private static Vec3 QuatRotate(
        (double X, double Y, double Z, double W) q, Vec3 v)
    {
        var u = new Vec3(q.X, q.Y, q.Z);
        return v + Vec3.Cross(u, Vec3.Cross(u, v) + v * q.W) * 2;
    }

    private Vec3 HandleOffsetFromCenter(Vec3 up) =>
        up * ((PanelTexH / 2.0 - (HandleRect.Y + HandleRect.Height / 2.0))
              / PanelTexH * _settings.Height);

    private static double Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    /// <summary>Yaw/pitch of the controller pointing direction, in the same
    /// convention as the green screen's Yaw/Pitch settings.</summary>
    private static (double Yaw, double Pitch) ControllerYawPitch(Vec3 forward) =>
        (RadToDeg(Math.Atan2(-forward.X, -forward.Z)),
         RadToDeg(Math.Asin(Math.Clamp(forward.Y, -1, 1))));

    private static double WrapDegrees(double deg)
    {
        while (deg > 180) deg -= 360;
        while (deg < -180) deg += 360;
        return deg;
    }

    private static bool RayPlaneHit(Vec3 origin, Vec3 direction,
        Vec3 planePoint, Vec3 planeNormal, out Vec3 hit)
    {
        hit = planePoint;
        double denom = Dot(direction, planeNormal);
        if (Math.Abs(denom) < 1e-6) return false;
        double t = Dot(planePoint + origin * -1, planeNormal) / denom;
        if (t < 0) return false;
        hit = origin + direction * t;
        return true;
    }

    private void StartRotateDrag()
    {
        _draggingRotate = true;
        _handleControllerIndex = _lastRayControllerIndex;
        _handleStartYaw = _settings.Yaw;
        _handleStartPitch = _settings.Pitch;
        if (TryGetControllerRay(_handleControllerIndex, out _, out var rayDir))
            (_handleGrabCtrlYaw, _handleGrabCtrlPitch) = ControllerYawPitch(rayDir);
        Log($"rotate drag start controller={_handleControllerIndex}");
        RedrawUi(force: true);
    }

    private void ApplyRotateDrag()
    {
        if (!TryGetControllerRay(_handleControllerIndex, out _, out var direction))
            return;
        var (ctrlYaw, ctrlPitch) = ControllerYawPitch(direction);
        _settings.Yaw = _handleStartYaw + WrapDegrees(ctrlYaw - _handleGrabCtrlYaw);
        _settings.Pitch = Math.Clamp(
            _handleStartPitch + (ctrlPitch - _handleGrabCtrlPitch), -89, 89);
        ApplyTransform();
        SyncDesktopControls();
    }

    /// <summary>
    /// While the handle is held it follows the controller's pointer (laser)
    /// position: the grab point stays under the laser as the controller
    /// rotates/moves. Pushing the controller forward still moves the green
    /// screen away and pulling back brings it closer, by shifting the
    /// drag plane along its normal.
    /// </summary>
    private void ApplyHandlePoseDrag()
    {
        if (!TryGetControllerRay(_handleControllerIndex, out var origin, out var direction))
            return;
        // Move handle does not rotate (rotation is the rotate handle).
        // Follow the native controller pointer: its ray hit in panel
        // coordinates (no mouse-event coordinates), converted to a world
        // point on the overlay, moving the center so the handle stays
        // under that point.
        // No depth from controller position: swinging the controller
        // moves its origin along an arc, which leaked into depth and
        // turned sideways drags into push/pull (left hand especially).
        double depthShift = 0;
        var center = new Vec3(_settings.PosX, _settings.PosY, _settings.PosZ);
        // Native pointer world point: intersect the operating
        // controller's ray with the drag-start plane directly (the
        // recorded hit points stop updating once the pointer leaves
        // the panel bounds, which froze left-hand drags).
        var pointerDir = direction;
        if (TryGetControllerQuat(_handleControllerIndex, out var cq))
        {
            var delta = QuatMul(cq, (_grabQuat.X * -1, _grabQuat.Y * -1, _grabQuat.Z * -1, _grabQuat.W));
            pointerDir = QuatRotate(delta, _grabPointerDir);
        }
        if (RayPlaneHit(origin, pointerDir, _handleStartCenter, _handleStartBack, out var hit))
        {
            var (_, up, _) = BasisFromEuler(_settings.Yaw, _settings.Pitch, _settings.Roll);
            var handleWorld = center + HandleOffsetFromCenter(up);
            center += hit + _handleGrabOffset + handleWorld * -1;
        }
        double centerDepth = Dot(center + _handleStartCenter * -1, _handleStartBack);
        center += _handleStartBack * (depthShift - centerDepth);
        if (Math.Abs(center.X - _settings.PosX) < 0.001 &&
            Math.Abs(center.Y - _settings.PosY) < 0.001 &&
            Math.Abs(center.Z - _settings.PosZ) < 0.001 &&
            Math.Abs(WrapDegrees(_settings.Yaw - _lastAppliedYaw)) < 0.05 &&
            Math.Abs(_settings.Pitch - _lastAppliedPitch) < 0.05)
            return;
        _lastAppliedYaw = _settings.Yaw;
        _lastAppliedPitch = _settings.Pitch;
        _settings.PosX = center.X;
        _settings.PosY = center.Y;
        _settings.PosZ = center.Z;
        ApplyTransform();
        SyncDesktopControls();
    }

    private void ApplyHandlePlaneMove(PointF point)
    {
        var (right, up, _) = BasisFromEuler(_settings.Yaw, _settings.Pitch, _settings.Roll);
        double dxM = (point.X - _handleStartPoint.X) / PanelTexW * _settings.Width;
        double dyM = (point.Y - _handleStartPoint.Y) / PanelTexH * _settings.Height;
        var center = _handleStartCenter + right * dxM + up * (-dyM);
        _settings.PosX = center.X;
        _settings.PosY = center.Y;
        _settings.PosZ = center.Z;
        ApplyTransform();
        SyncDesktopControls();
    }

    private void ApplyBorderResize(PointF point)
    {
        double dxM, dyM;
        if (_resizeHasRay
            && TryGetControllerRay(_resizeControllerIndex, out var origin, out var direction)
            && RayPlaneHit(origin, direction, _resizeStartCenter, _resizeBasisBack, out var hit))
        {
            var delta = hit + _resizeStartHit * -1;
            dxM = Dot(delta, _resizeBasisRight);
            dyM = -Dot(delta, _resizeBasisUp);
        }
        else
        {
            dxM = (point.X - _resizeStartPoint.X) / PanelTexW * _resizeStartWidth;
            dyM = (point.Y - _resizeStartPoint.Y) / PanelTexH * _resizeStartHeight;
        }

        double width = _resizeStartWidth;
        if (_resizeRight) width = _resizeStartWidth + dxM;
        else if (_resizeLeft) width = _resizeStartWidth - dxM;
        width = Math.Clamp(Math.Round(width, 2), 0.2, 4.0);

        double height = _resizeStartHeight;
        if (_resizeBottom) height = _resizeStartHeight + dyM;
        else if (_resizeTop) height = _resizeStartHeight - dyM;
        height = Math.Clamp(Math.Round(height, 2), 0.2, 3.0);

        // Keep the opposite edge fixed by shifting the center.
        var (right, up, _) = BasisFromEuler(_settings.Yaw, _settings.Pitch, _settings.Roll);
        var center = _resizeStartCenter;
        if (_resizeRight) center += right * ((width - _resizeStartWidth) / 2);
        else if (_resizeLeft) center += right * (-(width - _resizeStartWidth) / 2);
        if (_resizeTop) center += up * ((height - _resizeStartHeight) / 2);
        else if (_resizeBottom) center += up * (-(height - _resizeStartHeight) / 2);

        _settings.Width = width;
        _settings.Height = height;
        _settings.PosX = center.X;
        _settings.PosY = center.Y;
        _settings.PosZ = center.Z;
        ApplyTransform();
        RedrawUi(deferUpload: true); // physical width follows; texture on release
        SyncDesktopControls();
    }

    private static bool IsRepeatable(string id) =>
        id.StartsWith("nudge:") || id is "yaw-" or "yaw+" or "pitch-" or "pitch+";

    private void ApplySlider(PanelElement slider, PointF point)
    {
        var (min, max, _, _) = SliderInfo(slider.Id);
        double ratio;
        if (_sliderHasRay && _sliderTrackWorld > 0.001
            && TryGetControllerRay(_sliderControllerIndex, out var origin, out var direction)
            && RayPlaneHit(origin, direction, _sliderCenter, _sliderBack, out var hit))
        {
            double deltaM = Dot(hit + _sliderStartHit * -1, _sliderRight);
            ratio = Math.Clamp(_sliderStartRatio + deltaM / _sliderTrackWorld, 0, 1);
        }
        else
        {
            ratio = Math.Clamp((point.X - slider.Rect.X) / slider.Rect.Width, 0, 1);
        }
        double value = min + (max - min) * ratio;
        switch (slider.Id)
        {
            case "width":
                _settings.Width = Math.Round(value, 2);
                RedrawUi(deferUpload: true);
                break;
            case "height":
                _settings.Height = Math.Round(value, 2);
                RedrawUi(deferUpload: true);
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
            case "upright":
                _settings.Upright = !_settings.Upright;
                break;
            case "panel-close":
                SetSettingsUi(false);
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
        RedrawUi();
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
        ToggleButton.Content = _visible ? "非表示にする" : "表示する";
        UpdatePanelButton();
    }
}
