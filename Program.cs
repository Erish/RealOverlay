// ============================================================================
// Program.cs ― エントリポイントと、OpenVR オーバーレイの「核」
// ----------------------------------------------------------------------------
// 役割:
//   ・Program.Main: 単一インスタンス保証と WPF アプリケーションの起動。
//   ・Vec3: OpenVR トラッキング空間で使う最小限の3次元ベクトル演算。
//   ・Settings: %LocalAppData%\RealOverlay\settings.json に保存される設定一式。
//   ・partial class MainWindow（このファイル分）: SteamVR への接続/切断、
//     グリーンバック用オーバーレイの生成、正面配置、絶対座標への固定、
//     表示/非表示、設定の読み書き。
//
// MainWindow は partial class で、責務ごとに4ファイルへ分かれている。
// 同じクラスの断片なので、private フィールドやメソッドはファイル間で
// 自由に参照し合う（コンパイル時は1つのクラスになる）。
//   ・Program.cs        … 本ファイル。接続・配置・表示・設定保存の核。
//   ・MainWindow.xaml.cs… デスクトップ側 WPF GUI、ホットキー、色ダイアログ、
//                          数値入力コントロール NumericBox。
//   ・VrControlPanel.cs … VR内設定UI（グリーンバック内パネルとダッシュボード
//                          オーバーレイ）の描画・レーザー入力・ドラッグ操作、
//                          テクスチャアップロード。
//   ・InputActions.cs   … SteamVR Input（トリガー/グリップのアクション）と
//                          ログ出力（%LocalAppData%\RealOverlay\log.txt）。
//   ほかに D3DOverlayTexture.cs が D3D11 共有テクスチャでの提示を担う
//   （こちらは MainWindow の partial ではなく独立クラス）。
//
// 座標系の約束（全ファイル共通。壊すと配置がまるごとずれる）:
//   ・原点は SteamVR の Standing 原点（ルームスケールの床中心付近）。
//     単位はメートル。X=右、Y=上、Z=手前（視聴者側）。つまり前方＝-Z。
//   ・Settings.PosX/PosY/PosZ は「グリーンバック面の中心」の Standing 座標。
//     設定UI表示中はテクスチャ上部に移動ハンドル用の余白が付くため、
//     オーバーレイ全体（キャンバス）の中心とは一致しない（ApplyTransform 参照）。
//   ・回転 Yaw/Pitch/Roll は度数法。合成順序は BasisFromEuler が定義する
//     R = Ry(yaw) * Rx(pitch) * Rz(roll) で、PlaceInFront のオイラー角抽出と
//     対になっている。片方だけ変えると配置直後に姿勢が跳ねる。
//   ・配置後は SetOverlayTransformAbsolute で空間に固定し、HMD には
//     追従させない（頭を回しても動かないのが本アプリの目的）。
// ============================================================================

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using Valve.VR;

namespace RealOverlay;

/// <summary>エントリポイント。単一インスタンスを保証して WPF を起動する。</summary>
internal static class Program
{
    /// <summary>
    /// 起動処理。WPF は STA スレッド必須のため [STAThread] を外さないこと。
    /// App.xaml は無く、Application を手で作って MainWindow を渡す構成。
    /// </summary>
    [STAThread]
    private static void Main()
    {
        // 単一インスタンス保証（名前付き Mutex）。
        // 2つ目が起動すると同じオーバーレイキー（OverlayKey 等）を取り合い、
        // 既存ハンドルを引き継いだ側の呼び出しが軒並み RequestFailed になる
        // 過去の不具合対策。using 変数なので Mutex は Main が終わるまで
        // （＝ウィンドウが閉じるまで）保持される。早期に Dispose しないこと。
        using var mutex = new Mutex(true, "RealOverlay.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("RealOverlay は既に起動しています。既存のウインドウを使ってください。",
                "RealOverlay", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        // 未処理例外はログ（InputActions.cs の Log）に残すだけ。
        // Dispatcher 側も Handled=true にしていないので、例外を握りつぶして
        // 中途半端な状態で動き続けることはない（記録して落ちる）。
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            MainWindow.Log($"unhandled exception: {e.ExceptionObject}");
        var app = new Application();
        app.DispatcherUnhandledException += (_, e) =>
            MainWindow.Log($"thread exception: {e.Exception}");
        app.Run(new MainWindow());
    }
}

/// <summary>
/// OpenVR トラッキング空間の3次元ベクトル（X=右、Y=上、Z=手前/後方）。
/// double 精度なのは、配置計算を float の丸めに引きずられないため。
/// OpenVR API へ渡す直前（ApplyTransform）で float に落とす。
/// </summary>
internal readonly struct Vec3
{
    public readonly double X, Y, Z;
    public Vec3(double x, double y, double z) { X = x; Y = y; Z = z; }
    public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3 operator *(Vec3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    /// <summary>
    /// 単位ベクトル化。長さがほぼ0なら例外ではなくゼロベクトルを返す。
    /// 呼び出し側は「ゼロが返り得る」前提でフォールバックを用意すること
    /// （例: PlaceInFront の垂直化で真上/真下を向いた場合）。
    /// </summary>
    public Vec3 Normalized()
    {
        double len = Length;
        return len < 1e-9 ? new Vec3(0, 0, 0) : new Vec3(X / len, Y / len, Z / len);
    }
    /// <summary>外積 a×b。右手系（X×Y=Z）で、基底ベクトルの再構成に使う。</summary>
    public static Vec3 Cross(Vec3 a, Vec3 b) => new(
        a.Y * b.Z - a.Z * b.Y,
        a.Z * b.X - a.X * b.Z,
        a.X * b.Y - a.Y * b.X);
}

/// <summary>
/// 永続化される設定一式。System.Text.Json でそのまま
/// %LocalAppData%\RealOverlay\settings.json に読み書きされる。
/// 注意: JSON のキー名はプロパティ名そのもの。プロパティをリネームすると
/// 既存ユーザーの保存値が読めなくなり、その項目だけ既定値に戻る。
/// 項目追加は安全（古い JSON に無ければ初期値が使われる）。
/// </summary>
internal sealed class Settings
{
    // 楕円（円形）表示かどうか。デスクトップ GUI には切替が無く、
    // VR内パネル側（VrControlPanel.cs）から切り替える。
    public bool Circle { get; set; }
    // グリーンバック面の物理サイズ（メートル）。テクスチャ解像度とは別物で、
    // 幅は VrControlPanel.cs の RedrawUi が SetOverlayWidthInMeters に反映する。
    public double Width { get; set; } = 1.2;
    public double Height { get; set; } = 0.8;
    // クロマキー色（ARGB を int に詰めたもの、既定は不透明な緑 0xFF00FF00）。
    // 透明度は AlphaPercent が別途担うため、色のアルファ成分は常に 255 で保存する。
    public int ColorArgb { get; set; } = unchecked((int)0xFF00FF00);
    // 不透明度（%）。ApplyAlpha が SetOverlayAlpha に渡す。
    // クロマキー用途では 100% が前提で、下げるとパススルー側で抜けが悪くなる。
    public double AlphaPercent { get; set; } = 100;
    // 「正面に配置」時のパラメータ: HMD から前方への距離と、右/上方向の
    // オフセット（メートル、+で右/+で上）。配置済みの面を即座には動かさず、
    // 次に PlaceInFront が走ったときにだけ効く。
    public double Distance { get; set; } = 1.5;
    public double RightOffset { get; set; }
    public double UpOffset { get; set; }
    // 配置時に面を垂直に立てるか。true なら頭の傾き（ピッチ/ロール）を
    // 無視して水平方向だけに合わせる。false なら HMD の姿勢そのままに置く。
    public bool Upright { get; set; } = true;
    // 一度でも配置が確定したか。false の間は Pos/Yaw 等が未確定として扱われ、
    // 表示や設定UI表示の前に PlaceInFront が自動で走る。
    public bool Placed { get; set; }
    // グリーンバック面中心の Standing 座標（メートル）。
    // 既定値は原点前方1.5m・高さ1.4m だが、Placed=false の間は使われない。
    public double PosX { get; set; }
    public double PosY { get; set; } = 1.4;
    public double PosZ { get; set; } = -1.5;
    // 面の回転（度）。合成順序と符号は BasisFromEuler / PlaceInFront 参照。
    public double Yaw { get; set; }
    public double Pitch { get; set; }
    public double Roll { get; set; }
    // VR内設定UIを表示していたか。次回接続時にその状態へ復元する。
    // 実際の表示状態は VrControlPanel.cs の _settingsUiVisible が持ち、
    // こちらはその永続化コピー（SetSettingsUi が両方を更新する）。
    public bool PanelVisible { get; set; } = true;
}

/// <summary>
/// 本体ウィンドウ（partial）。このファイル分は OpenVR 接続・配置・表示・
/// 設定保存の核を担う。GUI は MainWindow.xaml.cs、VR内UIは
/// VrControlPanel.cs、コントローラー入力とログは InputActions.cs。
/// </summary>
internal sealed partial class MainWindow
{
    // グリーンバック用オーバーレイのキーと表示名。キーは SteamVR 内で
    // 一意でなければならない。別インスタンスや前回プロセスの残骸と衝突すると
    // CreateOverlay が KeyInUse を返す（その場合は引き継がずエラー表示する）。
    // ダッシュボード用キーは VrControlPanel.cs 側にある。
    private const string OverlayKey = "erish.realoverlay.greenscreen";
    private const string OverlayName = "RealOverlay Green Screen";

    /// <summary>
    /// 設定の実体。コンストラクタ本体より前に読み込まれ、以降は
    /// デスクトップ GUI と VR内UI の双方がこの1個を共有して読み書きする。
    /// 変更したら SaveSettings を呼ぶのが各所の約束（自動保存の仕組みは無い）。
    /// </summary>
    private readonly Settings _settings = LoadSettings();

    // 接続状態の不変条件:
    //   _connected=true の間だけ _handle が有効で、OpenVR API を呼んでよい。
    //   _visible はグリーンバック面自体の表示状態（設定UIの表示状態とは別）。
    //   _suppress は「プログラムからコントロールへ値を書き戻している最中」
    //   を示す再入防止フラグ。ValueChanged 等のハンドラはこれを見て
    //   二重反映（書き戻し→イベント→再保存/再配置のループ）を避ける。
    //   true にしたら必ず false に戻すこと（例外で抜けると GUI が無反応になる）。
    private bool _connected;
    private bool _visible;
    private bool _suppress;
    private ulong _handle = OpenVR.k_ulOverlayHandleInvalid;

    // ---------- OpenVR 接続・配置・表示 ----------

    /// <summary>
    /// SteamVR へ接続し、グリーンバック用オーバーレイを作る。接続済みなら何もしない。
    /// 失敗時は OpenVR.Shutdown してから戻り、「SteamVR 再接続」で
    /// 最初からやり直せる状態に戻す（中途半端に初期化済みのまま残さない）。
    /// SteamVR 未起動でもアプリ自体は起動でき、ステータス表示で案内する。
    /// </summary>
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

            // KeyInUse のとき既存ハンドルを引き継ぐ（FindOverlay 等）ことは
            // しない。引き継いだハンドルへの操作は RequestFailed になるため、
            // エラーとして案内し、単一インスタンス Mutex と合わせて防ぐ。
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
            // NoDashboardTab: この面自体はダッシュボードのタブにしない
            // （設定用ダッシュボードオーバーレイは別に作る）。
            // ソート順は既定の0のままにし、グリーンバックが SteamVR
            // ダッシュボードより手前に描かれないようにする。
            OpenVR.Overlay.SetOverlaySortOrder(_handle, 0);
            ApplyAlpha();
            // 入力アクションとダッシュボードUIは接続のたびに初期化する
            // （再接続でも同じ経路を通る。タイマー配線の二重登録は
            // VrControlPanel.cs 側のフラグで防いでいる）。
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
            // 前回設定UIを開いていたら復元する。SetSettingsUi(true) は
            // 必要なら配置と面の表示まで行う。閉じていた場合は、非表示でも
            // テクスチャだけは最新状態にしておく（次に表示した瞬間に古い絵が
            // 一瞬出るのを防ぐ）。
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

    /// <summary>
    /// 切断処理。未接続なら何もしない（再接続ボタンや終了処理から
    /// 無条件に呼んでよい）。破棄順序は「ダッシュボードUI→グリーンバック→
    /// OpenVR.Shutdown」。SteamVR が先に終了している場合に備え、
    /// 破棄系の例外は握りつぶして状態フラグのリセットを優先する。
    /// </summary>
    private void Disconnect()
    {
        if (!_connected) return;
        DestroyDashboardOverlayUi();
        try
        {
            if (_handle != OpenVR.k_ulOverlayHandleInvalid)
                OpenVR.Overlay.DestroyOverlay(_handle);
        }
        catch { /* SteamVR が既に終了している場合は無視してよい */ }
        _handle = OpenVR.k_ulOverlayHandleInvalid;
        _connected = false;
        _visible = false;
        ToggleButton.Content = "表示する";
        try { OpenVR.Shutdown(); } catch { /* ignore */ }
    }

    /// <summary>
    /// OpenVR イベントのポーリング。MainWindow.xaml.cs の100msタイマーから呼ばれる。
    /// 処理するのは SteamVR 終了（VREvent_Quit）だけで、他のイベントは
    /// 読み捨ててキューを空にする。例外が出たら接続が切れたものとして切断する。
    /// </summary>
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

    /// <summary>
    /// 不透明度（AlphaPercent）をオーバーレイ全体のアルファとして反映する。
    /// 色や形状の描画は VrControlPanel.cs の RedrawUi 側の仕事で、ここでは
    /// テクスチャに触らない。未接続時は設定値だけ保持され、次回接続時に効く。
    /// </summary>
    private void ApplyAlpha()
    {
        if (_connected)
            OpenVR.Overlay.SetOverlayAlpha(_handle, (float)(_settings.AlphaPercent / 100.0));
    }

    /// <summary>
    /// 現在の HMD 姿勢を一度だけ読み取り、その正面（距離・オフセット込み）に
    /// 面を置いて Standing 空間の絶対座標として固定する。
    /// HMD に親子付けはしないので、以降は頭を回転・移動しても面は動かない。
    /// 未接続なら接続を試み、HMD の姿勢が取れなければ何も変えずに案内する。
    /// show=true のときは配置後に表示まで行う。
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

        // HmdMatrix34_t は行優先で、列が基底ベクトルになる:
        //   右=(m0,m4,m8)、上=(m1,m5,m9)、後方=(m2,m6,m10)、位置=(m3,m7,m11)。
        // 後方（back）は面の法線が向く向きで、前方はその逆（-back）。
        // この読み取り方を変えると配置・回転の符号が全て崩れる。
        var m = hmd.mDeviceToAbsoluteTracking;
        var right = new Vec3(m.m0, m.m4, m.m8).Normalized();
        var up = new Vec3(m.m1, m.m5, m.m9).Normalized();
        var back = new Vec3(m.m2, m.m6, m.m10).Normalized();
        var hmdPos = new Vec3(m.m3, m.m7, m.m11);

        // 垂直化: 前方ベクトルを水平面（XZ）に射影してから基底を作り直す。
        // 真上/真下を向いていて射影が潰れる場合は前方を -Z とみなす
        // （Normalized がゼロベクトルを返し得ることへの対処）。
        if (_settings.Upright)
        {
            var forwardH = new Vec3(-back.X, 0, -back.Z);
            if (forwardH.Length < 1e-4) forwardH = new Vec3(0, 0, -1);
            forwardH = forwardH.Normalized();
            back = forwardH * -1;
            right = Vec3.Cross(new Vec3(0, 1, 0), back).Normalized();
            up = Vec3.Cross(back, right).Normalized();
        }

        // 中心位置 = HMD位置 + 前方×距離 + 右×左右オフセット + 上×上下オフセット。
        // オフセットの軸は（垂直化した場合は）垂直化後の基底に沿う。
        var forward = back * -1;
        var center = hmdPos
                     + forward * _settings.Distance
                     + right * _settings.RightOffset
                     + up * _settings.UpOffset;

        _settings.PosX = center.X;
        _settings.PosY = center.Y;
        _settings.PosZ = center.Z;
        // 基底からオイラー角へ戻す。BasisFromEuler の逆変換であり、
        // 式の対応が崩れると配置直後に ApplyTransform で姿勢が跳ねる。
        // Pitch が ±90° 付近では Yaw/Roll が不安定になる（ジンバルロック）が、
        // 面を真上/真下に向ける用途は想定していない。
        _settings.Yaw = RadToDeg(Math.Atan2(back.X, back.Z));
        _settings.Pitch = RadToDeg(Math.Asin(Math.Clamp(-back.Y, -1, 1)));
        _settings.Roll = RadToDeg(Math.Atan2(right.Y, up.Y));
        _settings.Placed = true;

        // 微調整欄へ書き戻す間は _suppress でイベントを止める。
        // 止めないと1項目書き換えるたびに途中状態で ApplyTransform と
        // 保存が走り、配置が暴れる。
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

    // 角度変換。設定と GUI は度、三角関数はラジアン、という境界はここだけ。
    private static double RadToDeg(double r) => r * 180.0 / Math.PI;
    private static double DegToRad(double d) => d * Math.PI / 180.0;

    /// <summary>
    /// オイラー角（度）から回転基底を作る。合成は R = Ry(yaw) * Rx(pitch) * Rz(roll)
    /// で、返り値の各ベクトルが行列の列（右・上・後方）になる。
    /// PlaceInFront の角度抽出と対の定義なので、片方だけ変更しないこと。
    /// </summary>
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

    /// <summary>
    /// 設定の位置（PosX/Y/Z）と回転（Yaw/Pitch/Roll）を、Standing 空間の
    /// 絶対変換としてオーバーレイへ適用する。微調整・ドラッグ移動・
    /// リサイズなど、位置が変わる全経路は最終的にここを通る。
    /// </summary>
    private void ApplyTransform()
    {
        if (!_connected) return;

        var (right, up, back) = BasisFromEuler(_settings.Yaw, _settings.Pitch, _settings.Roll);

        // 設定UI表示中はテクスチャの上部に移動ハンドル用の余白
        // （CanvasMargin、VrControlPanel.cs）が付き、キャンバス全体の中心が
        // グリーンバック面の中心より余白の半分だけ上になる。
        // PosX/Y/Z はあくまで「面の中心」なので、その分だけ中心をずらして
        // 渡す。これを怠ると設定UIの開閉のたびに面が上下に跳ねる。
        // 余白やテクスチャ高さ（PanelTexH）を変えたら、描画側
        // （VrControlPanel.cs の RedrawUi）と必ず揃えること。
        var center = new Vec3(_settings.PosX, _settings.PosY, _settings.PosZ)
                     + up * (_settings.Height / PanelTexH * (CanvasMargin / 2.0));

        // 列＝基底ベクトル（右・上・後方）、第4列＝中心位置、という
        // PlaceInFront の読み取りと対になる詰め方。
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

    /// <summary>
    /// グリーンバック面の表示/非表示。未接続なら接続し、未配置なら
    /// まず正面配置してから表示する（「表示する」一発で使えるようにするため）。
    /// 失敗時は _visible とボタン文言を変更しない。
    /// 面を隠すときは設定UIも閉じる（面が無いのにレーザー入力だけ
    /// 残る状態を防ぐ。PanelVisible の保存値も false になる）。
    /// </summary>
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

    // ---------- 設定の永続化 ----------

    /// <summary>設定ファイルの場所: %LocalAppData%\RealOverlay\settings.json。</summary>
    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RealOverlay", "settings.json");

    /// <summary>
    /// 設定を読み込む。ファイルが無い・壊れている・null になる場合は
    /// 既定値で起動する（設定ファイルの問題でアプリが起動不能にならないため）。
    /// 値の範囲チェックはここでは行わない。手編集で範囲外の値が入っていても、
    /// デスクトップ GUI へ反映する際に NumericBox 側でクランプされる。
    /// </summary>
    private static Settings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) ?? new Settings();
        }
        catch { /* 読めなければ既定値にフォールバックする */ }
        return new Settings();
    }

    /// <summary>
    /// 設定を保存する。ほぼ全ての変更操作から即座に呼ばれる（デバウンス無し）。
    /// 保存はベストエフォートで、失敗しても例外を投げない
    /// （保存できない環境でも VR 操作自体は続けられるようにするため）。
    /// </summary>
    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath,
                JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* 設定保存はベストエフォート。失敗しても動作は続ける */ }
    }
}
