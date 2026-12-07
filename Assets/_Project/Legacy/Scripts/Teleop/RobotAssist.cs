using System;
using System.Collections.Generic;
using System.Globalization;
using GemStore.Network;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.Interactors;
using UnityEngine.XR.Interaction.Toolkit.UI;

namespace GemStore.Teleop
{
    public enum AssistCalibStep
    {
        Idle,
        Moving,   // robot is going to calibration point i
        Touch,    // waiting for the trigger on the nozzle tip
        Review    // 3 points captured: show errors, Accept / Redo
    }

    /// <summary>
    /// SUPERSEDED by <see cref="MaintenanceFlowOld"/> (4-point calibration, one screen at a time). Kept for reference; not in any scene.
    /// Maintenance scene talking to OUR robot_server.py (the same server customer orders use). Robot frame = User Frame 1 / Tool Frame 1, mm.
    /// - robot_pose (10 Hz): AR marker of the real nozzle. maint_info: maintenance polygon drawn on the table.
    /// - Robot-assisted calibration: calib_goto(i) -> calib_ready -> touch the nozzle with the RIGHT controller tip + trigger.
    /// - Point mode (default): right ray hits the table plane; trigger = goto_xy, Pick = pick_here (with a confirm).
    /// - Follow mode: the existing <see cref="TeleopController"/> sends teleop x,y at 10 Hz while the deadman is held; release sends enable:false.
    /// The panel is built at runtime (World Space canvas + TextMeshPro).
    /// </summary>
    [DisallowMultipleComponent]
    public class RobotAssist : MonoBehaviour
    {
        [Serializable] private class Pose { public float x, y, z, r; public int mode; public bool moving; public bool grip; }
        [Serializable] private class CalibReady { public int index; public float x, y, z; }
        [Serializable] private class Reason { public string cmd; public string reason; public string requestId; public string message; public string status; public bool following; public bool clamped; }
        [Serializable] private class Info { public float[][] area; }


        private RobotLink link;
        private RobotCalibration calibration;
        private TeleopController controller;
        private NearFarInteractor rightInteractor;

        // robot feedback
        private float lastPoseTime = -100f;
        private Vector3 poseMm;
        private readonly List<Vector2> areaMm = new List<Vector2>();
        private float nextInfoRequest;
        private bool serverFollowing;
        private bool serverClamped;

        // calibration flow
        private readonly Vector3[] robotPts = new Vector3[3];
        private readonly Vector3[] worldPts = new Vector3[3];
        private float[] errorsMm;
        private int calibIndex;
        private float calibSentAt;

        // point mode / commands
        private bool pointValid;
        private Vector2 pointMm;
        private Vector3 pointUnity;
        private bool pointInside;
        private bool confirmingPick;
        private ConfirmKind confirmKind;
        private string pendingRequestId;
        private int requestCounter;

        // visuals + panel
        private GameObject ghost;
        private TMP_Text ghostLabel;
        private GameObject robotMarker;
        private LineRenderer areaLine;
        private TMP_Text statusLabel;
        private TMP_Text offsetLabel;
        private Button calibButton, acceptButton, redoButton, cancelButton, followButton, pickButton, placeButton, yesButton, noButton, offsetMinus, offsetPlus;
        private GameObject panelRoot;

        private enum ConfirmKind { Pick, Place }

        public static RobotAssist Instance { get; private set; }

        public AssistCalibStep CalibStep { get; private set; }
        public bool FollowMode { get; private set; }
        public string Status { get; private set; } = "Point mode: aim at the table, press the trigger to move there.";
        public bool HasPose => Time.unscaledTime - lastPoseTime < 2f;
        public Vector3 PoseMm => poseMm;
        public bool PointInside => pointInside;
        public Vector2 PointMm => pointMm;
        public bool PointValid => pointValid;
        public IReadOnlyList<Vector2> AreaMm => areaMm;
        public float[] ErrorsMm => errorsMm;
        public bool ConfirmingPick => confirmingPick;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Instance = null;

        private void Awake() => Instance = this;

        private void OnDestroy()
        {
            Detach();
            SetCalibrationInputBlocked(false);
            if (tipSphere != null) Destroy(tipSphere);
            if (Instance == this) Instance = null;
            if (panelRoot != null) Destroy(panelRoot);
            if (ghost != null) Destroy(ghost);
            if (robotMarker != null) Destroy(robotMarker);
            if (areaLine != null) Destroy(areaLine.gameObject);
        }

        private void Start()
        {
            BuildPanel();
            BuildVisuals();
            Refresh();
        }

        // ------------------------------------------------------------------------------------------------------
        // Wiring
        // ------------------------------------------------------------------------------------------------------

        private void Attach()
        {
            link = RobotLink.Instance;
            if (link != null)
            {
                link.OnMessage += HandleMessage;
                link.OnConnectionChanged += HandleConnection;
            }
        }

        private void Detach()
        {
            if (link != null)
            {
                link.OnMessage -= HandleMessage;
                link.OnConnectionChanged -= HandleConnection;
                link = null;
            }
        }

        private void HandleConnection(bool up)
        {
            if (up) nextInfoRequest = 0f;
            else if (CalibStep == AssistCalibStep.Moving || CalibStep == AssistCalibStep.Touch) CancelCalibration("robot link lost");
            Refresh();
        }

        private void FindParts()
        {
            if (calibration == null) calibration = RobotCalibration.Instance;
            if (controller == null) controller = TeleopController.Instance;
            if (rightInteractor == null)
            {
                foreach (NearFarInteractor nf in FindObjectsByType<NearFarInteractor>(FindObjectsInactive.Exclude))
                {
                    if (nf.transform.parent != null && nf.transform.parent.name.StartsWith("Right")) rightInteractor = nf;
                }
            }

            if (controller != null) controller.FollowEnabled = FollowMode && CalibStep == AssistCalibStep.Idle;
        }

        // ------------------------------------------------------------------------------------------------------
        // Messages
        // ------------------------------------------------------------------------------------------------------

        private void HandleMessage(string type, string json)
        {
            try
            {
                switch (type)
                {
                    case "robot_pose":
                        Pose p = JsonUtility.FromJson<Pose>(json);
                        poseMm = new Vector3(p.x, p.y, p.z);
                        lastPoseTime = Time.unscaledTime;
                        break;
                    case "maint_info":
                        ParseArea(json);
                        break;
                    case "calib_ready":
                        OnCalibReady(JsonUtility.FromJson<CalibReady>(json));
                        break;
                    case "goto_done":
                        Status = "Arrived.";
                        break;
                    case "teleop_state":
                        Reason t = JsonUtility.FromJson<Reason>(json);
                        serverFollowing = t.following;
                        serverClamped = t.clamped;
                        if (t.clamped) Status = "Target clamped to the maintenance area.";
                        break;
                    case "cmd_error":
                        Reason e = JsonUtility.FromJson<Reason>(json);
                        Status = $"Robot refused {e.cmd}: {e.reason}";
                        Debug.LogWarning("[Assist] " + Status);
                        if (e.cmd == "calib_goto" && CalibStep != AssistCalibStep.Idle) CancelCalibration(Status);
                        break;
                    case "status":
                        Reason s = JsonUtility.FromJson<Reason>(json);
                        if (!string.IsNullOrEmpty(pendingRequestId) && s.requestId == pendingRequestId)
                        {
                            Status = $"{(confirmKind == ConfirmKind.Pick ? "Pick" : "Place")}: {s.status} {s.message}".Trim();
                            if (s.status == "done" || s.status == "error") pendingRequestId = null;
                        }
                        break;
                }
            }
            catch (ArgumentException)
            {
                Debug.LogWarning("[Assist] Bad " + type + " message: " + json);
            }

            Refresh();
        }

        // maint_info has nested arrays that JsonUtility cannot read: parse "area":[[x,y],...] by hand.
        private void ParseArea(string json)
        {
            int start = json.IndexOf("\"area\"", StringComparison.Ordinal);
            if (start < 0) return;
            int open = json.IndexOf('[', start);
            if (open < 0) return;
            int depth = 0, end = -1;
            for (int i = open; i < json.Length; i++)
            {
                if (json[i] == '[') depth++;
                else if (json[i] == ']' && --depth == 0) { end = i; break; }
            }

            if (end < 0) return;
            string body = json.Substring(open + 1, end - open - 1);
            areaMm.Clear();
            foreach (string pair in body.Split(new[] { '[' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] n = pair.Replace("]", string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                if (n.Length >= 2 && float.TryParse(n[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
                    && float.TryParse(n[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y))
                {
                    areaMm.Add(new Vector2(x, y));
                }
            }

            UpdateAreaLine();
        }

        // ------------------------------------------------------------------------------------------------------
        // Commands
        // ------------------------------------------------------------------------------------------------------

        private bool Send(string json)
        {
            if (link == null || !link.IsConnected)
            {
                Status = "Robot not connected.";
                return false;
            }

            return link.SendRaw(json);
        }

        public bool CanCommand => calibration != null && calibration.IsCalibrated && calibration.State == CalibrationState.Idle
                                  && link != null && link.IsConnected && (controller == null || !controller.EStopLocked) && CalibStep == AssistCalibStep.Idle;

        public void GotoXY(float x, float y)
        {
            if (controller != null && controller.Following) return;
            Send("{\"type\":\"goto_xy\",\"x\":" + x.ToString("F1", CultureInfo.InvariantCulture) + ",\"y\":" + y.ToString("F1", CultureInfo.InvariantCulture) + "}");
            Status = string.Format(CultureInfo.InvariantCulture, "Going to x {0:F0} y {1:F0}...", x, y);
        }

        /// <summary>Pick / Place buttons (and the old macro entry point): asks for a confirm, then sends pick_here / place_here.</summary>
        public void RequestMacro(MacroKind kind)
        {
            if (kind == MacroKind.None || CalibStep != AssistCalibStep.Idle) return;
            if (!HasPose) { Status = "No robot pose yet."; Refresh(); return; }
            if (controller != null && controller.EStopLocked) { Status = "E-STOP active."; Refresh(); return; }
            confirmKind = kind == MacroKind.Pick ? ConfirmKind.Pick : ConfirmKind.Place;
            confirmingPick = true;
            Status = string.Format(CultureInfo.InvariantCulture, "{0} here? x {1:F0} y {2:F0}", confirmKind, poseMm.x, poseMm.y);
            Refresh();
        }

        public void ConfirmMacro(bool yes)
        {
            if (!confirmingPick) return;
            confirmingPick = false;
            if (!yes) { Status = "Cancelled."; Refresh(); return; }
            if (controller != null && controller.Following) controller.HandleFocusLost(); // sends enable:false
            pendingRequestId = "maint-" + (++requestCounter) + "-" + (int)(Time.unscaledTime * 1000f);
            string cmd = confirmKind == ConfirmKind.Pick ? "pick_here" : "place_here";
            Send($"{{\"type\":\"{cmd}\",\"requestId\":\"{pendingRequestId}\"}}");
            Status = cmd + " sent...";
            Refresh();
        }

        public void SetFollowMode(bool on)
        {
            FollowMode = on;
            if (!on && controller != null && controller.Following) controller.HandleFocusLost();
            if (controller != null) controller.FollowEnabled = on;
            Status = on ? "Follow mode: hold the right grip, the arm follows your hand (x, y)." : "Point mode: aim at the table, press the trigger to move there.";
            Refresh();
        }

        // ------------------------------------------------------------------------------------------------------
        // Robot-assisted calibration
        // Capture: RIGHT controller A (primary) = take the point, LEFT X (primary) = undo the last point, B stays E-STOP.
        // Hand tracking fallback: hold a right-hand pinch for 1 s. Keyboard for the XR Interaction Simulator: N = A, U = X.
        // A press samples the tip for 0.5 s, needs < 2 mm movement and uses the average.
        // ------------------------------------------------------------------------------------------------------

        private const float SampleSeconds = 0.5f;
        private const float MaxMoveMm = 2f;
        private const float PinchSeconds = 1f;
        private const float ConfirmWindowSeconds = 10f;

        private InputAction captureAction, undoAction, pinchAction;
        private bool capturePressed, undoPressed; // set by the actions, consumed in Update (works with any Input System update mode)
        private float pinchHeldSince = -1f;
        private bool pinchFired;
        private bool sampling;
        private float sampleStart;
        private readonly List<Vector3> samples = new List<Vector3>();
        private float holdStillUntil;
        private float acceptArmedUntil;
        private GameObject tipSphere;
        private TMP_Text tipLabel;
        private string liveText = string.Empty;
        private AudioClip clickClip;

        /// <summary>True for about 3 s after a capture was refused because the tip moved.</summary>
        public bool HoldStillWarning => Time.unscaledTime < holdStillUntil;

        /// <summary>True while the tip is being sampled (0.5 s after the A press).</summary>
        public bool Sampling => sampling;

        private void MakeCalibrationActions()
        {
            captureAction = new InputAction("CalibCapture", InputActionType.Button);
            captureAction.AddBinding("<XRController>{RightHand}/primaryButton");
            captureAction.AddBinding("<Keyboard>/n");
            undoAction = new InputAction("CalibUndo", InputActionType.Button);
            undoAction.AddBinding("<XRController>{LeftHand}/primaryButton");
            undoAction.AddBinding("<Keyboard>/u");
            captureAction.performed += _ => capturePressed = true;
            undoAction.performed += _ => undoPressed = true;
            pinchAction = new InputAction("CalibPinch", InputActionType.Button);
            pinchAction.AddBinding("<MetaAimHand>{RightHand}/indexPressed");
        }

        private void OnEnable()
        {
            if (captureAction == null) MakeCalibrationActions();
            captureAction.Enable();
            undoAction.Enable();
            pinchAction.Enable();
        }

        private void OnDisable()
        {
            captureAction?.Disable();
            undoAction?.Disable();
            pinchAction?.Disable();
            SetCalibrationInputBlocked(false);
        }

        public void BeginCalibration()
        {
            FindParts();
            if (calibration == null || link == null || !link.IsConnected) { Status = "Connect to the robot first."; Refresh(); return; }
            if (controller != null && controller.Following) controller.HandleFocusLost();
            calibIndex = 0;
            errorsMm = null;
            sampling = false;
            acceptArmedUntil = 0f;
            holdStillUntil = 0f;
            RequestCalibPoint();
        }

        private void RequestCalibPoint()
        {
            CalibStep = AssistCalibStep.Moving;
            calibSentAt = Time.unscaledTime;
            Send($"{{\"type\":\"calib_goto\",\"index\":{calibIndex}}}");
            Status = $"Robot moving to calibration point {calibIndex + 1}/3...";
            Refresh();
        }

        private void OnCalibReady(CalibReady r)
        {
            if (CalibStep != AssistCalibStep.Moving || r.index != calibIndex) return;
            robotPts[calibIndex] = new Vector3(r.x, r.y, r.z);
            CalibStep = AssistCalibStep.Touch;
            Status = $"Point {calibIndex + 1}/3: touch the nozzle tip, hold still, press A";
        }

        /// <summary>Records a tip position as the current calibration point (called with the 0.5 s average; also callable from tests).</summary>
        public void CaptureTip(Vector3? tipOverride = null)
        {
            if (CalibStep != AssistCalibStep.Touch) return;
            worldPts[calibIndex] = tipOverride ?? calibration.TipPosition;
            calibIndex++;
            if (calibIndex < 3) { RequestCalibPoint(); return; }
            Vector3[] tracking = new Vector3[3];
            for (int i = 0; i < 3; i++) tracking[i] = calibration.WorldToTracking(worldPts[i]);
            if (RobotFrame.TrySolve(tracking, robotPts, out RobotFrame frame, out string error))
            {
                errorsMm = frame.ErrorsMm;
                CalibStep = AssistCalibStep.Review;
                Status = $"Errors mm: {errorsMm[0]:F1} / {errorsMm[1]:F1} / {errorsMm[2]:F1}" + (frame.MaxErrorMm > RobotCalibration.WarnErrorMm ? "  (above 5: Redo)" : "");
            }
            else
            {
                CalibStep = AssistCalibStep.Idle;
                Status = "Calibration failed: " + error;
            }

            Refresh();
        }

        /// <summary>Accept. Above the 5 mm warning the first press only arms it; a second press within 10 s confirms.</summary>
        public void AcceptCalibration()
        {
            if (CalibStep != AssistCalibStep.Review) return;
            float max = Mathf.Max(errorsMm[0], Mathf.Max(errorsMm[1], errorsMm[2]));
            if (max > RobotCalibration.WarnErrorMm && Time.unscaledTime > acceptArmedUntil)
            {
                acceptArmedUntil = Time.unscaledTime + ConfirmWindowSeconds;
                Status = $"Error {max:F1} mm is above 5 mm. Press ACCEPT again to keep it, or REDO.";
                Refresh();
                return;
            }

            if (calibration.ApplyCalibration(worldPts, robotPts, true, out string error)) Status = "Calibrated (robot-assisted).";
            else Status = "Calibration failed: " + error;
            CalibStep = AssistCalibStep.Idle;
            Refresh();
        }

        public void RedoCalibration() => BeginCalibration();

        public void CancelCalibration(string why = "Calibration cancelled.")
        {
            CalibStep = AssistCalibStep.Idle;
            sampling = false;
            Status = why;
            Refresh();
        }

        /// <summary>Drops the last captured point (left X). The robot goes back to that point.</summary>
        public void UndoPoint()
        {
            if (CalibStep != AssistCalibStep.Touch && CalibStep != AssistCalibStep.Review) return;
            int captured = CalibStep == AssistCalibStep.Review ? 3 : calibIndex;
            if (captured <= 0) { Status = "Nothing to undo."; Refresh(); return; }
            calibIndex = captured - 1;
            errorsMm = null;
            sampling = false;
            acceptArmedUntil = 0f;
            RequestCalibPoint();
            Status = $"Undid point {calibIndex + 1}. The robot returns to it...";
        }

        /// <summary>A press: start the 0.5 s sampling (test hook too).</summary>
        public void PressCapture()
        {
            if (CalibStep != AssistCalibStep.Touch || sampling) return;
            sampling = true;
            sampleStart = Time.unscaledTime;
            samples.Clear();
            holdStillUntil = 0f;
            Status = "Sampling... hold still";
        }

        private void UpdateSampling()
        {
            samples.Add(calibration.TipPosition);
            if (Time.unscaledTime - sampleStart < SampleSeconds) return;
            sampling = false;
            Vector3 mean = Vector3.zero;
            foreach (Vector3 s in samples) mean += s;
            mean /= samples.Count;
            float spread = 0f;
            for (int i = 0; i < samples.Count; i++)
                for (int j = i + 1; j < samples.Count; j++)
                    spread = Mathf.Max(spread, (samples[i] - samples[j]).magnitude);
            if (spread * 1000f >= MaxMoveMm)
            {
                holdStillUntil = Time.unscaledTime + 3f;
                Status = $"Hold still - try again (moved {spread * 1000f:F1} mm)";
                Refresh();
                return;
            }

            Feedback(mean);
            CaptureTip(mean);
        }

        private void Feedback(Vector3 at)
        {
            UnityEngine.XR.InputDevice device = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.RightHand);
            if (device.isValid && device.TryGetHapticCapabilities(out UnityEngine.XR.HapticCapabilities caps) && caps.supportsImpulse)
                device.SendHapticImpulse(0u, 0.6f, 0.12f);
            if (clickClip == null)
            {
                const int rate = 44100, n = 2200;
                var data = new float[n];
                for (int i = 0; i < n; i++) data[i] = Mathf.Sin(2f * Mathf.PI * 1800f * i / rate) * Mathf.Exp(-i / 350f) * 0.6f;
                clickClip = AudioClip.Create("calib_click", n, 1, rate, false);
                clickClip.SetData(data, 0);
            }

            AudioSource.PlayClipAtPoint(clickClip, at, 1f);
        }

        /// <summary>Distance from the tip to where point <c>calibIndex</c> should be, from the first two points (table assumed level).</summary>
        private bool TryExpectedPoint(out Vector3 expectedWorld)
        {
            expectedWorld = default;
            if (calibIndex < 2 || calibration == null) return false;
            var u = new[] { calibration.WorldToTracking(worldPts[0]), calibration.WorldToTracking(worldPts[1]), calibration.WorldToTracking(worldPts[0]) + Vector3.up * 0.1f };
            var r = new[] { robotPts[0], robotPts[1], robotPts[0] + new Vector3(0f, 0f, 100f) };
            if (!RobotFrame.TrySolve(u, r, out RobotFrame frame, out _)) return false;
            expectedWorld = calibration.TrackingToWorld(frame.ToUnity(robotPts[calibIndex]));
            return true;
        }

        private void UpdateCalibrationVisuals()
        {
            bool show = CalibStep != AssistCalibStep.Idle && calibration != null;
            if (!show)
            {
                if (tipSphere != null) { Destroy(tipSphere); tipSphere = null; tipLabel = null; }
                liveText = string.Empty;
                return;
            }

            if (tipSphere == null)
            {
                tipSphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                tipSphere.name = "Assist_TipSphere";
                tipSphere.transform.localScale = Vector3.one * 0.005f; // 5 mm
                Destroy(tipSphere.GetComponent<Collider>());
                var mr = tipSphere.GetComponent<MeshRenderer>();
                mr.sharedMaterial = UnlitMaterial(Color.white);
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                var labelGo = new GameObject("Assist_TipLabel");
                tipLabel = labelGo.AddComponent<TextMeshPro>();
                tipLabel.fontSize = 0.16f;
                tipLabel.alignment = TextAlignmentOptions.Center;
                tipLabel.rectTransform.sizeDelta = new Vector2(0.5f, 0.1f);
                labelGo.transform.SetParent(tipSphere.transform, false);
                labelGo.transform.localScale = Vector3.one / 0.005f;
            }

            Vector3 tip = calibration.TipPosition;
            tipSphere.transform.position = tip;
            if (tipLabel != null)
            {
                string label;
                if (CalibStep == AssistCalibStep.Touch || CalibStep == AssistCalibStep.Moving)
                {
                    Vector3 p = robotPts[calibIndex];
                    label = CalibStep == AssistCalibStep.Touch
                        ? string.Format(CultureInfo.InvariantCulture, "P{0}/3  x {1:F0} y {2:F0} z {3:F0}", calibIndex + 1, p.x, p.y, p.z)
                        : $"P{calibIndex + 1}/3 (robot moving)";
                }
                else label = "tip";

                tipLabel.text = label;
                Camera cam = Camera.main;
                Transform t = tipLabel.transform;
                t.position = tip + Vector3.up * 0.025f;
                if (cam != null) t.rotation = Quaternion.LookRotation(t.position - cam.transform.position);
            }

            if (CalibStep == AssistCalibStep.Touch)
            {
                if (TryExpectedPoint(out Vector3 expected))
                {
                    float mm = (tip - expected).magnitude * 1000f;
                    liveText = string.Format(CultureInfo.InvariantCulture, "Tip to expected nozzle: {0:F1} mm  (should be near 0 when touching)", mm);
                }
                else
                {
                    Vector3 p = robotPts[calibIndex];
                    liveText = string.Format(CultureInfo.InvariantCulture, "Robot point P{0}: x {1:F0}  y {2:F0}  z {3:F0} mm", calibIndex + 1, p.x, p.y, p.z);
                }

                if (hintText != null) hintText.text = liveText;
            }
        }

        private void UpdateCalibrationInput()
        {
            bool calibrating = CalibStep != AssistCalibStep.Idle;
            SetCalibrationInputBlocked(calibrating);
            if (!calibrating)
            {
                sampling = false;
                pinchHeldSince = -1f;
                capturePressed = undoPressed = false; // A / X are also precision / pick outside calibration: forget those presses
                return;
            }

            bool undo = undoPressed; undoPressed = false;
            bool capture = capturePressed; capturePressed = false;
            if (undo) UndoPoint();
            if (CalibStep != AssistCalibStep.Touch) { sampling = false; return; }

            if (sampling) { UpdateSampling(); return; }
            bool press = capture;
            if (pinchAction.IsPressed())
            {
                if (pinchHeldSince < 0f) pinchHeldSince = Time.unscaledTime;
                else if (!pinchFired && Time.unscaledTime - pinchHeldSince >= PinchSeconds) { pinchFired = true; press = true; }
            }
            else { pinchHeldSince = -1f; pinchFired = false; }

            if (press) PressCapture();
        }

        // The right ray / UI interactor is off while calibrating, so the A press and the pinch do nothing else.
        private void SetCalibrationInputBlocked(bool blocked)
        {
            if (rightInteractor != null && rightInteractor.enabled == blocked) rightInteractor.enabled = !blocked;
        }

        public void AdjustTipOffset(float deltaMm)
        {
            FindParts();
            if (calibration == null) return;
            Vector3 o = calibration.TipOffsetMm;
            o.z += deltaMm;
            calibration.TipOffsetMm = o;
            Refresh();
        }

        // ------------------------------------------------------------------------------------------------------
        // Update
        // ------------------------------------------------------------------------------------------------------

        private void Update()
        {
            if (link == null && RobotLink.Instance != null) Attach();
            FindParts();

            if (link != null && link.IsConnected && areaMm.Count == 0 && Time.unscaledTime >= nextInfoRequest)
            {
                nextInfoRequest = Time.unscaledTime + 3f;
                link.SendRaw("{\"type\":\"maint_info\"}");
            }

            if (controller != null && controller.EStopLocked && (CalibStep != AssistCalibStep.Idle || confirmingPick))
            {
                confirmingPick = false;
                CancelCalibration("E-STOP: cancelled.");
            }

            if (CalibStep == AssistCalibStep.Moving && Time.unscaledTime - calibSentAt > 90f) CancelCalibration("Robot did not reach the point.");

            UpdateCalibrationInput();
            UpdateCalibrationVisuals();
            bool press = CalibStep == AssistCalibStep.Idle && rightInteractor != null && rightInteractor.enabled && rightInteractor.activateInput.ReadWasPerformedThisFrame() && !PointingAtUi();

            UpdatePoint(press);
            UpdateRobotMarker();
        }

        private bool PointingAtUi()
        {
            return rightInteractor != null && rightInteractor.TryGetCurrentUIRaycastResult(out UnityEngine.EventSystems.RaycastResult r) && r.isValid;
        }

        /// <summary>Test hook: replaces the right ray.</summary>
        public Func<Ray> RayOverride { get; set; }

        /// <summary>Test hook: replaces the trigger press in point mode (true = pressed this frame).</summary>
        public Func<bool> TriggerOverride { get; set; }

        private void UpdatePoint(bool press)
        {
            pointValid = false;
            bool active = !FollowMode && CalibStep == AssistCalibStep.Idle && calibration != null && calibration.IsCalibrated
                          && calibration.State == CalibrationState.Idle && !confirmingPick;
            if (active)
            {
                Ray ray;
                bool haveRay = true;
                if (RayOverride != null) ray = RayOverride();
                else if (rightInteractor != null && rightInteractor.curveOrigin != null) ray = new Ray(rightInteractor.curveOrigin.position, rightInteractor.curveOrigin.forward);
                else { ray = default; haveRay = false; }

                if (haveRay && controller != null && controller.TryHitTable(ray, out Vector3 hit))
                {
                    pointValid = true;
                    pointUnity = hit;
                    Vector3 mm = calibration.UnityToRobot(hit);
                    pointMm = new Vector2(mm.x, mm.y);
                    pointInside = areaMm.Count < 3 || InsidePolygon(pointMm);
                }
            }

            if (TriggerOverride != null) press = TriggerOverride();
            if (active && pointValid && press)
            {
                if (!CanCommand) return;
                if (!pointInside) { Status = "Outside the maintenance area."; Refresh(); }
                else GotoXY(pointMm.x, pointMm.y);
            }

            if (ghost != null)
            {
                ghost.SetActive(pointValid);
                if (pointValid)
                {
                    ghost.transform.position = pointUnity;
                    ghost.GetComponent<MeshRenderer>().sharedMaterial.color = pointInside ? new Color(0.2f, 0.9f, 0.4f) : new Color(0.95f, 0.25f, 0.2f);
                    ghostLabel.text = string.Format(CultureInfo.InvariantCulture, "x {0:F0}  y {1:F0}\n{2}", pointMm.x, pointMm.y, pointInside ? "inside area" : "OUTSIDE area");
                    Camera cam = Camera.main;
                    if (cam != null)
                    {
                        Transform t = ghostLabel.transform;
                        t.position = pointUnity + Vector3.up * 0.05f;
                        t.rotation = Quaternion.LookRotation(t.position - cam.transform.position);
                    }
                }
            }
        }

        private bool InsidePolygon(Vector2 p)
        {
            bool inside = false;
            for (int i = 0, j = areaMm.Count - 1; i < areaMm.Count; j = i++)
            {
                Vector2 a = areaMm[i], b = areaMm[j];
                if ((a.y > p.y) != (b.y > p.y) && p.x < (b.x - a.x) * (p.y - a.y) / (b.y - a.y) + a.x) inside = !inside;
            }

            return inside;
        }

        private void UpdateRobotMarker()
        {
            if (robotMarker == null) return;
            bool show = HasPose && calibration != null && calibration.IsCalibrated;
            robotMarker.SetActive(show);
            if (show) robotMarker.transform.position = calibration.RobotToUnity(poseMm);
        }

        // ------------------------------------------------------------------------------------------------------
        // Visuals
        // ------------------------------------------------------------------------------------------------------

        private static Material UnlitMaterial(Color c)
        {
            return new Material(Shader.Find("Universal Render Pipeline/Unlit")) { color = c };
        }

        private void BuildVisuals()
        {
            ghost = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            ghost.name = "Assist_GhostNozzle";
            ghost.transform.localScale = Vector3.one * 0.014f;
            Destroy(ghost.GetComponent<Collider>());
            var gr = ghost.GetComponent<MeshRenderer>();
            gr.sharedMaterial = UnlitMaterial(Color.green);
            gr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            ghost.SetActive(false);
            var labelGo = new GameObject("Assist_GhostLabel");
            labelGo.transform.SetParent(ghost.transform, false);
            ghostLabel = labelGo.AddComponent<TextMeshPro>();
            ghostLabel.fontSize = 0.18f;
            ghostLabel.alignment = TextAlignmentOptions.Center;
            ghostLabel.rectTransform.sizeDelta = new Vector2(0.4f, 0.1f);
            labelGo.transform.localScale = Vector3.one / 0.014f;

            robotMarker = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            robotMarker.name = "Assist_RobotMarker";
            robotMarker.transform.localScale = Vector3.one * 0.02f;
            Destroy(robotMarker.GetComponent<Collider>());
            var rr = robotMarker.GetComponent<MeshRenderer>();
            rr.sharedMaterial = UnlitMaterial(new Color(1f, 0.6f, 0.1f));
            rr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            robotMarker.SetActive(false);

            var lineGo = new GameObject("Assist_AreaPolygon");
            areaLine = lineGo.AddComponent<LineRenderer>();
            areaLine.loop = true;
            areaLine.useWorldSpace = true;
            areaLine.widthMultiplier = 0.004f;
            areaLine.sharedMaterial = UnlitMaterial(new Color(0.3f, 0.8f, 1f));
            areaLine.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            areaLine.positionCount = 0;
            if (calibration == null) calibration = RobotCalibration.Instance;
            if (calibration != null) calibration.OnCalibrationChanged += UpdateAreaLine;
        }

        private void UpdateAreaLine()
        {
            if (areaLine == null) return;
            if (calibration == null) calibration = RobotCalibration.Instance;
            if (calibration == null || !calibration.IsCalibrated || areaMm.Count < 3) { areaLine.positionCount = 0; return; }
            float z = calibration.Config != null ? calibration.Config.tableZ : 0f;
            areaLine.positionCount = areaMm.Count;
            for (int i = 0; i < areaMm.Count; i++) areaLine.SetPosition(i, calibration.RobotToUnity(new Vector3(areaMm[i].x, areaMm[i].y, z)));
        }

        // ------------------------------------------------------------------------------------------------------
        // Panel: ONE screen, three numbered steps, a big "what to do now" banner. World Space canvas + TextMeshPro.
        // The older Actions / manual Calibration panels are hidden behind "Advanced".
        // ------------------------------------------------------------------------------------------------------

        private static readonly Color Green = new Color(0.20f, 0.68f, 0.35f);
        private static readonly Color Red = new Color(0.80f, 0.25f, 0.20f);
        private static readonly Color Orange = new Color(0.90f, 0.62f, 0.15f);
        private static readonly Color Blue = new Color(0.22f, 0.45f, 0.80f);
        private static readonly Color Grey = new Color(0.22f, 0.25f, 0.32f);
        private static readonly Color Dim = new Color(0.30f, 0.33f, 0.40f);

        private Image chipRobot, chipCalib, chipMode, bannerBg;
        private TMP_Text chipRobotText, chipCalibText, chipModeText, bannerText, hintText;
        private Button pointButton, backButton, advancedButton;
        private GameObject calibRow, advancedRow, step1Button, modeRow, actionRow, confirmRow;
        private bool advancedOn;
        private GameObject legacyActions, legacyCalibration;

        private void BuildPanel()
        {
            panelRoot = new GameObject("RobotAssistPanel", typeof(RectTransform));
            var rect = panelRoot.GetComponent<RectTransform>();
            rect.sizeDelta = new Vector2(1000f, 960f);
            rect.localScale = Vector3.one * 0.0005f;
            panelRoot.AddComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            panelRoot.AddComponent<TrackedDeviceGraphicRaycaster>();
            panelRoot.layer = LayerMask.NameToLayer("UI");

            // main panel in the middle; older panels go below / left, hidden until "Advanced"
            panelRoot.transform.position = new Vector3(0f, 1.2f, 0.8f);
            panelRoot.transform.rotation = Quaternion.identity;
            TeleopActionsPanel actions = FindAnyObjectByType<TeleopActionsPanel>(FindObjectsInactive.Include);
            CalibrationPanel manual = FindAnyObjectByType<CalibrationPanel>(FindObjectsInactive.Include);
            if (actions != null) { legacyActions = actions.gameObject; legacyActions.transform.position = new Vector3(0f, 0.62f, 0.8f); legacyActions.SetActive(false); }
            if (manual != null) { legacyCalibration = manual.gameObject; legacyCalibration.transform.position = new Vector3(-0.62f, 0.78f, 0.8f); legacyCalibration.SetActive(false); }

            var bg = NewImage("Background", panelRoot.transform, new Color(0.04f, 0.05f, 0.09f, 0.94f));
            bg.raycastTarget = false;
            Stretch(bg.rectTransform);

            // status chips
            chipRobot = NewChip("ChipRobot", new Vector2(-330f, 415f), out chipRobotText);
            chipCalib = NewChip("ChipCalib", new Vector2(0f, 415f), out chipCalibText);
            chipMode = NewChip("ChipMode", new Vector2(330f, 415f), out chipModeText);

            // banner: what to do now
            bannerBg = NewImage("Banner", panelRoot.transform, Blue);
            bannerBg.raycastTarget = false;
            Place(bannerBg.rectTransform, new Vector2(0f, 290f), new Vector2(960f, 150f));
            bannerText = NewText("BannerText", 40f, FontStyles.Bold, new Vector2(0f, 290f), new Vector2(920f, 140f));
            bannerText.textWrappingMode = TextWrappingModes.Normal;
            statusLabel = NewText("Status", 28f, FontStyles.Italic, new Vector2(0f, 195f), new Vector2(960f, 44f));
            statusLabel.color = new Color(0.75f, 0.78f, 0.85f);

            // step 1
            SectionLabel("1   CALIBRATE  (once per setup)", 150f);
            calibButton = NewButton("CalibrateButton", new Vector2(0f, 85f), new Vector2(960f, 90f), Orange, "Calibrate with robot", 42f, () => BeginCalibration());
            step1Button = calibButton.gameObject;
            calibRow = new GameObject("CalibRow", typeof(RectTransform));
            calibRow.transform.SetParent(panelRoot.transform, false);
            Place(calibRow.GetComponent<RectTransform>(), new Vector2(0f, 85f), new Vector2(960f, 90f));
            acceptButton = NewButton("AcceptButton", new Vector2(-330f, 0f), new Vector2(290f, 90f), Green, "Accept", 38f, () => AcceptCalibration(), calibRow.transform);
            redoButton = NewButton("RedoButton", new Vector2(0f, 0f), new Vector2(290f, 90f), Orange, "Redo", 38f, () => RedoCalibration(), calibRow.transform);
            cancelButton = NewButton("CancelButton", new Vector2(330f, 0f), new Vector2(290f, 90f), Grey, "Cancel", 38f, () => CancelCalibration(), calibRow.transform);

            // step 2
            SectionLabel("2   HOW TO MOVE THE ARM", 10f);
            modeRow = new GameObject("ModeRow", typeof(RectTransform));
            modeRow.transform.SetParent(panelRoot.transform, false);
            Place(modeRow.GetComponent<RectTransform>(), new Vector2(0f, -55f), new Vector2(960f, 90f));
            pointButton = NewButton("PointButton", new Vector2(-240f, 0f), new Vector2(470f, 90f), Blue, "POINT\n<size=60%>aim + trigger</size>", 38f, () => SetFollowMode(false), modeRow.transform);
            followButton = NewButton("FollowButton", new Vector2(240f, 0f), new Vector2(470f, 90f), Blue, "FOLLOW\n<size=60%>hold grip</size>", 38f, () => SetFollowMode(true), modeRow.transform);

            // step 3
            SectionLabel("3   PICK / PLACE  at the arm's position", -150f);
            actionRow = new GameObject("ActionRow", typeof(RectTransform));
            actionRow.transform.SetParent(panelRoot.transform, false);
            Place(actionRow.GetComponent<RectTransform>(), new Vector2(0f, -215f), new Vector2(960f, 90f));
            pickButton = NewButton("PickHereButton", new Vector2(-240f, 0f), new Vector2(470f, 90f), Green, "Pick", 44f, () => RequestMacro(MacroKind.Pick), actionRow.transform);
            placeButton = NewButton("PlaceHereButton", new Vector2(240f, 0f), new Vector2(470f, 90f), Blue, "Place", 44f, () => RequestMacro(MacroKind.Place), actionRow.transform);
            confirmRow = new GameObject("ConfirmRow", typeof(RectTransform));
            confirmRow.transform.SetParent(panelRoot.transform, false);
            Place(confirmRow.GetComponent<RectTransform>(), new Vector2(0f, -215f), new Vector2(960f, 90f));
            yesButton = NewButton("YesButton", new Vector2(-240f, 0f), new Vector2(470f, 90f), Green, "YES, GO", 44f, () => ConfirmMacro(true), confirmRow.transform);
            noButton = NewButton("NoButton", new Vector2(240f, 0f), new Vector2(470f, 90f), Red, "NO", 44f, () => ConfirmMacro(false), confirmRow.transform);

            hintText = NewText("Hint", 30f, FontStyles.Normal, new Vector2(0f, -300f), new Vector2(960f, 80f));
            hintText.textWrappingMode = TextWrappingModes.Normal;
            hintText.color = new Color(0.75f, 0.78f, 0.85f);

            // bottom bar: Back + Advanced
            backButton = NewButton("BackButton", new Vector2(-330f, -420f), new Vector2(290f, 70f), Grey, "< Menu", 32f, ModeSwitcher.LoadModeSelect);
            advancedButton = NewButton("AdvancedButton", new Vector2(330f, -420f), new Vector2(290f, 70f), Grey, "Advanced >", 32f, ToggleAdvanced);
            advancedRow = new GameObject("AdvancedRow", typeof(RectTransform));
            advancedRow.transform.SetParent(panelRoot.transform, false);
            Place(advancedRow.GetComponent<RectTransform>(), new Vector2(0f, -420f), new Vector2(400f, 70f));
            offsetMinus = NewButton("TipMinus", new Vector2(-150f, 0f), new Vector2(80f, 70f), Grey, "-", 40f, () => AdjustTipOffset(-2f), advancedRow.transform);
            offsetLabel = NewText("TipOffset", 26f, FontStyles.Normal, Vector2.zero, new Vector2(220f, 70f));
            offsetLabel.transform.SetParent(advancedRow.transform, false);
            offsetPlus = NewButton("TipPlus", new Vector2(150f, 0f), new Vector2(80f, 70f), Grey, "+", 40f, () => AdjustTipOffset(2f), advancedRow.transform);
            advancedRow.SetActive(false);

            SetLayer(panelRoot, LayerMask.NameToLayer("UI"));
        }

        private void ToggleAdvanced()
        {
            advancedOn = !advancedOn;
            advancedRow.SetActive(advancedOn);
            if (legacyActions != null) legacyActions.SetActive(advancedOn);
            if (legacyCalibration != null) legacyCalibration.SetActive(advancedOn);
            advancedButton.GetComponentInChildren<TMP_Text>().text = advancedOn ? "< Advanced" : "Advanced >";
            Refresh();
        }

        private Image NewChip(string name, Vector2 pos, out TMP_Text label)
        {
            Image img = NewImage(name, panelRoot.transform, Grey);
            img.raycastTarget = false;
            Place(img.rectTransform, pos, new Vector2(310f, 70f));
            label = NewText(name + "Text", 30f, FontStyles.Bold, pos, new Vector2(300f, 66f));
            return img;
        }

        private void SectionLabel(string text, float y)
        {
            TMP_Text t = NewText("Section", 30f, FontStyles.Bold, new Vector2(0f, y), new Vector2(960f, 40f));
            t.alignment = TextAlignmentOptions.Left;
            t.color = new Color(1f, 0.82f, 0.35f);
            t.text = text;
        }

        private static void SetLayer(GameObject go, int layer)
        {
            go.layer = layer;
            foreach (Transform c in go.transform) SetLayer(c.gameObject, layer);
        }

        private Image NewImage(string name, Transform parent, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var img = go.AddComponent<Image>();
            img.color = color;
            return img;
        }

        private TMP_Text NewText(string name, float size, FontStyles style, Vector2 pos, Vector2 sizeDelta)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(panelRoot.transform, false);
            Place(go.GetComponent<RectTransform>(), pos, sizeDelta);
            var t = go.AddComponent<TextMeshProUGUI>();
            t.fontSize = size;
            t.fontStyle = style;
            t.color = Color.white;
            t.alignment = TextAlignmentOptions.Center;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.raycastTarget = false;
            return t;
        }

        private Button NewButton(string name, Vector2 pos, Vector2 size, Color color, string label, float fontSize, UnityEngine.Events.UnityAction onClick, Transform parent = null)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent != null ? parent : panelRoot.transform, false);
            Place(go.GetComponent<RectTransform>(), pos, size);
            var img = go.AddComponent<Image>();
            img.color = color;
            var button = go.AddComponent<Button>();
            button.targetGraphic = img;
            button.navigation = new Navigation { mode = Navigation.Mode.None };
            ColorBlock cb = button.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(1.15f, 1.15f, 1.15f);
            cb.pressedColor = new Color(0.7f, 0.7f, 0.7f);
            cb.disabledColor = new Color(0.45f, 0.45f, 0.5f, 0.8f);
            button.colors = cb;
            button.onClick.AddListener(onClick);
            var text = NewText("Label", fontSize, FontStyles.Bold, Vector2.zero, Vector2.zero);
            text.transform.SetParent(go.transform, false);
            Stretch(text.rectTransform);
            text.text = label;
            text.color = Color.white;
            text.textWrappingMode = TextWrappingModes.Normal;
            return button;
        }

        private static void Place(RectTransform r, Vector2 pos, Vector2 size)
        {
            r.anchorMin = r.anchorMax = r.pivot = new Vector2(0.5f, 0.5f);
            r.anchoredPosition = pos;
            r.sizeDelta = size;
        }

        private static void Stretch(RectTransform r)
        {
            r.anchorMin = Vector2.zero;
            r.anchorMax = Vector2.one;
            r.offsetMin = r.offsetMax = Vector2.zero;
        }

        private static void SetChip(Image bg, TMP_Text text, Color color, string label)
        {
            bg.color = color;
            text.text = label;
        }

        /// <summary>The one sentence that tells the user what to do next.</summary>
        private void NextStep(out string text, out Color color)
        {
            bool connected = link != null && link.IsConnected;
            bool calibrated = calibration != null && calibration.IsCalibrated;
            if (!connected) { text = "ROBOT OFFLINE\nCheck the robot address (right panel) and that robot_server.py is running."; color = Red; return; }
            if (controller != null && controller.EStopLocked) { text = "E-STOP IS ON\nMake the area safe, then press RESET on the red panel."; color = Red; return; }
            switch (CalibStep)
            {
                case AssistCalibStep.Moving: text = $"Robot is moving to point {calibIndex + 1} of 3.\nKeep your hands clear."; color = Orange; return;
                case AssistCalibStep.Touch:
                    if (sampling) { text = "Sampling... hold still"; color = Blue; return; }
                    if (HoldStillWarning) { text = "Hold still - try again (point " + (calibIndex + 1) + " of 3)"; color = Red; return; }
                    text = $"Point {calibIndex + 1} of 3: touch the nozzle tip, hold still, press A  (X = undo)"; color = Blue; return;
                case AssistCalibStep.Review: text = errorsMm != null && Mathf.Max(errorsMm[0], Mathf.Max(errorsMm[1], errorsMm[2])) > RobotCalibration.WarnErrorMm ? "Error is above 5 mm. Press REDO (or ACCEPT twice to keep it)." : "Errors are small. Press ACCEPT.  (X = undo last point)"; color = Orange; return;
            }

            if (confirmingPick) { text = $"{confirmKind} at the arm's position now?\nPress YES, GO to run, or NO."; color = Orange; return; }
            if (!calibrated) { text = "STEP 1: press  Calibrate with robot."; color = Orange; return; }
            if (FollowMode) { text = "READY (Follow)\nHold the RIGHT GRIP: the arm follows your hand. Release to stop."; color = Green; return; }
            text = pointValid ? (pointInside ? "READY (Point)\nGreen dot = inside the area. Pull the RIGHT TRIGGER to move there." : "That spot is OUTSIDE the safe area.\nAim somewhere inside the blue outline.") : "READY (Point)\nAim the right ray at the table inside the blue outline.";
            color = pointValid && !pointInside ? Red : Green;
        }

        private void Refresh()
        {
            if (panelRoot == null) return;
            bool connected = link != null && link.IsConnected;
            bool estop = controller != null && controller.EStopLocked;
            bool calibrated = calibration != null && calibration.IsCalibrated;
            bool idle = CalibStep == AssistCalibStep.Idle;
            bool review = CalibStep == AssistCalibStep.Review;
            bool busyCalib = !idle;

            SetChip(chipRobot, chipRobotText, estop ? Red : connected ? Green : Red, estop ? "E-STOP" : connected ? "Robot: connected" : "Robot: OFFLINE");
            SetChip(chipCalib, chipCalibText, calibrated ? Green : Orange, calibrated ? "Calibrated: yes" : "Calibrated: NO");
            SetChip(chipMode, chipModeText, Blue, FollowMode ? "Mode: FOLLOW" : "Mode: POINT");

            NextStep(out string next, out Color nextColor);
            bannerText.text = next;
            bannerBg.color = nextColor;
            statusLabel.text = Status + (serverClamped ? "  [clamped]" : "") + (serverFollowing ? "  [robot following]" : "");

            // step 1: Calibrate button, or Accept / Redo / Cancel
            step1Button.SetActive(!busyCalib);
            calibRow.SetActive(busyCalib);
            calibButton.interactable = connected && !estop && !confirmingPick;
            calibButton.GetComponentInChildren<TMP_Text>().text = calibrated ? "Calibrate again" : "Calibrate with robot";
            acceptButton.gameObject.SetActive(review);
            redoButton.gameObject.SetActive(review);
            acceptButton.GetComponentInChildren<TMP_Text>().text = Time.unscaledTime < acceptArmedUntil ? "Accept anyway?" : "Accept";

            // step 2: the selected mode is bright, the other dim
            modeRow.SetActive(true);
            pointButton.image.color = FollowMode ? Dim : Blue;
            followButton.image.color = FollowMode ? Blue : Dim;
            pointButton.interactable = followButton.interactable = calibrated && idle && !estop;

            // step 3
            bool ready = calibrated && idle && connected && !estop && HasPose;
            actionRow.SetActive(!confirmingPick);
            confirmRow.SetActive(confirmingPick);
            pickButton.interactable = ready;
            placeButton.interactable = ready;

            hintText.text = CalibStep == AssistCalibStep.Touch ? liveText : review && errorsMm_Text() != null ? errorsMm_Text() : (FollowMode ? "Follow: send x, y only; the arm keeps its height." : "Point: the ghost shows x, y and inside / outside the area.");
            Vector3 o = calibration != null ? calibration.TipOffsetMm : Vector3.zero;
            offsetLabel.text = string.Format(CultureInfo.InvariantCulture, "tip +{0:F0} mm", o.z);
        }

        private string errorsMm_Text()
        {
            if (errorsMm == null) return null;
            return string.Format(CultureInfo.InvariantCulture, "Fit error (mm): point 1 = {0:F1}, point 2 = {1:F1}, point 3 = {2:F1}.  Under 5 = good.", errorsMm[0], errorsMm[1], errorsMm[2]);
        }

        private void LateUpdate()
        {
            if (panelRoot != null && Time.frameCount % 10 == 0) Refresh();
        }
    }
}
