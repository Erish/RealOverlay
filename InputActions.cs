// =====================================================================
// InputActions.cs — SteamVR Input（IVRInput）によるトリガー／グリップ入力と
// コントローラーレイのポーリング
//
// 【役割】
//   MainWindow の partial クラスの一部。設定UI（グリーンバック内に描く
//   パネル）をVRコントローラーで操作するための入力経路のうち、
//   SteamVR Input アクションと自前レイ交差判定を担当する。
//
// 【他ファイルとの関係】
//   - Program.cs        : SteamVR接続時（Connect）に InitInputActions() を呼ぶ。
//   - VrControlPanel.cs : 設定UIの描画、HandlePointer()（ホバー／クリック／
//                         ドラッグの実処理）、ToggleSettingsUi()、および
//                         SteamVRレーザーのマウスイベント受信を担当。
//                         VRティック（PollVrInput）から PollInputActions()
//                         が毎回呼ばれる。
//   - D3DOverlayTexture.cs : ここの Log() を診断ログ出力に共用する。
//
// 【なぜSteamVR Inputが必要か】
//   レガシーな GetControllerState() はオーバーレイアプリにボタン入力が
//   届かない（SteamVRがレーザー操作を占有するため）。そのため
//   トリガー／グリップは IVRInput のアクションとして受け取る。
//   レーザーのマウスイベント経路（VrControlPanel.cs）と併用し、
//   どちらか一方でも押下が取れれば操作できるよう二重化している。
//   両経路のエッジ（押した瞬間／離した瞬間）は _actionDown / _mouseDown
//   のフラグで重複排除する。
//
// 【壊しやすい不変条件】
//   - 両グリップによる設定UIトグルは、設定UIの表示状態チェックより前に
//     判定する。表示中チェックの後ろへ移すと、UIを閉じているときに
//     開けなくなる。
//   - トリガーの押下判定はアナログ値（trigger_value）が50%以上のとき。
//     booleanアクション（trigger）は定義とハンドル取得のみで、
//     押下判定には使っていない。
//   - 操作コントローラー（どちらの手か）の正は、マウスイベントの
//     trackedDeviceIndex（VrControlPanel.cs側で確定する）。
//     ここのレイ判定による手の選択は、それに寄せるための補助である。
// =====================================================================
using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using Valve.VR;

namespace RealOverlay;

/// <summary>
/// SteamVR Input（IVRInput）のトリガー／グリップアクションと、
/// コントローラーレイによるポインタ位置判定。
/// レガシーな GetControllerState() ではオーバーレイアプリにボタンが
/// 届かず、マウスイベントだけでも取りこぼしがあったため、
/// 「レイ交差で位置、トリガーアクションでクリック」という経路を
/// マウスイベント経路と並行して走らせる。
/// </summary>
internal sealed partial class MainWindow
{
    // SteamVR Input の各種ハンドル。InitInputActions() で取得する。
    // 0 のままなら未取得（対応するアクションは読めないものとして扱う）。
    private ulong _actionSetHandle;
    private ulong _triggerActionHandle;      // boolean。押下判定には未使用（下記参照）
    private ulong _triggerValueActionHandle; // アナログ。押下判定の正はこちら
    private ulong _gripActionHandle;
    private ulong _leftHandHandle;           // /user/hand/left（手別に読むための制限先）
    private ulong _rightHandHandle;          // /user/hand/right
    private bool _inputActionsReady;         // 初期化完了フラグ。false の間ポーリングしない
    // 押下状態は経路ごとに保持する。_actionDown はこのファイルの
    // トリガーアクション経路、_mouseDown は VrControlPanel.cs の
    // マウスイベント経路が更新する。片方が押下中ならもう片方は
    // down/up エッジを出さず、二重クリック・二重リリースを防ぐ。
    private bool _actionDown;
    private bool _mouseDown;
    // 両グリップの前回状態。押しっぱなしでトグルが連発しないよう、
    // 「両方押された瞬間」のエッジだけを拾うために使う。
    private bool _bothGripActionsWereDown;

    /// <summary>診断ログの出力先（%LocalAppData%\RealOverlay\log.txt）。</summary>
    private static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RealOverlay", "log.txt");

    /// <summary>
    /// 診断ログを1行追記する。VR入力まわりは実機でしか再現しない不具合が
    /// 多いため、初期化やトグルの成否をここに残す。D3DOverlayTexture.cs
    /// からも MainWindow.Log として共用される。
    /// ログ失敗でVRティックを止めないよう、例外は握りつぶす（ベストエフォート）。
    /// </summary>
    internal static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch { /* ログはベストエフォート。失敗しても処理を止めない */ }
    }

    /// <summary>
    /// SteamVR Input を初期化する。Program.cs の接続処理から呼ばれる。
    /// アクションマニフェストとデフォルトバインディングを
    /// %LocalAppData%\RealOverlay\input に自動生成してから SteamVR に
    /// 登録するので、配布物への同梱やインストール先パスへの依存はない。
    /// 失敗した場合は _inputActionsReady を false のままにして
    /// このファイル経由の入力だけを無効化し、アプリ自体は継続する
    /// （設定UIの開閉はデスクトップ側ボタン／Ctrl+Alt+C、マウスイベント
    /// 経路のクリックは引き続き使える）。
    /// </summary>
    private void InitInputActions()
    {
        _inputActionsReady = false;
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RealOverlay", "input");
            Directory.CreateDirectory(dir);
            WriteActionFiles(dir);

            string manifestPath = Path.Combine(dir, "actions.json");
            var err = OpenVR.Input.SetActionManifestPath(manifestPath);
            Log($"SetActionManifestPath({manifestPath}) -> {err}");
            if (err != EVRInputError.None) return;

            err = OpenVR.Input.GetActionSetHandle("/actions/main", ref _actionSetHandle);
            Log($"GetActionSetHandle -> {err} handle={_actionSetHandle}");
            if (err != EVRInputError.None) return;

            err = OpenVR.Input.GetActionHandle("/actions/main/in/trigger", ref _triggerActionHandle);
            Log($"GetActionHandle(trigger) -> {err} handle={_triggerActionHandle}");
            if (err != EVRInputError.None) return;

            // trigger（boolean）の取得失敗は初期化失敗として打ち切るが、
            // trigger_value / grip の失敗では打ち切らない。ハンドルが 0 の
            // アクションは「押されていない」として読まれ、グリップは
            // レガシー状態のフォールバック（PollInputActions 参照）でも拾える。
            err = OpenVR.Input.GetActionHandle("/actions/main/in/trigger_value", ref _triggerValueActionHandle);
            Log($"GetActionHandle(trigger_value) -> {err} handle={_triggerValueActionHandle}");

            err = OpenVR.Input.GetActionHandle("/actions/main/in/grip", ref _gripActionHandle);
            Log($"GetActionHandle(grip) -> {err} handle={_gripActionHandle}");

            // 左右ハンドルの取得成否は確認していない。失敗して 0 のままに
            // なると手別の区別が効かなくなる点に注意。
            OpenVR.Input.GetInputSourceHandle("/user/hand/left", ref _leftHandHandle);
            OpenVR.Input.GetInputSourceHandle("/user/hand/right", ref _rightHandHandle);
            Log($"hand handles left={_leftHandHandle} right={_rightHandHandle}");
            _inputActionsReady = true;
        }
        catch (Exception ex)
        {
            Log($"InitInputActions failed: {ex}");
        }
    }

    /// <summary>
    /// アクションマニフェスト（actions.json）とコントローラー種別ごとの
    /// デフォルトバインディングを書き出す。初期化のたびに上書きするので、
    /// 生成ファイルを手で編集しても次回起動時に戻る（恒常的な変更は
    /// ここの定義を直すこと）。
    /// アクションは3つ: trigger（boolean）、trigger_value（アナログ）、
    /// grip（boolean）。アクションセットの usage が "leftright" なのは
    /// 左右の手を区別して読むためで、両グリップ判定と手別トリガー判定は
    /// これが前提。requirement はすべて "suggested"（必須ではなく推奨）。
    /// </summary>
    private static void WriteActionFiles(string dir)
    {
        const string manifest = """
        {
          "actions": [
            { "name": "/actions/main/in/trigger", "type": "boolean", "requirement": "suggested" },
            { "name": "/actions/main/in/trigger_value", "type": "vector1", "requirement": "suggested" },
            { "name": "/actions/main/in/grip", "type": "boolean", "requirement": "suggested" }
          ],
          "action_sets": [
            { "name": "/actions/main", "usage": "leftright" }
          ],
          "default_bindings": [
            { "controller_type": "oculus_touch", "binding_url": "bindings_oculus_touch.json" },
            { "controller_type": "knuckles", "binding_url": "bindings_knuckles.json" },
            { "controller_type": "vive_controller", "binding_url": "bindings_vive_controller.json" },
            { "controller_type": "generic", "binding_url": "bindings_generic.json" }
          ],
          "localization": [
            {
              "language_tag": "en_US",
              "/actions/main": "RealOverlay",
              "/actions/main/in/trigger": "Panel click",
              "/actions/main/in/trigger_value": "Panel click (analog)",
              "/actions/main/in/grip": "Panel toggle (both grips)"
            }
          ]
        }
        """;
        File.WriteAllText(Path.Combine(dir, "actions.json"), manifest);

        WriteBinding(dir, "oculus_touch", gripPath: "squeeze");
        WriteBinding(dir, "knuckles", gripPath: "grip");
        WriteBinding(dir, "vive_controller", gripPath: "grip");
        WriteBinding(dir, "generic", gripPath: "grip");
    }

    /// <summary>
    /// コントローラー1種分のデフォルトバインディングを書き出す。
    /// 左右それぞれに、トリガーの click（boolean）と pull（アナログ）、
    /// グリップの click を割り当てる。
    /// グリップの入力パスはコントローラーで名前が違う（Oculus Touch は
    /// "squeeze"、他は "grip"）ため gripPath で受け取る。ここを揃えて
    /// しまうと、そのコントローラーだけ両グリップトグルが効かなくなる。
    /// </summary>
    private static void WriteBinding(string dir, string controllerType, string gripPath)
    {
        string Source(string hand, string input, string action) => $$"""
                    {
                      "inputs": { "click": { "output": "/actions/main/in/{{action}}" } },
                      "mode": "button",
                      "path": "/user/hand/{{hand}}/input/{{input}}"
                    }
            """;

        string AnalogSource(string hand) => $$"""
                    {
                      "inputs": { "pull": { "output": "/actions/main/in/trigger_value" } },
                      "mode": "trigger",
                      "path": "/user/hand/{{hand}}/input/trigger"
                    }
            """;

        string json = $$"""
        {
          "action_manifest_version": 0,
          "alias_info": {},
          "app_key": "application.generated.realoverlay.exe",
          "bindings": {
            "/actions/main": {
              "haptics": [],
              "sources": [
        {{Source("left", "trigger", "trigger")}},
        {{Source("right", "trigger", "trigger")}},
        {{AnalogSource("left")}},
        {{AnalogSource("right")}},
        {{Source("left", gripPath, "grip")}},
        {{Source("right", gripPath, "grip")}}
              ]
            }
          },
          "category": "steamvr_input",
          "controller_type": "{{controllerType}}",
          "description": "RealOverlay default bindings for {{controllerType}}",
          "name": "RealOverlay default",
          "options": {},
          "simulated_actions": []
        }
        """;
        File.WriteAllText(Path.Combine(dir, $"bindings_{controllerType}.json"), json);
    }

    /// <summary>
    /// トリガーが「押された」とみなせるか。アナログ引き込み量
    /// （trigger_value）が50%以上のときだけ true。浅い引き込みや
    /// 指が触れた程度ではクリック扱いしないための閾値で、boolean
    /// アクション（trigger）の状態は見ていない。
    /// restrictToDevice には左右どちらの手のハンドルを渡し、手別に読む。
    /// </summary>
    private bool ReadTriggerPulled(ulong restrictToDevice)
    {
        if (_triggerValueActionHandle == 0) return false;
        var data = new InputAnalogActionData_t();
        var err = OpenVR.Input.GetAnalogActionData(_triggerValueActionHandle, ref data,
            (uint)Marshal.SizeOf<InputAnalogActionData_t>(), restrictToDevice);
        return err == EVRInputError.None && data.bActive && data.x >= 0.5f;
    }

    /// <summary>
    /// booleanアクション（現在はグリップ）の押下状態を手別に読む。
    /// ハンドル未取得・非アクティブ・エラーはすべて「押されていない」
    /// として扱い、例外にはしない。
    /// </summary>
    private bool ReadDigitalAction(ulong actionHandle, ulong restrictToDevice)
    {
        if (actionHandle == 0) return false;
        var data = new InputDigitalActionData_t();
        var err = OpenVR.Input.GetDigitalActionData(actionHandle, ref data,
            (uint)Marshal.SizeOf<InputDigitalActionData_t>(), restrictToDevice);
        return err == EVRInputError.None && data.bActive && data.bState;
    }

    /// <summary>
    /// トリガー／グリップのアクション状態と、コントローラーレイの
    /// パネル交差をポーリングする。VrControlPanel.cs のVRティックから
    /// 毎回呼ばれる。マウスイベントは別経路で処理されており、
    /// どちらからでもパネルを押せる（エッジは経路別フラグで重複排除）。
    /// 処理順序が重要: 両グリップトグルは設定UIの表示状態チェックより
    /// 前に判定する（閉じている状態から開くために必須）。
    /// </summary>
    private void PollInputActions()
    {
        if (!_inputActionsReady) return;

        // アクションセットはオーバーレイ用の最高優先度で有効化する。
        // 優先度を下げると他アプリ／ダッシュボードに入力を奪われ、
        // 両グリップやトリガーが届かなくなる恐れがある。
        var sets = new[]
        {
            new VRActiveActionSet_t
            {
                ulActionSet = _actionSetHandle,
                ulRestrictedToDevice = 0,
                nPriority = OpenVR.k_nActionSetOverlayGlobalPriorityMax
            }
        };
        var err = OpenVR.Input.UpdateActionState(sets,
            (uint)Marshal.SizeOf<VRActiveActionSet_t>());
        // 更新に失敗したら以後ポーリングを止める（SteamVR側の状態が
        // 壊れている可能性があり、毎ティック失敗ログを出し続けないため）。
        // 再初期化は再接続時の InitInputActions() で行われる。
        if (err != EVRInputError.None)
        {
            Log($"UpdateActionState -> {err}");
            _inputActionsReady = false;
            return;
        }

        bool leftGrip = ReadDigitalAction(_gripActionHandle, _leftHandHandle);
        bool rightGrip = ReadDigitalAction(_gripActionHandle, _rightHandHandle);
        // レガシー状態によるフォールバック: 設定UIがインタラクティブな間は
        // グリップアクションの更新が止まることがあり、両グリップで
        // 「開けるが閉じられない」不具合になった。レガシーな
        // GetControllerState() は通常ボタンが届かないが、グリップの
        // 押下状態だけはこの経路で読めているため、不足分を補う。
        // （実機で確認された挙動に依存している。消すと再発する。）
        if (!leftGrip || !rightGrip)
        {
            int legacyGrips = 0;
            for (uint i = 1; i < OpenVR.k_unMaxTrackedDeviceCount; i++)
            {
                if (OpenVR.System.GetTrackedDeviceClass(i) != ETrackedDeviceClass.Controller)
                    continue;
                var state = new VRControllerState_t();
                if (OpenVR.System.GetControllerState(i, ref state,
                        (uint)Marshal.SizeOf<VRControllerState_t>())
                    && (state.ulButtonPressed & (1UL << (int)EVRButtonId.k_EButton_Grip)) != 0)
                    legacyGrips++;
            }
            if (legacyGrips >= 2) { leftGrip = true; rightGrip = true; }
        }
        // 両グリップは「両方押された瞬間」だけトグルする。押しっぱなしや
        // 片方だけのグリップでは反応しない。設定UIの表示状態に関わらず
        // ここで先に判定するのが不変条件（閉じた状態から開くため）。
        bool bothGrips = leftGrip && rightGrip;
        if (bothGrips && !_bothGripActionsWereDown)
        {
            Log($"both grips -> toggle settings UI (was visible={_settingsUiVisible})");
            ToggleSettingsUi();
        }
        _bothGripActionsWereDown = bothGrips;

        // ここから先は設定UI表示中だけの処理。非表示中はグリーンバックを
        // 純粋なクロマキー面として扱い、レーザーもクリックも受け付けない。
        // 押下中にUIが閉じた場合は up を合成して、ボタンが押されっぱなし
        // 状態で固着しないようにする（マウス経路が押下中ならそちらに任せる）。
        if (!_settingsUiVisible || _handle == OpenVR.k_ulOverlayHandleInvalid)
        {
            if (_actionDown)
            {
                _actionDown = false;
                if (!_mouseDown)
                    HandlePointer(_pointerPx, down: false, up: true, held: false, fromGreen: true);
            }
            return;
        }

        // 各コントローラーからレイを飛ばし、ポインタ所有手と、その手の
        // トリガー押下を決める。所有手の決め方は下のスコア評価を参照。
        var poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        OpenVR.System.GetDeviceToAbsoluteTrackingPose(
            ETrackingUniverseOrigin.TrackingUniverseStanding, 0f, poses);

        _rayHitPoints.Clear();
        PointF? bestPoint = null;
        float bestScore = float.MaxValue;
        bool triggerDown = false;
        PointF? stickyPoint = null;
        bool stickyTrigger = false;

        for (uint i = 1; i < OpenVR.k_unMaxTrackedDeviceCount; i++)
        {
            if (OpenVR.System.GetTrackedDeviceClass(i) != ETrackedDeviceClass.Controller)
                continue;
            if (!poses[i].bPoseIsValid) continue;

            // 姿勢行列の平行移動成分が原点、-Z軸がコントローラーの前方。
            var m = poses[i].mDeviceToAbsoluteTracking;
            var origin = new Vec3(m.m3, m.m7, m.m11);
            var direction = new Vec3(-m.m2, -m.m6, -m.m10).Normalized();
            // レイとグリーンバック平面の交差を自前で求め、交点をUI要素の
            // 座標系（1024x680のパネル座標、ハンドル余白は負のy）で直接
            // 表す。描画要素とポインタ位置を正確に一致させるためで、
            // マウスイベント座標は見た目のポインタとずれることがあった。
            var (right, up, back) = BasisFromEuler(
                _settings.Yaw, _settings.Pitch, _settings.Roll);
            var center = new Vec3(_settings.PosX, _settings.PosY, _settings.PosZ);
            if (!RayPlaneHit(origin, direction, center, back, out var hit))
                continue;
            var rel = hit + center * -1;
            float panelX = (float)((Dot(rel, right) / _settings.Width + 0.5) * PanelTexW);
            float panelY = (float)((0.5 - Dot(rel, up) / _settings.Height) * PanelTexH);
            // パネル外でも少し（80px程度、ハンドル側は余白＋20px）までは
            // 交差として扱う。枠やハンドルを掴む操作で、わずかに外れた
            // 瞬間にポインタが消えてドラッグが切れるのを防ぐ。
            if (panelX < -80 || panelX > PanelTexW + 80 ||
                panelY < -HandleMargin - 20 || panelY > PanelTexH + 80)
                continue;
            // 交点までの距離。現在の所有手スコアには使っていない
            // （距離最優先にすると先に当たった手に操作が固定されたため）。
            float hitDistance = (float)(hit + origin * -1).Length;
            var hitPoint = new PointF(panelX, panelY);
            // デバイス番号→交点の表。マウスイベント側が
            // trackedDeviceIndex で引いて、操作コントローラーの
            // レイ交点をポインタ位置として使う。
            _rayHitPoints[i] = hitPoint;
            // デバイスの左右ロールから、対応する手のハンドルを選ぶ。
            // ロールが左手以外（不明含む）は右手として扱う。
            var role = OpenVR.System.GetControllerRoleForTrackedDeviceIndex(i);
            ulong hand = role == ETrackedControllerRole.LeftHand ? _leftHandHandle : _rightHandHandle;
            bool handTrigger = ReadTriggerPulled(hand);
            if (i == _pointerControllerIndex)
            {
                stickyPoint = hitPoint;
                stickyTrigger = handTrigger;
            }
            // ポインタ所有手の選択: トリガーを引いている手を最優先し、
            // そうでなければ「直近のマウスイベント位置に最も近いレイ」の
            // 手を選ぶ（1秒以上マウスイベントがなければパネル中心基準）。
            // SteamVRのレーザー（とマウスイベント）は片手に属しており、
            // 操作コントローラーの正はマウスイベントの trackedDeviceIndex
            // なので、反対の手のレイでポインタがずれないよう寄せている。
            // 以前の「距離が近い手＋固定所有」方式は、先に当たった手に
            // 操作が固定されてしまう問題があった。
            float centerDist = _lastMousePoint is { } mp &&
                               (DateTime.Now - _lastMouseEventAt).TotalMilliseconds < 1000
                ? Math.Abs(panelX - mp.X) + Math.Abs(panelY - mp.Y)
                : Math.Abs(panelX - PanelTexW / 2f) + Math.Abs(panelY - PanelTexH / 2f);
            // トリガー押下中の手はスコアを大きく引いて必ず勝たせる。
            float score = handTrigger ? centerDist - 100000f : centerDist;
            if (score >= bestScore) continue;

            bestScore = score;
            _lastRayControllerIndex = i;
            bestPoint = hitPoint;
            triggerDown = handTrigger;
        }

        // ドラッグ／クリック保持中は所有コントローラーを固定し、
        // 操作の途中で反対の手にポインタが移らないようにする。
        // 保持していないときだけ、今回選ばれた手を所有手として更新する。
        if (stickyPoint != null && (_mouseDown || _actionDown))
        {
            bestPoint = stickyPoint;
            triggerDown = stickyTrigger;
            _lastRayControllerIndex = _pointerControllerIndex;
        }
        else if (bestPoint != null)
        {
            _pointerControllerIndex = _lastRayControllerIndex;
        }

        if (bestPoint == null)
        {
            // パネル外でもトリガー状態だけは追跡し続ける。トリガーを
            // 引いたままパネルに入った場合に、それを「押した瞬間」と
            // 誤認してクリック扱いしないため。
            bool anyTrigger = ReadTriggerPulled(_leftHandHandle)
                           || ReadTriggerPulled(_rightHandHandle);
            if (_actionDown && !anyTrigger && !_mouseDown)
                HandlePointer(_pointerPx, down: false, up: true, held: false, fromGreen: true);
            _actionDown = anyTrigger;
            return; // ポインタはマウスイベント経路（あれば）に任せる
        }

        _lastRayHitAt = DateTime.Now;
        bool downEdge = triggerDown && !_actionDown;
        bool upEdge = !triggerDown && _actionDown;
        _actionDown = triggerDown;
        if (downEdge) Log($"trigger action down at {bestPoint}");
        if (upEdge) Log("trigger action up");

        // エッジは経路別に重複排除する: マウス経路が既に押下中なら
        // こちらの down/up は出さず、held（保持中）だけをORで伝える。
        HandlePointer(bestPoint ?? _pointerPx,
            down: downEdge && !_mouseDown,
            up: upEdge && !_mouseDown,
            held: triggerDown || _mouseDown,
            fromGreen: true);
    }
}
