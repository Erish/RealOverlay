// =============================================================================
// VrControlPanel.cs — VR内設定UI（グリーンバックのテクスチャ自体に描画）
//
// 役割:
//   別パネルは作らない。設定UI・枠線・移動/回転ハンドルをグリーンバック
//   overlay のテクスチャ内に描き、同じUIを SteamVR ダッシュボード overlay
//   にも出す。描画（RedrawUi / DrawUiElements / DrawHandle）と、レーザー
//   入力の受付・ドラッグ操作（PollVrInput 以下）を担当する。
//
// 他ファイルとの関係（すべて MainWindow の partial class）:
//   - Program.cs        : 本体。グリーンバック overlay（_handle）、設定
//                         （_settings）、配置・表示・保存（ApplyTransform /
//                         PlaceInFront / SetVisible / SaveSettings 等）、
//                         Vec3 / Settings 型を所有する。ApplyTransform は
//                         UI表示時にハンドル余白ぶんキャンバス中心を上へ
//                         ずらす（本ファイルの CanvasMargin と対）。
//   - MainWindow.xaml.cs: デスクトップGUI。位置微調整（XYZ / Yaw / Pitch /
//                         Roll / 垂直配置）はそちら。本ファイルは
//                         SyncDesktopControls で変更をGUIへ反映し返す。
//   - InputActions.cs   : SteamVR Input アクション。両グリップでのUI開閉、
//                         トリガー判定（アナログ50%以上）、コントローラー
//                         レイとパネル平面の交点計算（_rayHitPoints 等）。
//                         本ファイルの PollVrInput が毎ティック
//                         PollInputActions を呼ぶ。
//   - D3DOverlayTexture.cs: D3D11共有テクスチャによる提示。使えない場合は
//                         本ファイルの SetOverlayRaw フォールバックになる。
//
// 壊しやすい不変条件（理由の詳細は各所のコメント）:
//   1. パネル座標系は 1024x680。移動/回転ハンドルは上部余白（負のy）に
//      描き、クロマキー面（グリーンバック矩形そのもの）は変えない。
//      テクスチャ高さのクランプでアスペクトを壊すと、描画位置と
//      レイ計算上の位置がずれる（過去の不具合）。
//   2. 入力経路: クリック端（down/up）は SteamVR マウスイベント、
//      ポインタ位置はコントローラーレイと平面の交点をUI要素座標で計算。
//      操作コントローラーはマウスイベントの trackedDeviceIndex が正で、
//      手を推測するヒューリスティクスは全て失敗した。
//   3. 移動ドラッグ: デバイス -Z 軸はレーザー方向ではないため、掴み点
//      からポインタ方向を校正し、コントローラー回転差分（クォータニオン）
//      で回す。奥行きは固定、掴みオフセット保持。回転は回転ハンドルのみ
//      （Yaw/Pitch）。
//   4. 枠ドラッグ: 最も近い辺のみリサイズし対辺を固定。サイズ計算は
//      ワールド空間のレイ交点移動量（パネル座標だとフィードバックで
//      振動する）。
//   5. 両グリップで設定UIトグル。UI非表示時はレーザー入力OFF（素の
//      クロマキー面）。ダッシュボード表示中はグリーンバック非表示。
//   6. テクスチャ提示は D3D11 共有テクスチャ。フォールバックの
//      SetOverlayRaw には回数制限（約200回）とチラつき制約があるため、
//      更新規律（同一状態スキップ・間引き・ドラッグ中は離すまで遅延）が
//      ある。
// =============================================================================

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
/// グリーンバック overlay 自体の中に描く設定UI。両グリップ同時押し
/// （または Ctrl+Alt+C）で開閉する。表示中はグリーンバックに枠線が付き、
/// レーザーのマウス入力を受け、枠線ドラッグでリサイズ、上のハンドルで
/// 移動・回転できる。同じUIは SteamVR ダッシュボード overlay にも出す。
/// 非表示時はレーザー入力を切った素のクロマキー面に戻る。
/// </summary>
internal sealed partial class MainWindow
{
    /// <summary>SteamVR ダッシュボード overlay のキー。</summary>
    private const string DashboardKey = "erish.realoverlay.dashboard";

    // パネル座標系: グリーンバック面が 0..1024 x 0..680。
    // UI要素・枠線・レイ交点はすべてこの座標で扱う（実テクスチャの
    // ピクセル数とは別物で、描画時に縦スケール変換する。RedrawUi 参照）。
    private const int PanelTexW = 1024;
    private const int PanelTexH = 680;

    /// <summary>枠線として掴める幅（パネル座標px）。辺からこの内側はリサイズ帯。</summary>
    private const float BorderZone = 48f;

    /// <summary>
    /// グリーンバック上端より上に確保する余白（パネル座標px）。移動/回転
    /// ハンドルはこの余白（負のy）に描くので、クロマキー面自体の大きさ・
    /// 位置は変わらない。余白ぶんのキャンバス中心のずれは Program.cs の
    /// ApplyTransform が補正する（CanvasMargin と対で変更すること）。
    /// </summary>
    private const float HandleMargin = 96f;

    // ハンドルの描画矩形と当たり判定矩形（当たり判定の方が一回り大きい）。
    // y が負なのは上部余白に置くため。移動と回転で役割を分け、移動
    // ハンドルでは回転させない（回転は回転ハンドルのみ、Yaw/Pitch）。
    private static readonly RectangleF HandleRect = new(232, -84, 280, 66);
    private static readonly RectangleF HandleHitRect = new(212, -96, 320, 92);
    private static readonly RectangleF RotateRect = new(552, -84, 240, 66);
    private static readonly RectangleF RotateHitRect = new(542, -96, 260, 92);

    /// <summary>現在の上部余白。UI非表示時は 0（素のクロマキー面）。</summary>
    private float CanvasMargin => _settingsUiVisible ? HandleMargin : 0f;

    /// <summary>余白込みのキャンバス高さ（パネル座標）。描画と座標変換の基準。</summary>
    private float CanvasPanelH => PanelTexH + CanvasMargin;

    /// <summary>VR入力ポーリング用タイマー（約30Hz）。PollVrInput を回す。</summary>
    private readonly DispatcherTimer _vrTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };

    private ulong _dashboardHandle = OpenVR.k_ulOverlayHandleInvalid;
    private ulong _thumbnailHandle = OpenVR.k_ulOverlayHandleInvalid;

    /// <summary>設定UI表示中か。レーザー入力ON/OFF・余白・描画内容がこれで決まる。</summary>
    private bool _settingsUiVisible;
    private bool _vrTimerWired;

    /// <summary>
    /// グリーンバック実テクスチャの高さ（px）。幅は PanelTexW 固定で、
    /// 高さは物理アスペクト（Height/Width と余白比）から RedrawUi が決める。
    /// マウスイベント座標の変換にも使うため、描画と変換で必ず同じ値を使う。
    /// </summary>
    private int _greenTexH = PanelTexH;

    /// <summary>現在のポインタ位置（パネル座標）。レイ交点由来が正。</summary>
    private PointF? _pointerPx;

    /// <summary>直近のマウスイベント座標（パネル座標へ変換済み）。診断・補助用で、位置の正にはしない。</summary>
    private PointF? _lastMousePoint;

    /// <summary>
    /// コントローラーごとのレイ交点（パネル座標）。InputActions.cs の
    /// PollInputActions が毎ティック更新する。操作手の交点だけを使う。
    /// </summary>
    private readonly Dictionary<uint, PointF> _rayHitPoints = new();

    /// <summary>ホバー中の要素ID（"handle" / "rotate" / PanelElements の Id）。</summary>
    private string? _hoverId;
    private string? _dragSliderId;
    private string? _heldButtonId;

    // ボタン長押しリピート（nudge / yaw / pitch 系のみ）の時刻管理。
    private DateTime _heldSince;
    private DateTime _lastRepeat;

    // テクスチャ更新規律（SetOverlayRaw の約200回制限・チラつき対策）用:
    // 前回描画の署名と一致すれば再描画・再アップロードを丸ごと省く。
    private string _lastUiSignature = "";
    private string? _lastThumbSignature;
    private DateTime _lastRayHitAt;
    private DateTime _lastMouseEventAt = DateTime.MinValue;
    private DateTime _lastUiUploadAt = DateTime.MinValue;

    /// <summary>間引きで先送りされた再描画があるか。次のポーリングで実行する。</summary>
    private bool _uiRedrawPending;

    // ダッシュボード表示中はグリーンバックを隠すための状態（PollVrInput）。
    private bool _dashboardWasVisible;
    private bool _hiddenForDashboard;

    /// <summary>Rawフォールバックでドラッグ中に遅延したテクスチャ更新が残っているか。</summary>
    private bool _greenTextureDirty;

    /// <summary>SetOverlayRaw の累計回数。約200回で受け付けなくなるためログで追う。</summary>
    private int _rawUploadCount;

    /// <summary>overlay へ設定済みの物理幅（m）。変化した時だけ SetOverlayWidthInMeters する。</summary>
    private float _lastWidthMeters = -1f;

    // D3D11共有テクスチャ（グリーンバック用とダッシュボード用）。
    private readonly D3DOverlayTexture _greenTexture = new();
    private readonly D3DOverlayTexture _dashboardTexture = new();

    /// <summary>提示経路。null=未決定（初回アップロードで決まる）、true=D3D11、false=SetOverlayRaw。</summary>
    private bool? _d3dPath;

    /// <summary>SetOverlayMouseScale 済みのテクスチャ高さ。変化した時だけ再設定する。</summary>
    private int _lastMouseScaleH = -1;

    // 枠ドラッグ（リサイズ）状態。掴んだ時点で最も近い辺だけを有効化し、
    // 対辺は中心移動で固定する（HandlePointer / ApplyBorderResize）。
    private bool _resizing;
    private bool _resizeLeft, _resizeRight, _resizeTop, _resizeBottom;
    private PointF _resizeStartPoint;
    private double _resizeStartWidth, _resizeStartHeight;
    private Vec3 _resizeStartCenter;

    // ハンドルドラッグ状態。移動は掴み点をレーザー下に保ち奥行き固定、
    // 回転は回転ハンドルのみで Yaw/Pitch（StartHandleDrag /
    // ApplyHandlePoseDrag / ApplyRotateDrag）。
    private bool _draggingHandle;
    private bool _draggingRotate;
    // 操作コントローラーの index。マウスイベントの trackedDeviceIndex が
    // 正であり、手の左右を推測するヒューリスティクスで上書きしないこと
    // （過去に全て失敗した）。k_unMaxTrackedDeviceCount は「未確定」。
    private uint _handleControllerIndex = OpenVR.k_unMaxTrackedDeviceCount;
    private uint _pointerControllerIndex = OpenVR.k_unMaxTrackedDeviceCount;
    private uint _lastRayControllerIndex = OpenVR.k_unMaxTrackedDeviceCount;
    private Vec3 _handleGrabControllerPos;
    private Vec3 _handleStartCenter;
    private PointF _handleStartPoint;
    /// <summary>掴みオフセット（ハンドル中心 − 掴んだ瞬間のレイ交点）。ドラッグ中ずっと保持し、掴んだ点がレーザーからずれないようにする。</summary>
    private Vec3 _handleGrabOffset;

    /// <summary>
    /// 掴んだ瞬間に校正したポインタ方向。デバイス -Z 軸はレーザー方向では
    /// ない（特に左手で大きくずれた）ため、コントローラー原点から実際の
    /// 掴み点へ向かう方向を正とし、以降は回転差分で回す。
    /// </summary>
    private Vec3 _grabPointerDir = new(0, 0, -1);

    /// <summary>掴んだ瞬間のコントローラー姿勢（クォータニオン）。現在姿勢との差分で _grabPointerDir を回す。</summary>
    private (double X, double Y, double Z, double W) _grabQuat = (0, 0, 0, 1);
    private Vec3 _handleStartBack = new(0, 0, 1);
    private Vec3 _handleStartRight = new(1, 0, 0);
    private Vec3 _handleStartUp = new(0, 1, 0);
    private double _handleGrabDistance = 1.0; // 掴んだ瞬間のコントローラー〜中心距離（記録用）
    private double _handleStartYaw, _handleStartPitch;
    private double _handleGrabCtrlYaw, _handleGrabCtrlPitch;
    private double _lastAppliedYaw = double.NaN, _lastAppliedPitch = double.NaN;
    // ワールド空間レイ基準のドラッグ状態（枠リサイズとスライダー）。
    // パネル座標は overlay 自体が動く/伸縮すると固定レイに対してずれ、
    // それがサイズへフィードバックして振動した。ドラッグ開始平面への
    // レイ交点のワールド移動量ならこの循環が起きない。開始時の基底
    // （right/up/back）も固定して使う。
    private uint _resizeControllerIndex = OpenVR.k_unMaxTrackedDeviceCount;
    private Vec3 _resizeStartHit, _resizeBasisRight, _resizeBasisUp, _resizeBasisBack;
    private bool _resizeHasRay;
    private uint _sliderControllerIndex = OpenVR.k_unMaxTrackedDeviceCount;
    private Vec3 _sliderStartHit, _sliderRight, _sliderBack, _sliderCenter;
    private double _sliderStartRatio, _sliderTrackWorld;
    private bool _sliderHasRay;

    /// <summary>設定UIの要素（ボタン/スライダー）。Rect はパネル座標。</summary>
    private sealed record PanelElement(string Id, RectangleF Rect, string Label, bool IsSlider = false);

    /// <summary>
    /// 設定UIの要素一覧（レイアウトの正）。描画（DrawUiElements）と
    /// 当たり判定（HandlePointer）が同じ一覧を使うので、見た目と判定が
    /// ずれない。ハンドルと枠線は要素ではなく別判定。
    /// </summary>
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

        // 位置微調整（nudge / Yaw / Pitch / 垂直配置）はデスクトップGUI側。
        // 空いた領域には使い方ヘルプを描く（DrawUiElements）。
        string[] colors = { "color:green", "color:blue", "color:magenta" };
        string[] colorLabels = { "緑", "青", "マゼンタ" };
        for (int i = 0; i < colors.Length; i++)
            list.Add(new PanelElement(colors[i],
                new RectangleF(40 + i * 322, 500, 300, 64), colorLabels[i]));

        list.Add(new PanelElement("panel-close", new RectangleF(40, 584, 944, 64), "設定を閉じる"));
        return list;
    }

    /// <summary>
    /// スライダーの範囲・現在値・表示文字列。現在パネルに出ているのは
    /// 不透明度のみで、幅/高さ/距離は要素一覧から外れているが、処理
    /// （ApplySlider）は残してある。
    /// </summary>
    private (double Min, double Max, double Value, string Text) SliderInfo(string id) => id switch
    {
        "width" => (0.2, 4.0, _settings.Width, $"幅 {_settings.Width:F2} m"),
        "height" => (0.2, 3.0, _settings.Height, $"高さ {_settings.Height:F2} m"),
        "distance" => (0.3, 5.0, _settings.Distance, $"距離 {_settings.Distance:F2} m"),
        _ => (10, 100, _settings.AlphaPercent, $"不透明度 {_settings.AlphaPercent:F0} %"),
    };

    // ---------- 生成・設定UIの表示切替 ----------

    /// <summary>
    /// ダッシュボード overlay を作り、VR入力ポーリングタイマーを配線する。
    /// ダッシュボード側は余白なしの 1024x680 そのまま（ハンドルは出さない）。
    /// </summary>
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

    /// <summary>
    /// ダッシュボード overlay と提示テクスチャを破棄し、ドラッグ等の
    /// 状態を初期化する。SteamVR 終了後でも呼べるよう例外は握る。
    /// </summary>
    private void DestroyDashboardOverlayUi()
    {
        if (_dashboardHandle != OpenVR.k_ulOverlayHandleInvalid)
        {
            try { OpenVR.Overlay.DestroyOverlay(_dashboardHandle); } catch { /* SteamVR が既に終了している場合がある */ }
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

    /// <summary>設定UIの開閉（両グリップ / Ctrl+Alt+C / デスクトップボタン共通）。未接続ならまず接続を試みる。</summary>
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
    /// グリーンバック内の設定UIを表示/非表示する。表示中は overlay が
    /// レーザー入力を受ける（マウスイベント＋interactive フラグ）。
    /// 非表示時はレーザー入力OFFの素のクロマキー面に戻り、レーザーを
    /// 奪わない。未配置・非表示状態から開く場合は先に配置・表示する。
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

        // overlay へのレーザーは SteamVR が所有し、旧来の
        // GetControllerState ではボタンが取れない。そのため面は疑似
        // マウスイベントで受ける。interactive フラグにより、ダッシュ
        // ボードが閉じていてもUI表示中はレーザーが有効になる。
        // 非表示時は入力方式 None＋フラグOFFで素のクロマキー面に戻す。
        Log($"SetOverlayInputMethod(green) -> {OpenVR.Overlay.SetOverlayInputMethod(_handle, visible ? VROverlayInputMethod.Mouse : VROverlayInputMethod.None)}");
        Log($"SetOverlayFlag(green, interactive={visible}) -> {OpenVR.Overlay.SetOverlayFlag(_handle, VROverlayFlags.MakeOverlaysInteractiveIfVisible, visible)}");

        SaveSettings();
        UpdatePanelButton();
        ApplyTransform();
        RedrawUi(force: true);
    }

    // ---------- 描画・テクスチャ提示 ----------

    /// <summary>
    /// SetOverlayRaw で RGBA を直接提示する（フォールバック経路と
    /// サムネイル用）。書き込むたびにチラつき、プロセスあたり約200回で
    /// SteamVR が受け付けなくなるため、呼び出し回数を数えてログに残す。
    /// 頻繁に呼ぶ前提の経路ではない（更新規律は RedrawUi 参照）。
    /// </summary>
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
    /// ビットマップを overlay に提示する。D3D11共有テクスチャ経路を優先
    /// （OVR Advanced Settings 方式で、連続更新してもチラつかない）。
    /// D3D が使えない場合のみ SetOverlayRaw にフォールバックし、以降は
    /// その経路に固定する（_d3dPath）。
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
        // SetOverlayRaw 用に BGRA から RGBA へ並べ替える
        for (int i = 0; i < bgra.Length; i += 4)
            (bgra[i], bgra[i + 2]) = (bgra[i + 2], bgra[i]);
        UploadRaw(handle, bgra, bitmap.Width, bitmap.Height);
    }

    /// <summary>
    /// グリーンバックのテクスチャ（キー色、UI表示中は設定UIと枠線も）と
    /// ダッシュボード用コピーを再描画して提示する。
    /// SetOverlayRaw は書き込みごとにチラつき、プロセスあたり約200回で
    /// 受け付けなくなるため、Raw経路では更新規律が要る: 同一状態は署名で
    /// スキップ、再描画を間引き、ドラッグ中は離すまでアップロードを遅延
    /// する（deferUpload）。D3D経路はチラつかないので間引きは緩く、
    /// ホバー等の見た目変化も署名に含めて追従する。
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
            // Rawフォールバック時のみ: ドラッグ中は物理サイズ/位置だけ
            // 追従させ、テクスチャ更新は離した時にまとめて行う。
            _greenTextureDirty = true;
            return;
        }

        // 実テクスチャ高さは物理アスペクト（Height/Width）に余白比を
        // 掛けたもの。overlay の物理高さはテクスチャのアスペクトから
        // 決まるため、ここのクランプ（256..4096）が効いてアスペクトが
        // 壊れると、描画位置とレイ計算上の位置（Width/Height 前提）が
        // ずれる（過去の不具合）。クランプ範囲を変える時はその前提を
        // 崩さないこと。
        _greenTexH = Math.Clamp(
            (int)Math.Round(PanelTexW * _settings.Height / _settings.Width
                            * CanvasPanelH / PanelTexH), 256, 4096);
        // 描画内容の署名。Raw経路ではホバー/押下/ドラッグ状態を署名から
        // 外し、見た目だけの変化で貴重な SetOverlayRaw 回数を消費しない。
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

        // グリーンバック本体: キー色の面に、UI表示中は設定UIを内側へ描く。
        using (var bitmap = new Bitmap(PanelTexW, _greenTexH, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                // パネル座標で描く: グリーンバック面は 0..1024 x 0..680、
                // ハンドルは上部余白の負のy。縦は実テクスチャ高さへ
                // スケールし、余白ぶん下へずらす。この変換とレイ交点の
                // パネル座標換算（InputActions.cs）が対になっている。
                g.ScaleTransform(1f, (float)_greenTexH / CanvasPanelH);
                g.TranslateTransform(0, CanvasMargin);
                using var keyBrush = new SolidBrush(Color.FromArgb(_settings.ColorArgb));
                g.FillRectangle(keyBrush, 0, 0, PanelTexW, PanelTexH);

                if (_settingsUiVisible)
                {
                    using (var backing = new SolidBrush(Color.FromArgb(175, 26, 32, 44)))
                        g.FillRectangle(backing, 0, 0, PanelTexW, PanelTexH);
                    DrawUiElements(g);

                    // グリーンバック周囲の枠線（ドラッグでリサイズ）。
                    using var framePen = new Pen(Color.Cyan, 10);
                    g.DrawRectangle(framePen, 5, 5, PanelTexW - 10, PanelTexH - 10);

                    DrawHandle(g);
                }
            }
            // マウススケールは実テクスチャ寸法に合わせる。ずれると
            // マウスイベント座標の換算が狂うため、変化時のみ再設定する。
            UploadSurface(_handle, _greenTexture, bitmap);
            if (_lastMouseScaleH != _greenTexH)
            {
                _lastMouseScaleH = _greenTexH;
                var scale = new HmdVector2_t { v0 = PanelTexW, v1 = _greenTexH };
                OpenVR.Overlay.SetOverlayMouseScale(_handle, ref scale);
            }
        }

        // ダッシュボード用コピー（暗背景に素のUI。ハンドル・枠線なし）。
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

    /// <summary>
    /// 移動/回転ハンドルを上部余白（負のy）に描く。クロマキー面の外
    /// なので、グリーンバック自体の大きさ・位置には影響しない。
    /// </summary>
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

    /// <summary>
    /// 設定UI要素（タイトル・ヘルプ・ボタン・スライダー）をパネル座標で
    /// 描く。グリーンバック内とダッシュボードで共用する。
    /// </summary>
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

    /// <summary>ビットマップを BGRA バイト列へ（D3D11提示経路用）。</summary>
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

    /// <summary>ビットマップを RGBA バイト列へ（SetOverlayRaw 用）。</summary>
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

    // ---------- 入力・ドラッグ操作 ----------

    /// <summary>
    /// VR入力の毎ティック処理（約30Hz）: ダッシュボード開閉に合わせた
    /// グリーンバックの退避/復帰、マウスイベントと SteamVR Input
    /// アクション（InputActions.cs）のポーリング、ドラッグ継続の適用。
    /// トリガー判定はアナログ50%以上（InputActions.cs の
    /// ReadTriggerPulled）。
    /// </summary>
    private void PollVrInput()
    {
        if (!_connected) return;
        try
        {
            bool dashboardVisible = OpenVR.Overlay.IsDashboardVisible();
            if (dashboardVisible && !_dashboardWasVisible) RedrawUi(force: true);
            _dashboardWasVisible = dashboardVisible;
            // 描画順だけではワールド overlay を SteamVR ダッシュボードの
            // 後ろに保てない（手前にあれば深度で覆う）ため、ダッシュ
            // ボード表示中はグリーンバックを隠し、閉じたら復帰させる。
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
            // ボタンアップを取りこぼした場合（パネル外で離した等）に、
            // 押下/リピート状態が張り付いたままにならないよう合成する。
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
            // SteamVR が終了した可能性がある。切断の報告はイベント側タイマーに任せる。
        }
    }

    /// <summary>
    /// overlay のマウスイベント（移動/押下/解放）を取り込む。
    /// クリック端（down/up）はこのイベントが正。ただしポインタ位置は
    /// コントローラーレイと平面の交点（UI要素座標）で計算したものを使う。
    /// 操作コントローラーはイベントの trackedDeviceIndex が正。
    /// </summary>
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
            // マウスイベント座標は GL 空間（テクスチャ左下が原点）で、
            // overlay のマウススケールで拡大されている。UIレイアウトの
            // 1024x680 パネル座標系へ換算する（余白ぶんも差し引く）。
            float texH = fromGreen ? _greenTexH : PanelTexH;
            float mx = vrEvent.data.mouse.x, my = vrEvent.data.mouse.y;
            if (mx <= 1.5f && my <= 1.5f) { mx *= PanelTexW; my *= texH; }
            var point = new PointF(mx, fromGreen
                ? (texH - my) / texH * CanvasPanelH - CanvasMargin
                : (texH - my) / texH * PanelTexH);
            // クリック端はマウスイベントから取る（レーザーが入力を所有
            // している間、トリガーアクションは更新されない）。一方
            // 位置はコントローラーレイの交点から取る: マウスイベント
            // 座標は見た目のポインタと一致せず、大きなボタンは押せても
            // 枠線/ハンドルが掴めない不具合になった。
            if (fromGreen) _lastMousePoint = point;
            // マウスイベント自体が操作コントローラーを名指ししている。
            // ホバー・クリック・ドラッグには常にその手のレイ交点と
            // 位置を使い、反対の手のものは使わない。手を推測する
            // ヒューリスティクスは全て失敗したので、ここを推測に
            // 置き換えないこと。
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

    /// <summary>
    /// ポインタ入力の振り分け。押下時の優先順位は 回転ハンドル ＞
    /// 移動ハンドル ＞ 枠線 ＞ UI要素。held 中は各ドラッグ/スライダー/
    /// 長押しリピートを継続し、up で全ドラッグを終了して設定を保存する。
    /// point はパネル座標（レイ交点由来）。
    /// </summary>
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
            // 物理距離で最も近い辺だけをリサイズする。角付近でも辺は
            // 1つに決まり、横ドラッグで高さまで変わることがない。
            // 対辺は ApplyBorderResize の中心移動で固定される。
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

    /// <summary>枠線帯（辺から BorderZone 以内）の点か。</summary>
    private static bool IsBorderPoint(PointF p) =>
        p.X < BorderZone || p.X > PanelTexW - BorderZone ||
        p.Y < BorderZone || p.Y > PanelTexH - BorderZone;

    /// <summary>
    /// 移動ドラッグ開始。操作コントローラー（trackedDeviceIndex 由来）を
    /// 確定し、掴みオフセットと校正済みポインタ方向・掴み姿勢を記録する。
    /// この記録が ApplyHandlePoseDrag の基準になる。
    /// </summary>
    private void StartHandleDrag(PointF point)
    {
        _draggingHandle = true;
        _handleStartPoint = point;
        _handleStartCenter = new Vec3(_settings.PosX, _settings.PosY, _settings.PosZ);
        _handleControllerIndex = _lastRayControllerIndex;
        if (!TryGetControllerPos(_handleControllerIndex, out _handleGrabControllerPos))
        {
            // 操作コントローラーの位置が取れない場合のみの最終手段。
            // 通常は trackedDeviceIndex が正であり、この「近い手」推測を
            // 主経路にしないこと（手の推測は全て失敗した）。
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
            // ポインタ方向を実際の掴み点から校正する: デバイス -Z 軸は
            // レーザー方向ではない（ログでは左手でハンドル y=1.10 に対し
            // 交点 y=2.78 と大きくずれた）。コントローラー原点から掴み点
            // への方向を正とし、以降はコントローラーの回転差分
            // （クォータニオン）でその方向を回す。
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

    /// <summary>コントローラーのワールド位置（Standing空間）。姿勢が無効なら false。</summary>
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

    /// <summary>
    /// コントローラーの原点とデバイス -Z 方向。注意: -Z はレーザー方向
    /// ではない（移動ドラッグでは校正済み方向を使う）。枠リサイズ/
    /// スライダーでは移動量の差分として使うため、このずれは相殺される。
    /// </summary>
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

    /// <summary>コントローラー姿勢の回転行列からクォータニオンへ変換する。</summary>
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

    /// <summary>クォータニオンの積（回転の合成）。共役は xyz の符号反転で作る。</summary>
    private static (double X, double Y, double Z, double W) QuatMul(
        (double X, double Y, double Z, double W) a,
        (double X, double Y, double Z, double W) b) => (
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    /// <summary>クォータニオンでベクトルを回転させる。</summary>
    private static Vec3 QuatRotate(
        (double X, double Y, double Z, double W) q, Vec3 v)
    {
        var u = new Vec3(q.X, q.Y, q.Z);
        return v + Vec3.Cross(u, Vec3.Cross(u, v) + v * q.W) * 2;
    }

    /// <summary>グリーンバック中心から移動ハンドル中心へのワールドオフセット（上部余白ぶん上）。</summary>
    private Vec3 HandleOffsetFromCenter(Vec3 up) =>
        up * ((PanelTexH / 2.0 - (HandleRect.Y + HandleRect.Height / 2.0))
              / PanelTexH * _settings.Height);

    /// <summary>内積。</summary>
    private static double Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    /// <summary>コントローラー指向方向の Yaw/Pitch。グリーンバックの Yaw/Pitch 設定と同じ規約。</summary>
    private static (double Yaw, double Pitch) ControllerYawPitch(Vec3 forward) =>
        (RadToDeg(Math.Atan2(-forward.X, -forward.Z)),
         RadToDeg(Math.Asin(Math.Clamp(forward.Y, -1, 1))));

    /// <summary>角度を -180..180 度へ畳む（Yaw差分の回り込み対策）。</summary>
    private static double WrapDegrees(double deg)
    {
        while (deg > 180) deg -= 360;
        while (deg < -180) deg += 360;
        return deg;
    }

    /// <summary>
    /// レイと平面の交点。平面にほぼ平行、または交点がレイの後方なら
    /// false。ドラッグ計算はすべてこのワールド交点基準で行う。
    /// </summary>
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

    /// <summary>
    /// 回転ドラッグ開始。回転はこの回転ハンドルのみが担い（移動ハンドル
    /// では回さない）、開始時の Yaw/Pitch とコントローラー指向を記録する。
    /// </summary>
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

    /// <summary>
    /// 回転ドラッグ継続。コントローラー指向の変化ぶんだけ Yaw/Pitch を
    /// 動かす（Roll は変えない）。Pitch は ±89 度で止める。
    /// </summary>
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
    /// 移動ドラッグ継続。掴み点がレーザー下に留まるよう中心を動かす。
    /// ポインタ方向は掴み時に校正した方向をコントローラー回転差分
    /// （クォータニオン）で回したもので、デバイス -Z 軸は使わない。
    /// 奥行きは固定（前後には動かさない）。回転もしない（回転は
    /// 回転ハンドルのみ）。
    /// </summary>
    private void ApplyHandlePoseDrag()
    {
        if (!TryGetControllerRay(_handleControllerIndex, out var origin, out var direction))
            return;
        // 移動ハンドルでは回転させない（回転は回転ハンドルのみ）。
        // 掴みオフセットを保持したまま、掴み点がレーザー下に来るよう
        // 中心を平行移動する。
        // 奥行きはコントローラー位置から取らない: コントローラーを振る
        // と原点が弧を描いて動き、それが奥行きに漏れて横ドラッグが
        // 前後移動に化けた（特に左手）。奥行きは固定する。
        double depthShift = 0;
        var center = new Vec3(_settings.PosX, _settings.PosY, _settings.PosZ);
        // ポインタのワールド位置は、校正済み方向のレイとドラッグ開始
        // 平面の交点を直接計算する。記録済み交点（_rayHitPoints）は
        // ポインタがパネル範囲を出ると更新が止まり、左手ドラッグが
        // 固まったため、ここでは使わない。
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
        // 奥行き固定の最終補正: 開始平面の法線方向のずれを打ち消す。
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

    /// <summary>
    /// 操作コントローラーを特定できなかった場合の移動フォールバック。
    /// パネル座標の移動量をそのまま平面内の平行移動に換算する。
    /// </summary>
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

    /// <summary>
    /// 枠ドラッグ継続。サイズはワールド空間のレイ交点移動量から決める
    /// （パネル座標だと overlay の伸縮が座標へフィードバックして振動
    /// する）。掴んだ辺の反対側（対辺）は中心移動で固定する。
    /// </summary>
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

        // 中心をずらして対辺を固定する（掴んだ辺だけが動く）。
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
        RedrawUi(deferUpload: true); // 物理サイズは即追従、テクスチャは離した時（Raw経路の規律）
        SyncDesktopControls();
    }

    /// <summary>長押しリピート対象のボタンか（微調整系のみ）。</summary>
    private static bool IsRepeatable(string id) =>
        id.StartsWith("nudge:") || id is "yaw-" or "yaw+" or "pitch-" or "pitch+";

    /// <summary>
    /// スライダー値の適用。枠リサイズと同じ理由で、ワールド空間のレイ
    /// 交点移動量から比率を決める（レイが取れない時だけパネル座標）。
    /// </summary>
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

    /// <summary>ボタン押下の実行。yaw/pitch/nudge 系は現在パネルに出ていないが処理は残す。</summary>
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

    /// <summary>グリーンバック自身の基底方向へ 5cm 平行移動する（微調整）。</summary>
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

    /// <summary>VR側の変更をデスクトップウインドウのコントロールへ反映し返す。</summary>
    private void SyncDesktopControls()
    {
        ApplySettingsToControls();
        ToggleButton.Content = _visible ? "非表示にする" : "表示する";
        UpdatePanelButton();
    }
}
