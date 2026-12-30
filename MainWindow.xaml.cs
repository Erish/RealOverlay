using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DrawingColor = System.Drawing.Color;

namespace RealOverlay;

/// <summary>
/// Numeric input replacing WinForms NumericUpDown (WPF has none): a TextBox
/// that parses on every edit, clamps to [Minimum, Maximum], reformats with
/// the fixed number of decimals on focus loss, and steps with the Up/Down
/// keys and mouse wheel. Invalid intermediate text (empty, "-", "1.") never
/// throws and simply does not raise ValueChanged.
/// </summary>
internal sealed class NumericBox : TextBox
{
    public double Minimum { get; set; }
    public double Maximum { get; set; } = 100;
    public double Step { get; set; } = 1;
    public int Decimals { get; set; }

    private double _value;
    private bool _updatingText;

    public event EventHandler? ValueChanged;

    public double Value
    {
        get => _value;
        set
        {
            double clamped = Math.Min(Maximum, Math.Max(Minimum, value));
            bool changed = clamped != _value;
            _value = clamped;
            SetText(Format(clamped));
            if (changed) ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private string Format(double v) =>
        v.ToString("F" + Decimals, CultureInfo.InvariantCulture);

    private void SetText(string text)
    {
        _updatingText = true;
        Text = text;
        _updatingText = false;
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        base.OnTextChanged(e);
        if (_updatingText) return;
        if (double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
            || double.TryParse(Text, NumberStyles.Float, CultureInfo.CurrentCulture, out v))
        {
            double clamped = Math.Min(Maximum, Math.Max(Minimum, v));
            if (clamped != _value)
            {
                _value = clamped;
                ValueChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        // Snap back to the clamped, fixed-decimal representation.
        SetText(Format(_value));
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Up) { Value = _value + Step; e.Handled = true; }
        else if (e.Key == Key.Down) { Value = _value - Step; e.Handled = true; }
        base.OnPreviewKeyDown(e);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (IsFocused)
        {
            Value = _value + (e.Delta > 0 ? Step : -Step);
            e.Handled = true;
        }
        base.OnMouseWheel(e);
    }
}

/// <summary>Desktop GUI (WPF). OpenVR logic lives in Program.cs / VrControlPanel.cs / InputActions.cs.</summary>
internal sealed partial class MainWindow
{
    private readonly DispatcherTimer _eventTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    private const uint ModAlt = 0x0001, ModControl = 0x0002;
    private const int HotkeyToggle = 1, HotkeyPlace = 2, HotkeyPanel = 3;
    private const uint VkG = 0x47, VkR = 0x52, VkC = 0x43;

    public MainWindow()
    {
        InitializeComponent();

        ApplySettingsToControls();
        WireEvents();

        _eventTimer.Tick += (_, _) => PollEvents();
        Loaded += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(WndProcHook);
            RegisterHotKey(_hwnd, HotkeyToggle, ModControl | ModAlt, VkG);
            RegisterHotKey(_hwnd, HotkeyPlace, ModControl | ModAlt, VkR);
            RegisterHotKey(_hwnd, HotkeyPanel, ModControl | ModAlt, VkC);
            Connect();
            _eventTimer.Start();
            _vrTimer.Start();
        };
        Closing += (_, _) =>
        {
            SaveSettings();
            UnregisterHotKey(_hwnd, HotkeyToggle);
            UnregisterHotKey(_hwnd, HotkeyPlace);
            UnregisterHotKey(_hwnd, HotkeyPanel);
            _hwndSource?.RemoveHook(WndProcHook);
            Disconnect();
        };
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int wmHotkey = 0x0312;
        if (msg == wmHotkey)
        {
            if (wParam.ToInt32() == HotkeyToggle) SetVisible(!_visible);
            else if (wParam.ToInt32() == HotkeyPlace) PlaceInFront(show: true);
            else if (wParam.ToInt32() == HotkeyPanel) ToggleSettingsUi();
        }
        return IntPtr.Zero;
    }

    // ---------- button handlers ----------

    private void OnGreenClick(object sender, RoutedEventArgs e) => SetColor(DrawingColor.FromArgb(0, 255, 0));
    private void OnBlueClick(object sender, RoutedEventArgs e) => SetColor(DrawingColor.FromArgb(0, 0, 255));
    private void OnMagentaClick(object sender, RoutedEventArgs e) => SetColor(DrawingColor.FromArgb(255, 0, 255));

    // WinForms is not referenced (WPF+WinForms together breaks the build
    // with duplicate .resources on SDK 9), so the custom color picker is
    // the Win32 common dialog directly.
    [StructLayout(LayoutKind.Sequential)]
    private struct ChooseColor
    {
        public int StructSize;
        public IntPtr Owner;
        public IntPtr Instance;
        public int RgbResult;
        public IntPtr CustomColors;
        public int Flags;
        public IntPtr CustData;
        public IntPtr Hook;
        public IntPtr TemplateName;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Auto)]
    private static extern bool ChooseColorW(ref ChooseColor cc);

    private static readonly int[] CustomColorBuffer = new int[16];

    private void OnCustomColorClick(object sender, RoutedEventArgs e)
    {
        var current = DrawingColor.FromArgb(_settings.ColorArgb);
        var buffer = GCHandle.Alloc(CustomColorBuffer, GCHandleType.Pinned);
        try
        {
            var cc = new ChooseColor
            {
                StructSize = Marshal.SizeOf<ChooseColor>(),
                Owner = new WindowInteropHelper(this).Handle,
                RgbResult = current.R | (current.G << 8) | (current.B << 16),
                CustomColors = buffer.AddrOfPinnedObject(),
                Flags = 0x00000001 | 0x00000002 // CC_RGBINIT | CC_FULLOPEN
            };
            if (ChooseColorW(ref cc))
                SetColor(DrawingColor.FromArgb(
                    cc.RgbResult & 0xFF, (cc.RgbResult >> 8) & 0xFF, (cc.RgbResult >> 16) & 0xFF));
        }
        finally
        {
            buffer.Free();
        }
    }

    private void OnPlaceClick(object sender, RoutedEventArgs e) => PlaceInFront(show: true);
    private void OnToggleClick(object sender, RoutedEventArgs e) => SetVisible(!_visible);
    private void OnPanelClick(object sender, RoutedEventArgs e) => ToggleSettingsUi();
    private void OnReconnectClick(object sender, RoutedEventArgs e) { Disconnect(); Connect(); }

    // ---------- settings <-> controls ----------

    private void ApplySettingsToControls()
    {
        _suppress = true;
        WidthBox.Value = _settings.Width;
        HeightBox.Value = _settings.Height;
        AlphaBox.Value = _settings.AlphaPercent;
        DistanceBox.Value = _settings.Distance;
        RightOffsetBox.Value = _settings.RightOffset;
        UpOffsetBox.Value = _settings.UpOffset;
        UprightCheck.IsChecked = _settings.Upright;
        PosXBox.Value = _settings.PosX;
        PosYBox.Value = _settings.PosY;
        PosZBox.Value = _settings.PosZ;
        YawBox.Value = _settings.Yaw;
        PitchBox.Value = _settings.Pitch;
        RollBox.Value = _settings.Roll;
        UpdateColorPreview();
        _suppress = false;
    }

    private void UpdateColorPreview()
    {
        var c = DrawingColor.FromArgb(_settings.ColorArgb);
        ColorPreview.Background = new SolidColorBrush(
            System.Windows.Media.Color.FromArgb(c.A, c.R, c.G, c.B));
    }

    private void WireEvents()
    {
        foreach (var n in new[] { WidthBox, HeightBox })
            n.ValueChanged += (_, _) => { if (!_suppress) { ReadShape(); RedrawUi(force: true); SaveSettings(); } };
        AlphaBox.ValueChanged += (_, _) => { if (!_suppress) { ReadShape(); ApplyAlpha(); SaveSettings(); } };
        foreach (var n in new[] { DistanceBox, RightOffsetBox, UpOffsetBox })
            n.ValueChanged += (_, _) => { if (!_suppress) { ReadPlacement(); SaveSettings(); } };
        UprightCheck.Checked += (_, _) => { if (!_suppress) { _settings.Upright = true; SaveSettings(); } };
        UprightCheck.Unchecked += (_, _) => { if (!_suppress) { _settings.Upright = false; SaveSettings(); } };
        foreach (var n in new[] { PosXBox, PosYBox, PosZBox, YawBox, PitchBox, RollBox })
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
        _settings.Width = WidthBox.Value;
        _settings.Height = HeightBox.Value;
        _settings.AlphaPercent = AlphaBox.Value;
    }

    private void ReadPlacement()
    {
        _settings.Distance = DistanceBox.Value;
        _settings.RightOffset = RightOffsetBox.Value;
        _settings.UpOffset = UpOffsetBox.Value;
    }

    private void ReadTransform()
    {
        _settings.PosX = PosXBox.Value;
        _settings.PosY = PosYBox.Value;
        _settings.PosZ = PosZBox.Value;
        _settings.Yaw = YawBox.Value;
        _settings.Pitch = PitchBox.Value;
        _settings.Roll = RollBox.Value;
    }

    private void SetColor(DrawingColor color)
    {
        _settings.ColorArgb = DrawingColor.FromArgb(255, color.R, color.G, color.B).ToArgb();
        UpdateColorPreview();
        RedrawUi(force: true);
        SaveSettings();
    }

    private void SetStatus(string text) => StatusText.Text = text;
}
