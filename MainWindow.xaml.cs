// ============================================================================
// MainWindow.xaml.cs ― デスクトップ側 GUI（WPF）と、その周辺部品
// ----------------------------------------------------------------------------
// 役割:
//   ・NumericBox: WPF に無い数値入力コントロール（WinForms の NumericUpDown 相当）。
//   ・partial class MainWindow（このファイル分）: ウィンドウの初期化、
//     グローバルホットキー、色選択（プリセット＋カスタムダイアログ）、
//     設定（Settings）と画面コントロールの相互反映。
//
// 他ファイルとの関係:
//   MainWindow は partial class で4ファイルに分かれる（全体像は Program.cs 冒頭）。
//   このファイルは「デスクトップ画面からの操作」を受け取り、実際の
//   OpenVR 操作は Program.cs（接続・配置・表示）と VrControlPanel.cs
//   （VR内UIの描画・入力）のメソッドへ委ねる。コントローラーの
//   トリガー/グリップ入力は InputActions.cs。
//   画面レイアウトとコントロール名は MainWindow.xaml が定義し、
//   x:Name がそのままこのクラスのフィールドになる（名前を変えると
//   VrControlPanel.cs 側の参照も含めてコンパイルエラーになる）。
//
// 重要な約束:
//   ・設定変更の流れは「コントロール→Settings へ読み取り→反映→SaveSettings」。
//     プログラムからコントロールへ書き戻すときは _suppress（Program.cs）で
//     イベントを止め、書き戻しが変更イベントとして跳ね返らないようにする。
//   ・WinForms は参照しない。WPF と WinForms を併用すると .NET SDK 9 で
//     .resources の重複により MSB3577 が出てビルドできないため、
//     数値入力は自前の NumericBox、色選択は comdlg32 の Win32 共通ダイアログを
//     直接呼ぶ形にしている。安易に WinForms 参照を戻さないこと。
// ============================================================================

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
/// 数値入力コントロール。WPF には NumericUpDown が無く、WinForms 参照も
/// できない（ファイル冒頭参照）ため TextBox を継承して自前実装したもの。
/// 仕様:
///   ・入力のたびに解析し、[Minimum, Maximum] にクランプして即座に反映する。
///   ・編集中の不完全な文字列（空、"-"、"1." 等）では例外を投げず、
///     ValueChanged も発火しない（直前の有効値を保持する）。
///   ・フォーカスを失ったときに、クランプ済み・固定小数桁の表記へ整える。
///   ・上下キーと（フォーカス中の）マウスホイールで Step ずつ増減する。
/// 注意: Value へのプログラム代入でも、値が変われば ValueChanged が発火する。
/// 書き戻し側は _suppress 等で再入を止めること。
/// </summary>
internal sealed class NumericBox : TextBox
{
    // 範囲・刻み・小数桁。既定値は仮のもので、実際の範囲は
    // MainWindow.xaml の各 NumericBox が属性で指定する。
    // これらは通常の CLR プロパティ（依存関係プロパティではない）なので
    // データバインディングはできず、後から Minimum/Maximum を変えても
    // 現在値は再クランプされない（次に Value が設定されたとき効く）。
    public double Minimum { get; set; }
    public double Maximum { get; set; } = 100;
    public double Step { get; set; } = 1;
    public int Decimals { get; set; }

    // _value が値の実体で、Text はその表示。編集中は Text が
    // 不完全な文字列になり得るため、値の取得は必ず Value 経由で行う。
    // _updatingText は「プログラムが Text を書き換えている最中」を示し、
    // OnTextChanged が自分の書き換えに反応して再帰するのを防ぐ。
    private double _value;
    private bool _updatingText;

    /// <summary>クランプ後の値が実際に変わったときだけ発火する。</summary>
    public event EventHandler? ValueChanged;

    /// <summary>
    /// 現在値。設定時はクランプし、表示を固定小数桁に整え、
    /// 値が変わっていれば ValueChanged を発火する。
    /// 初期値0が Minimum 未満の項目（幅など）もあるが、
    /// 起動直後に設定値が代入されて正しい値になる。
    /// </summary>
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

    // 表示は常に小数点 "." の固定表記（InvariantCulture）。
    // ロケール依存の表記にすると、保存値との対応が分かりにくくなるため。
    private string Format(double v) =>
        v.ToString("F" + Decimals, CultureInfo.InvariantCulture);

    private void SetText(string text)
    {
        _updatingText = true;
        Text = text;
        _updatingText = false;
    }

    /// <summary>
    /// 手入力の解析。まず InvariantCulture、次に現在のカルチャで試す
    /// （小数点にカンマを使う環境でも入力できるように）。
    /// クランプは値だけに行い、編集中の文字列は書き換えない
    /// （上限を超えて打っても表示はそのままで、フォーカスを失ったときに整う）。
    /// </summary>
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

    /// <summary>フォーカスを失ったら、クランプ済みの固定小数桁表記へ戻す。</summary>
    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        SetText(Format(_value));
    }

    /// <summary>上下キーで Step ずつ増減する（キャレット移動より優先）。</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Up) { Value = _value + Step; e.Handled = true; }
        else if (e.Key == Key.Down) { Value = _value - Step; e.Handled = true; }
        base.OnPreviewKeyDown(e);
    }

    /// <summary>
    /// マウスホイールで Step ずつ増減する。フォーカス中だけ反応させ、
    /// 画面上を通過するだけのホイール操作で値が変わらないようにする。
    /// </summary>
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

/// <summary>
/// 本体ウィンドウ（partial）。このファイル分はデスクトップ GUI、
/// ホットキー、色選択、設定とコントロールの相互反映を担う。
/// OpenVR の核は Program.cs、VR内UIは VrControlPanel.cs、
/// コントローラー入力とログは InputActions.cs。
/// </summary>
internal sealed partial class MainWindow
{
    // OpenVR イベント（SteamVR 終了検知など）を100msごとに確認するタイマー。
    // VR入力側の約33msタイマー（_vrTimer）は VrControlPanel.cs にある。
    // どちらも UI スレッドで動くので、OpenVR 呼び出しと GUI 更新の
    // スレッド競合は考えなくてよい。
    private readonly DispatcherTimer _eventTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    // ホットキー登録とウィンドウメッセージ受け取りに使う HWND 一式。
    // ウィンドウが表示される（Loaded）までは有効なハンドルが無い。
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;

    // グローバルホットキー（ウィンドウが非アクティブでも効く）:
    //   Ctrl+Alt+G … グリーンバック表示/非表示
    //   Ctrl+Alt+R … 正面に再配置して表示
    //   Ctrl+Alt+C … VR内設定UIの表示/非表示
    // ID（HotkeyToggle 等）はこのウィンドウ内で一意であればよい。
    // VK コードは G=0x47、R=0x52、C=0x43。RegisterHotKey の戻り値は
    // 見ていないため、他アプリが同じ組み合わせを掴んでいると
    // そのホットキーは無言で効かなくなる（既知の割り切り）。
    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    private const uint ModAlt = 0x0001, ModControl = 0x0002;
    private const int HotkeyToggle = 1, HotkeyPlace = 2, HotkeyPanel = 3;
    private const uint VkG = 0x47, VkR = 0x52, VkC = 0x43;

    /// <summary>
    /// 初期化。順序が重要:
    ///   1. InitializeComponent で XAML のコントロールを生成する。
    ///   2. 設定値をコントロールへ反映してからイベントを配線する
    ///      （反映が変更イベントとして跳ね返らないように。_suppress も併用）。
    ///   3. HWND が必要な処理（ホットキー登録）と SteamVR 接続は Loaded で行う。
    ///      SteamVR 未起動でもウィンドウは開き、ステータスで案内する。
    ///   4. Closing で保存→ホットキー解除→切断の順に後始末する。
    /// </summary>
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

    /// <summary>
    /// ウィンドウメッセージのフック。WM_HOTKEY (0x0312) のときだけ反応し、
    /// wParam の ID で処理を振り分ける。それ以外は素通しする。
    /// </summary>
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

    // ---------- ボタンのハンドラ（XAML の Click と対応） ----------

    // 色プリセット。緑/青/マゼンタはクロマキーの定番色。
    // Virtual Desktop 側のパススルー設定と色を合わせる必要がある。
    private void OnGreenClick(object sender, RoutedEventArgs e) => SetColor(DrawingColor.FromArgb(0, 255, 0));
    private void OnBlueClick(object sender, RoutedEventArgs e) => SetColor(DrawingColor.FromArgb(0, 0, 255));
    private void OnMagentaClick(object sender, RoutedEventArgs e) => SetColor(DrawingColor.FromArgb(255, 0, 255));

    // カスタム色選択は Win32 共通ダイアログ（comdlg32 の ChooseColor）を
    // 直接呼ぶ。WinForms の ColorDialog は使えない: WPF と WinForms を
    // 併用すると .NET SDK 9 で .resources が重複し MSB3577 で
    // ビルドできなくなるため、WinForms 参照自体を外している。
    // 下の構造体は Win32 の CHOOSECOLOR とメモリ配置を一致させる必要があり、
    // フィールドの順序・型（IntPtr のサイズ含む）を変えてはいけない。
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

    // CharSet.Auto により実体は ChooseColorW（Unicode 版）が呼ばれる。
    [DllImport("comdlg32.dll", CharSet = CharSet.Auto)]
    private static extern bool ChooseColorW(ref ChooseColor cc);

    // ダイアログの「カスタムカラー」16色分のバッファ。static にして
    // 開き直しても前回のカスタム色が残るようにする（設定ファイルには保存しない）。
    // ネイティブ側へ渡す間は GCHandle でピン留めし、GC の移動を防ぐ。
    private static readonly int[] CustomColorBuffer = new int[16];

    /// <summary>
    /// カスタム色ダイアログを開く。注意: ChooseColor の色は COLORREF 形式
    /// （0x00BBGGRR）で、Settings の ARGB とバイト順が逆。変換を間違えると
    /// 赤と青が入れ替わる。Flags は CC_RGBINIT（初期色を指定）|
    /// CC_FULLOPEN（最初から詳細表示）。Owner に自ウィンドウを渡して
    /// モーダルにする。キャンセル時は何も変更しない。
    /// </summary>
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

    // 配置・表示・VR設定UI・再接続。再接続は「切断してから接続」で、
    // SteamVR を後から起動した場合や接続が壊れた場合の復旧手段。
    private void OnPlaceClick(object sender, RoutedEventArgs e) => PlaceInFront(show: true);
    private void OnToggleClick(object sender, RoutedEventArgs e) => SetVisible(!_visible);
    private void OnPanelClick(object sender, RoutedEventArgs e) => ToggleSettingsUi();
    private void OnReconnectClick(object sender, RoutedEventArgs e) { Disconnect(); Connect(); }

    // ---------- 設定とコントロールの相互反映 ----------

    /// <summary>
    /// 設定値をデスクトップ GUI へ一括反映する。_suppress で変更イベントを
    /// 止めて行う。Circle / Placed / PanelVisible にはデスクトップ側の
    /// コントロールが無いため、ここでは扱わない（VR内UI側の担当）。
    /// </summary>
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

    /// <summary>
    /// 色プレビューの背景を現在のクロマキー色に合わせる。
    /// DrawingColor（System.Drawing.Color）と WPF の Color は別物なので、
    /// 成分を移し替える。using の別名 DrawingColor はこの衝突回避のため。
    /// </summary>
    private void UpdateColorPreview()
    {
        var c = DrawingColor.FromArgb(_settings.ColorArgb);
        ColorPreview.Background = new SolidColorBrush(
            System.Windows.Media.Color.FromArgb(c.A, c.R, c.G, c.B));
    }

    /// <summary>
    /// コントロール変更時の反映ルール（全て _suppress 中は無視し、最後に保存する）:
    ///   ・幅/高さ … 設定へ読み取り、VR側テクスチャを再描画する。
    ///   ・不透明度 … 設定へ読み取り、オーバーレイのアルファだけ更新する
    ///     （テクスチャ再描画は不要）。
    ///   ・距離/オフセット/垂直化 … 保存のみ。配置済みの面は動かさず、
    ///     次の「正面に配置」で効く。
    ///   ・位置/回転（微調整） … 即座に ApplyTransform で面を動かす。
    ///     手で座標を触った時点で Placed=true とみなす。
    /// </summary>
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

    // 以下の Read〜 は「コントロール→Settings」の読み取り専用ヘルパー。
    // VR内UIから配置や表示を指示されたときも、デスクトップ側の現在値を
    // 正として取り込むために使われる（例: PlaceInFront が ReadPlacement を呼ぶ）。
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

    /// <summary>
    /// クロマキー色を変更する。アルファは 255 固定で保存し、透明度は
    /// AlphaPercent 側で扱う。色が変わるので VR側テクスチャを再描画する。
    /// </summary>
    private void SetColor(DrawingColor color)
    {
        _settings.ColorArgb = DrawingColor.FromArgb(255, color.R, color.G, color.B).ToArgb();
        UpdateColorPreview();
        RedrawUi(force: true);
        SaveSettings();
    }

    /// <summary>デスクトップ画面上部のステータス欄に文言を出す（VR側には出ない）。</summary>
    private void SetStatus(string text) => StatusText.Text = text;
}
