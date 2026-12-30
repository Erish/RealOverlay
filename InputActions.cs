using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using Valve.VR;

namespace RealOverlay;

/// <summary>
/// SteamVR Input (IVRInput) actions for trigger/grip, used alongside the
/// laser mouse events. Legacy GetControllerState delivers no buttons to
/// overlay apps, and mouse events alone proved unreliable, so the panel
/// accepts either path: ray intersection gives the pointer position and
/// the trigger action gives the click.
/// </summary>
internal sealed partial class MainWindow
{
    private ulong _actionSetHandle;
    private ulong _triggerActionHandle;
    private ulong _triggerValueActionHandle;
    private ulong _gripActionHandle;
    private ulong _leftHandHandle;
    private ulong _rightHandHandle;
    private bool _inputActionsReady;
    private bool _actionDown;
    private bool _mouseDown;
    private bool _bothGripActionsWereDown;

    private static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RealOverlay", "log.txt");

    internal static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch { /* logging is best-effort */ }
    }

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

            err = OpenVR.Input.GetActionHandle("/actions/main/in/trigger_value", ref _triggerValueActionHandle);
            Log($"GetActionHandle(trigger_value) -> {err} handle={_triggerValueActionHandle}");

            err = OpenVR.Input.GetActionHandle("/actions/main/in/grip", ref _gripActionHandle);
            Log($"GetActionHandle(grip) -> {err} handle={_gripActionHandle}");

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

    /// <summary>Trigger counts as input only at 50% pull or more.</summary>
    private bool ReadTriggerPulled(ulong restrictToDevice)
    {
        if (_triggerValueActionHandle == 0) return false;
        var data = new InputAnalogActionData_t();
        var err = OpenVR.Input.GetAnalogActionData(_triggerValueActionHandle, ref data,
            (uint)Marshal.SizeOf<InputAnalogActionData_t>(), restrictToDevice);
        return err == EVRInputError.None && data.bActive && data.x >= 0.5f;
    }

    private bool ReadDigitalAction(ulong actionHandle, ulong restrictToDevice)
    {
        if (actionHandle == 0) return false;
        var data = new InputDigitalActionData_t();
        var err = OpenVR.Input.GetDigitalActionData(actionHandle, ref data,
            (uint)Marshal.SizeOf<InputDigitalActionData_t>(), restrictToDevice);
        return err == EVRInputError.None && data.bActive && data.bState;
    }

    /// <summary>
    /// Polls trigger/grip actions and the controller ray against the panel.
    /// Runs every VR tick; mouse events are handled separately and either
    /// path can press the panel (edges are de-duplicated by source flags).
    /// </summary>
    private void PollInputActions()
    {
        if (!_inputActionsReady) return;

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
        if (err != EVRInputError.None)
        {
            Log($"UpdateActionState -> {err}");
            _inputActionsReady = false;
            return;
        }

        bool leftGrip = ReadDigitalAction(_gripActionHandle, _leftHandHandle);
        bool rightGrip = ReadDigitalAction(_gripActionHandle, _rightHandHandle);
        // Legacy fallback: while the settings UI is interactive the grip
        // action can stop updating, which made both-grips open but not
        // close. The legacy button state still reports grips.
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
        bool bothGrips = leftGrip && rightGrip;
        if (bothGrips && !_bothGripActionsWereDown)
        {
            Log($"both grips -> toggle settings UI (was visible={_settingsUiVisible})");
            ToggleSettingsUi();
        }
        _bothGripActionsWereDown = bothGrips;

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

        // Ray from each controller; the nearest hit owns the pointer, and
        // that hand's trigger action is the click.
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

            var m = poses[i].mDeviceToAbsoluteTracking;
            var origin = new Vec3(m.m3, m.m7, m.m11);
            var direction = new Vec3(-m.m2, -m.m6, -m.m10).Normalized();
            // Intersect the ray with the green-screen plane ourselves and
            // express the hit directly in UI-element coordinates
            // (1024x680 panel space, handle margin at negative y), so the
            // pointer position matches the drawn elements exactly.
            var (right, up, back) = BasisFromEuler(
                _settings.Yaw, _settings.Pitch, _settings.Roll);
            var center = new Vec3(_settings.PosX, _settings.PosY, _settings.PosZ);
            if (!RayPlaneHit(origin, direction, center, back, out var hit))
                continue;
            var rel = hit + center * -1;
            float panelX = (float)((Dot(rel, right) / _settings.Width + 0.5) * PanelTexW);
            float panelY = (float)((0.5 - Dot(rel, up) / _settings.Height) * PanelTexH);
            if (panelX < -80 || panelX > PanelTexW + 80 ||
                panelY < -HandleMargin - 20 || panelY > PanelTexH + 80)
                continue;
            float hitDistance = (float)(hit + origin * -1).Length;
            var hitPoint = new PointF(panelX, panelY);
            _rayHitPoints[i] = hitPoint;
            var role = OpenVR.System.GetControllerRoleForTrackedDeviceIndex(i);
            ulong hand = role == ETrackedControllerRole.LeftHand ? _leftHandHandle : _rightHandHandle;
            bool handTrigger = ReadTriggerPulled(hand);
            if (i == _pointerControllerIndex)
            {
                stickyPoint = hitPoint;
                stickyTrigger = handTrigger;
            }
            // Either hand can own the pointer: a hand whose trigger is
            // down wins, otherwise the hand aiming closest to the panel
            // center. (Nearest-by-distance plus a sticky owner locked
            // operation to whichever hand hit first.)
            // SteamVR's laser (and its mouse events) belongs to one hand;
            // pick the hand whose ray point is closest to the last mouse
            // point so the other hand's ray cannot offset the pointer.
            float centerDist = _lastMousePoint is { } mp &&
                               (DateTime.Now - _lastMouseEventAt).TotalMilliseconds < 1000
                ? Math.Abs(panelX - mp.X) + Math.Abs(panelY - mp.Y)
                : Math.Abs(panelX - PanelTexW / 2f) + Math.Abs(panelY - PanelTexH / 2f);
            float score = handTrigger ? centerDist - 100000f : centerDist;
            if (score >= bestScore) continue;

            bestScore = score;
            _lastRayControllerIndex = i;
            bestPoint = hitPoint;
            triggerDown = handTrigger;
        }

        // While a drag/click is held, the owning controller keeps the
        // pointer so it cannot switch hands mid-drag.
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
            // Keep the trigger state current while off-panel: entering the
            // panel with the trigger already held must not count as a press.
            bool anyTrigger = ReadTriggerPulled(_leftHandHandle)
                           || ReadTriggerPulled(_rightHandHandle);
            if (_actionDown && !anyTrigger && !_mouseDown)
                HandlePointer(_pointerPx, down: false, up: true, held: false, fromGreen: true);
            _actionDown = anyTrigger;
            return; // mouse events (if any) own the pointer
        }

        _lastRayHitAt = DateTime.Now;
        bool downEdge = triggerDown && !_actionDown;
        bool upEdge = !triggerDown && _actionDown;
        _actionDown = triggerDown;
        if (downEdge) Log($"trigger action down at {bestPoint}");
        if (upEdge) Log("trigger action up");

        HandlePointer(bestPoint ?? _pointerPx,
            down: downEdge && !_mouseDown,
            up: upEdge && !_mouseDown,
            held: triggerDown || _mouseDown,
            fromGreen: true);
    }
}
