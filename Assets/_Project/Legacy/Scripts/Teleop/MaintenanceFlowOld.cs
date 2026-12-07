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
    public enum FlowStateOld
    {
        Connect,   // robot offline: address + Retry
        Choose,    // a saved calibration exists: use it or recalibrate
        Moving,    // robot goes to calibration point i (calib_goto -> calib_ready)
        Touch,     // waiting for A on the nozzle tip
        Result,    // 4 points captured: residuals, Accept / Redo
        Ready,     // calibrated: Start control
        Live       // AR control
    }

    /// <summary>
    /// The Maintenance scene as one clean flow (talks to robot_server.py through RobotLink):
    /// CONNECT -> CALIBRATE (4 points, robot-assisted) -> RESULT -> READY -> LIVE (ray on the table, grip = follow, hold A = pick, B = E-STOP).
    /// One screen at a time. E-STOP overrides everything. The older panels stay hidden (no entry point in the headset UI; ToggleAdvanced is kept for tests).
    /// All UI is World Space + TextMeshPro. Back-end logic (calib_goto, teleop, pick_here, estop...) is the existing server protocol.
    /// </summary>
    [DisallowMultipleComponent]
    public class MaintenanceFlowOld : MonoBehaviour
    {
        [Serializable] private class Pose { public float x, y, z, r; public bool moving; }
        [Serializable] private class CalibReady { public int index; public float x, y, z; }
        [Serializable] private class Reason { public string cmd; public string reason; public string requestId; public string message; public string status; public bool clamped; }

        public const int PointCount = 4;
        private const float SampleSeconds = 0.5f;
        private const float MaxMoveMm = 2f;
        private const float PinchSeconds = 1f;
        private const float PickHoldSeconds = 0.5f;
        private const float AcceptConfirmSeconds = 10f;
        private const float SendInterval = 0.1f; // 10 Hz teleop

        // ---- theme ----
        private static readonly Color PanelColor = new Color(0.05f, 0.06f, 0.09f, 0.82f);
        private static readonly Color Gold = new Color(1f, 0.78f, 0.2f);
        private static readonly Color GoldText = new Color(0.12f, 0.09f, 0.02f);
        private static readonly Color Secondary = new Color(0.22f, 0.24f, 0.30f, 0.95f);
        private static readonly Color Soft = new Color(0.78f, 0.80f, 0.86f);
        private static readonly Color ErrorRed = new Color(0.90f, 0.22f, 0.20f);
        private static readonly Color Good = new Color(0.30f, 0.80f, 0.45f);
        private static readonly Color Amber = new Color(0.98f, 0.66f, 0.15f);
        private const float Big = 36f;
        private const float Small = 26f;

        public static MaintenanceFlowOld Instance { get; private set; }

        // ---- parts ----
        private RobotLink link;
        private RobotCalibration calibration;
        private TeleopController controller;
        private NearFarInteractor rightInteractor, leftInteractor;

        // ---- state ----
        public FlowStateOld State { get; private set; } = FlowStateOld.Connect;
        public string Status { get; private set; } = string.Empty;

        /// <summary>True while the Editor-only fake robot answers instead of robot_server.py. Always false in device builds.</summary>
        public bool IsFakeRobot
        {
            get
            {
#if UNITY_EDITOR
                return link != null && link.IsFake;
#else
                return false;
#endif
            }
        }
        public bool AdvancedOn { get; private set; }
        public bool EStopActive => controller != null && controller.EStopLocked;
        public bool Sampling => sampling;
        public bool HoldStillWarning => Time.unscaledTime < holdStillUntil;
        public int CalibIndex => calibIndex;
        public float[] ResidualsMm => residuals;
        public float RmsMm { get; private set; }
        public int OutlierIndex { get; private set; } = -1;
        public bool Following => following;
        public Vector2 TargetMm => pointMm;
        public bool TargetInside => pointInside;
        public bool TargetValid => pointValid;
        public string LabelText => actionLabel != null ? actionLabel.text : string.Empty;
        public bool HasPose => Time.unscaledTime - lastPoseTime < 2f;
        public Vector3 PoseMm => poseMm;
        public IReadOnlyList<Vector2> AreaMm => areaMm;
        public int TeleopSent { get; private set; }

        /// <summary>Test hooks (XR Interaction Simulator / editor tests).</summary>
        public Func<Ray> RayOverride { get; set; }
        public Func<bool> GripOverride { get; set; }
        public Func<bool> ButtonAOverride { get; set; }

        private float lastPoseTime = -100f;
        private Vector3 poseMm;
        private bool poseMoving;
        private readonly List<Vector2> areaMm = new List<Vector2>();
        private float nextInfoRequest;
        private float hoverZMm = float.NaN, pickZMm = float.NaN;

        /// <summary>Hover height the arm keeps while following (from maint_info), NaN until the server told us.</summary>
        public float HoverZMm => hoverZMm;

        // calibration data
        private readonly Vector3[] robotPts = new Vector3[PointCount];
        private readonly Vector3[] worldPts = new Vector3[PointCount];
        private float[] residuals;
        private int calibIndex;
        private bool redoSingle;
        private bool fitFailed;
        private float calibSentAt;
        private float acceptArmedUntil;
        private bool lastEStop;

        // capture input
        private InputAction captureAction, undoAction, pinchAction;
        private bool capturePressed, undoPressed;
        private float pinchHeldSince = -1f;
        private bool pinchFired;
        private bool sampling;
        private float sampleStart, holdStillUntil;
        private readonly List<Vector3> samples = new List<Vector3>();
        private AudioClip clickClip;

        // live
        private bool following, needRelease;
        private int seq;
        private float nextSend;
        private bool pointValid, pointInside;
        private Vector2 pointMm;
        private Vector3 pointUnity;
        private float aHeld;
        private bool aFired;
        private string pendingId;
        private int requestCounter;
        private float labelClearAt;
        private bool labelIsError;

        // visuals
        private GameObject tipSphere, ghost, robotMarker, labelRoot;
        private TMP_Text tipLabel, actionLabel;
        private LineRenderer areaLine, rayLine;
        private LineRenderer axisX, axisY;
        private TMP_Text axisXLabel, axisYLabel, areaLabel, hintLabel;
        private Transform leftAnchor, rightAnchor;

        // ui
        private RectTransform mainRoot, bannerRoot, tipsRoot;
        private Button exitButton, recalButton;
        private RectTransform debugRoot;
        private TMP_Text debugText;
        private float nextDebug;
        private TMP_Text titleText, bodyText, statusText;
        private readonly Image[] dots = new Image[PointCount];
        private readonly TMP_Text[] residualTexts = new TMP_Text[PointCount];
        private readonly Button[] slots = new Button[3];
        private readonly TMP_Text[] slotTexts = new TMP_Text[3];
        private readonly Action[] slotActions = new Action[3];
        private float anchorYaw;
        private bool anchorInit;
        private float lastRefresh;

        // legacy
        private readonly List<GameObject> legacyPanels = new List<GameObject>();
        private readonly List<Behaviour> legacyBehaviours = new List<Behaviour>();
        private GameObject addressPanel;
        private float nextFindParts;

        // Connect screen: address field + FAKE ROBOT badge
        private RectTransform inputRoot;
        private TMP_InputField addressInput;
        private bool addressInputInit;
        private RectTransform badgeRoot;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Instance = null;

        // ------------------------------------------------------------------------------------------------------
        // Lifecycle
        // ------------------------------------------------------------------------------------------------------

        private void Awake() => Instance = this;

        private void OnEnable()
        {
            if (captureAction == null)
            {
                captureAction = new InputAction("FlowA", InputActionType.Button);
                captureAction.AddBinding("<XRController>{RightHand}/primaryButton");
                captureAction.AddBinding("<Keyboard>/n");
                captureAction.performed += _ => capturePressed = true;
                undoAction = new InputAction("FlowX", InputActionType.Button);
                undoAction.AddBinding("<XRController>{LeftHand}/primaryButton");
                undoAction.AddBinding("<Keyboard>/u");
                undoAction.performed += _ => undoPressed = true;
                pinchAction = new InputAction("FlowPinch", InputActionType.Button);
                pinchAction.AddBinding("<MetaAimHand>{RightHand}/indexPressed");
            }

            captureAction.Enable();
            undoAction.Enable();
            pinchAction.Enable();
        }

        private void OnDisable()
        {
            captureAction?.Disable();
            undoAction?.Disable();
            pinchAction?.Disable();
            SetRayBlocked(false);
        }

        private void OnDestroy()
        {
            Detach();
            SetRayBlocked(false);
            if (Instance == this) Instance = null;
            foreach (GameObject go in new[] { tipSphere, ghost, robotMarker, labelRoot, mainRoot != null ? mainRoot.gameObject : null,
                                              bannerRoot != null ? bannerRoot.gameObject : null, debugRoot != null ? debugRoot.gameObject : null,
                                              tipsRoot != null ? tipsRoot.gameObject : null, areaLine != null ? areaLine.gameObject : null,
                                              rayLine != null ? rayLine.gameObject : null,
                                              axisX != null ? axisX.gameObject : null, axisY != null ? axisY.gameObject : null,
                                              axisXLabel != null ? axisXLabel.gameObject : null, axisYLabel != null ? axisYLabel.gameObject : null,
                                              areaLabel != null ? areaLabel.gameObject : null, hintLabel != null ? hintLabel.gameObject : null })
            {
                if (go != null) Destroy(go);
            }
        }

        private static void Safe(Action step)
        {
            try { step(); }
            catch (Exception exception) { Debug.LogException(exception); }
        }

        private void Start()
        {
            Debug.Log("[Flow] " + BuildStamp.Text);
            // every step on its own: one failing step (e.g. a missing shader on the headset) must not leave the old panels on screen
            Safe(FindParts);
            Safe(CollectLegacy);
            Safe(() => SetLegacyVisible(false));
            Safe(BuildMain);
            Safe(BuildBanner);
            Safe(BuildCornerButtons);
            Safe(BuildDebugLine);
            Safe(BuildTips);
            Safe(BuildVisuals);
            if (link == null && RobotLink.Instance != null) Attach();
            State = FlowStateOld.Connect; // Update moves on as soon as the link is up
            Refresh();
        }

        private void Attach()
        {
            link = RobotLink.Instance;
            if (link == null) return;
            link.OnMessage += HandleMessage;
            link.OnConnectionChanged += HandleConnection;
        }

        private void Detach()
        {
            if (link == null) return;
            link.OnMessage -= HandleMessage;
            link.OnConnectionChanged -= HandleConnection;
            link = null;
        }

        private void FindParts()
        {
            if (calibration == null) calibration = RobotCalibration.Instance;
            if (controller == null) controller = TeleopController.Instance;
            if ((rightInteractor == null || leftInteractor == null) && Time.unscaledTime >= nextFindParts)
            {
                nextFindParts = Time.unscaledTime + 1f; // the scene search is slow: at most once a second
                foreach (NearFarInteractor nf in FindObjectsByType<NearFarInteractor>(FindObjectsInactive.Include))
                {
                    string parent = nf.transform.parent != null ? nf.transform.parent.name : string.Empty;
                    if (parent.StartsWith("Right")) { rightInteractor = nf; rightAnchor = nf.transform.parent; }
                    else if (parent.StartsWith("Left")) { leftInteractor = nf; leftAnchor = nf.transform.parent; }
                }
            }

            // the old hand-follow is off; the flow sends its own teleop from the ghost nozzle
            if (controller != null) controller.FollowEnabled = AdvancedOn;
        }

        // ------------------------------------------------------------------------------------------------------
        // Connection + messages
        // ------------------------------------------------------------------------------------------------------

        private void HandleConnection(bool up)
        {
            if (!up)
            {
                StopFollow(false);
                sampling = false;
                pendingId = null;
                State = FlowStateOld.Connect;
                Status = string.Empty;
                addressInputInit = false;
            }
            else
            {
                nextInfoRequest = 0f;
                if (State == FlowStateOld.Connect) EnterCalibrate();
            }

            Refresh();
        }

        private void HandleMessage(string type, string json)
        {
            try
            {
                switch (type)
                {
                    case "robot_pose":
                        Pose p = JsonUtility.FromJson<Pose>(json);
                        poseMm = new Vector3(p.x, p.y, p.z);
                        poseMoving = p.moving;
                        lastPoseTime = Time.unscaledTime;
                        return;
                    case "maint_info":
                        ParseArea(json);
                        break;
                    case "calib_ready":
                        OnCalibReady(JsonUtility.FromJson<CalibReady>(json));
                        break;
                    case "cmd_error":
                        Reason e = JsonUtility.FromJson<Reason>(json);
                        Debug.LogWarning("[Flow] robot refused " + e.cmd + ": " + e.reason);
                        if (e.cmd == "calib_goto" && (State == FlowStateOld.Moving || State == FlowStateOld.Touch))
                        {
                            Status = "Robot refused: " + e.reason;
                            State = FlowStateOld.Choose;
                            if (calibration == null || !calibration.IsCalibrated) State = FlowStateOld.Choose;
                        }
                        else if (e.cmd == "teleop" || e.cmd == "goto_xy")
                        {
                            StopFollow(false);
                            needRelease = true;
                            ShowLabel("Robot: " + e.reason, true, 6f);
                        }

                        break;
                    case "status":
                        Reason s = JsonUtility.FromJson<Reason>(json);
                        if (!string.IsNullOrEmpty(pendingId) && s.requestId == pendingId) OnPickStatus(s);
                        break;
                }
            }
            catch (ArgumentException)
            {
                Debug.LogWarning("[Flow] Bad " + type + " message: " + json);
            }

            Refresh();
        }

        private void OnPickStatus(Reason s)
        {
            switch (s.status)
            {
                case "picking": ShowLabel("Picking...", false, 60f); break;
                case "packing": ShowLabel("Placing...", false, 60f); break;
                case "done": ShowLabel("Done", false, 4f); pendingId = null; break;
                case "error": ShowLabel(string.IsNullOrEmpty(s.message) ? "Pick failed" : s.message, true, 8f); pendingId = null; break;
            }
        }

        private void ShowLabel(string text, bool error, float seconds)
        {
            if (actionLabel == null) return;
            actionLabel.text = text;
            actionLabel.color = error ? ErrorRed : Color.white;
            labelIsError = error;
            labelClearAt = Time.unscaledTime + seconds;
        }

        private bool Send(string json)
        {
            return link != null && link.IsConnected && link.SendRaw(json);
        }

        private static bool ReadNumber(string json, string key, out float value)
        {
            value = 0f;
            int i = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (i < 0) return false;
            i = json.IndexOf(':', i);
            if (i < 0) return false;
            int end = i + 1;
            while (end < json.Length && (char.IsWhiteSpace(json[end]) || json[end] == '-' || json[end] == '.' || char.IsDigit(json[end]) || json[end] == 'e' || json[end] == 'E')) end++;
            return float.TryParse(json.Substring(i + 1, end - i - 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private void ParseArea(string json)
        {
            if (ReadNumber(json, "hover_z", out float hz)) hoverZMm = hz;
            if (ReadNumber(json, "pick_z", out float pz)) pickZMm = pz;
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
            areaMm.Clear();
            foreach (string pair in json.Substring(open + 1, end - open - 1).Split(new[] { '[' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] n = pair.Replace("]", string.Empty).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                if (n.Length >= 2 && float.TryParse(n[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
                    && float.TryParse(n[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y))
                    areaMm.Add(new Vector2(x, y));
            }

            UpdateAreaLine();
        }

        // ------------------------------------------------------------------------------------------------------
        // Calibration (4 points, robot-assisted)
        // ------------------------------------------------------------------------------------------------------

        /// <summary>Calibrate screen: "Use saved / Recalibrate" when a calibration exists, otherwise start point 1.</summary>
        public void EnterCalibrate()
        {
            StopFollow(false);
            calibration = calibration != null ? calibration : RobotCalibration.Instance;
            // With the Editor fake robot always show the choice, so "Fake calibration (test)" is reachable without a saved calibration
            if ((calibration != null && calibration.IsCalibrated) || IsFakeRobot) { State = FlowStateOld.Choose; Status = string.Empty; }
            else BeginCalibration();
        }

        /// <summary>Starts the 4-point calibration (the robot goes to point 1 first).</summary>
        public void BeginCalibration()
        {
            FindParts();
            if (calibration == null || link == null || !link.IsConnected) { State = FlowStateOld.Connect; Refresh(); return; }
            StopFollow(false);
            redoSingle = false;
            fitFailed = false;
            residuals = null;
            sampling = false;
            acceptArmedUntil = 0f;
            holdStillUntil = 0f;
            calibIndex = 0;
            RequestPoint();
        }

        private void RequestPoint()
        {
            State = FlowStateOld.Moving;
            calibSentAt = Time.unscaledTime;
            Send("{\"type\":\"calib_goto\",\"index\":" + calibIndex + "}");
            Status = string.Empty;
            Refresh();
        }

        private void OnCalibReady(CalibReady r)
        {
            if (State != FlowStateOld.Moving || r.index != calibIndex) return;
            robotPts[calibIndex] = new Vector3(r.x, r.y, r.z);
            State = FlowStateOld.Touch;
        }

        public void UseSaved()
        {
            if (calibration == null || !calibration.IsCalibrated) { BeginCalibration(); return; }
            State = FlowStateOld.Live;
            needRelease = true;
            Refresh();
        }

        public void Recalibrate()
        {
            if (EStopActive || link == null || !link.IsConnected) return;
            if (AdvancedOn) ToggleAdvanced();
            BeginCalibration();
        }

        public void PressCapture()
        {
            if (State != FlowStateOld.Touch || sampling) return;
            sampling = true;
            sampleStart = Time.unscaledTime;
            samples.Clear();
            holdStillUntil = 0f;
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
                Status = string.Format(CultureInfo.InvariantCulture, "Hold still - try again (moved {0:F1} mm)", spread * 1000f);
                Refresh();
                return;
            }

            Feedback(mean);
            CaptureTip(mean);
        }

        /// <summary>Stores the current point (the 0.5 s average) and moves on. Also callable from tests.</summary>
        public void CaptureTip(Vector3? tipOverride = null)
        {
            if (State != FlowStateOld.Touch) return;
            worldPts[calibIndex] = tipOverride ?? calibration.TipPosition;
            Status = string.Empty;
            if (redoSingle) { ComputeResult(); return; }
            calibIndex++;
            if (calibIndex < PointCount) { RequestPoint(); return; }
            ComputeResult();
        }

        private void ComputeResult()
        {
            var tracking = new Vector3[PointCount];
            for (int i = 0; i < PointCount; i++) tracking[i] = calibration.WorldToTracking(worldPts[i]);
            redoSingle = false;
            acceptArmedUntil = 0f;
            if (RigidFit.TryFit(tracking, robotPts, out RobotFrame frame, out string error))
            {
                residuals = frame.ErrorsMm;
                RmsMm = RigidFit.Rms(residuals);
                OutlierIndex = RigidFit.TryFindOutlier(residuals, out int idx) ? idx : -1;
                fitFailed = false;
                Status = string.Empty;
            }
            else
            {
                residuals = null;
                RmsMm = 0f;
                OutlierIndex = -1;
                fitFailed = true;
                Status = error;
            }

            State = FlowStateOld.Result;
            Refresh();
        }

        public void RedoAll() => BeginCalibration();

        /// <summary>Re-touch only point <paramref name="index"/> (0-based).</summary>
        public void RedoPoint(int index)
        {
            if (index < 0 || index >= PointCount) return;
            redoSingle = true;
            calibIndex = index;
            sampling = false;
            RequestPoint();
        }

        /// <summary>Accept. Above 5 mm RMS the first press only arms a confirm (second press within 10 s accepts).</summary>
        public void Accept()
        {
            if (State != FlowStateOld.Result || fitFailed) return;
            if (RmsMm > RigidFit.GoodRmsMm && Time.unscaledTime > acceptArmedUntil)
            {
                acceptArmedUntil = Time.unscaledTime + AcceptConfirmSeconds;
                Refresh();
                return;
            }

            if (calibration.ApplyCalibration(worldPts, robotPts, true, out string error))
            {
                State = FlowStateOld.Ready;
                Status = string.Empty;
            }
            else Status = "Calibration failed: " + error;

            Refresh();
        }

        public void StartControl()
        {
            if (calibration == null || !calibration.IsCalibrated) return;
            State = FlowStateOld.Live;
            needRelease = true; // the grip must be released and pressed again
            Refresh();
        }

        public void UndoPoint()
        {
            if (State == FlowStateOld.Touch && redoSingle) { State = FlowStateOld.Result; Refresh(); return; }
            if (State != FlowStateOld.Touch && State != FlowStateOld.Result) return;
            int captured = State == FlowStateOld.Result ? PointCount : calibIndex;
            if (captured <= 0) return;
            calibIndex = captured - 1;
            redoSingle = false;
            sampling = false;
            RequestPoint();
        }

        public void AdjustTip(float deltaMm)
        {
            if (calibration == null) return;
            Vector3 o = calibration.TipOffsetMm;
            o.z += deltaMm;
            calibration.TipOffsetMm = o;
            Refresh();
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

        /// <summary>Where the nozzle should be, from the first two touched points (table assumed level). Needs 2+ points.</summary>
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

        private void SetRayBlocked(bool blocked)
        {
            if (rightInteractor != null && rightInteractor.enabled == blocked) rightInteractor.enabled = !blocked;
        }

        // ------------------------------------------------------------------------------------------------------
        // Live control
        // ------------------------------------------------------------------------------------------------------

        private bool GripHeld()
        {
            if (GripOverride != null) return GripOverride();
            return rightInteractor != null && rightInteractor.enabled && rightInteractor.selectInput.ReadIsPerformed();
        }

        private bool AHeld()
        {
            if (ButtonAOverride != null) return ButtonAOverride();
            return captureAction != null && captureAction.IsPressed();
        }

        private bool Ready => calibration != null && calibration.IsCalibrated && calibration.State == CalibrationState.Idle
                              && link != null && link.IsConnected && !EStopActive;

        private void UpdateLive()
        {
            pointValid = false;
            Ray ray = default;
            bool haveRay = false;
            if (RayOverride != null) { ray = RayOverride(); haveRay = true; }
            else if (rightInteractor != null && rightInteractor.curveOrigin != null)
            {
                ray = new Ray(rightInteractor.curveOrigin.position, rightInteractor.curveOrigin.forward);
                haveRay = true;
            }

            if (haveRay && Ready && controller != null && controller.TryHitTable(ray, out Vector3 hit))
            {
                pointValid = true;
                pointUnity = hit;
                Vector3 mm = calibration.UnityToRobot(hit);
                pointMm = new Vector2(mm.x, mm.y);
                pointInside = areaMm.Count < 3 || InsidePolygon(pointMm);
            }

            bool grip = GripHeld();
            if (!grip) needRelease = false;
            bool busyPick = !string.IsNullOrEmpty(pendingId);
            if (grip && Ready && pointValid && !needRelease && !busyPick && !AdvancedOn)
            {
                if (!following) { following = true; seq = 0; nextSend = 0f; }
                if (Time.unscaledTime >= nextSend)
                {
                    nextSend = Time.unscaledTime + SendInterval;
                    Send("{\"type\":\"teleop\",\"seq\":" + (++seq) + ",\"enable\":true,\"x\":"
                         + pointMm.x.ToString("F1", CultureInfo.InvariantCulture) + ",\"y\":" + pointMm.y.ToString("F1", CultureInfo.InvariantCulture) + "}");
                    TeleopSent++;
                }
            }
            else if (following) StopFollow(true);

            // hold A for 0.5 s = pick at the arm's current position
            if (AHeld() && !aFired)
            {
                aHeld += Time.unscaledDeltaTime;
                if (aHeld >= PickHoldSeconds) { aFired = true; RequestPick(); }
            }
            else if (!AHeld()) { aHeld = 0f; aFired = false; }
        }

        private void StopFollow(bool send)
        {
            if (!following) return;
            following = false;
            if (send) Send("{\"type\":\"teleop\",\"enable\":false}");
        }

        /// <summary>Pick at the arm's current position (then the server carries it to the drop pose).</summary>
        public void RequestPick()
        {
            if (State != FlowStateOld.Live || !Ready || !HasPose || !string.IsNullOrEmpty(pendingId)) return;
            StopFollow(true);
            needRelease = GripHeld();
            pendingId = "maint-" + (++requestCounter) + "-" + (int)(Time.unscaledTime * 1000f);
            Send("{\"type\":\"pick_here\",\"requestId\":\"" + pendingId + "\"}");
            ShowLabel("Picking...", false, 60f);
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

        // ------------------------------------------------------------------------------------------------------
        // E-STOP reset, exit
        // ------------------------------------------------------------------------------------------------------

        public void DoReset() { if (controller != null) controller.ResetEStop(); }

        public void Exit()
        {
            StopFollow(true);
            SetRayBlocked(false);
            ModeSwitcher.LoadModeSelect();
        }

        /// <summary>Retry with the address typed in the field on the offline panel.</summary>
        public void Retry()
        {
            if (link == null) return;
            string text = addressInput != null ? addressInput.text : link.Host + ":" + link.Port;
            if (!RobotAddress.TryParse(text, link.Port > 0 ? link.Port : 5005, out string host, out int port, out string error))
            {
                Status = error;
                Refresh();
                return;
            }

            link.SetAddress(host, port);
            Status = "Trying " + host + ":" + port + "...";
            addressInputInit = false;
            Refresh();
        }

        public void UseLoopback()
        {
            if (link == null) return;
            link.SetAddress("127.0.0.1", 5005);
            Status = "Trying 127.0.0.1:5005...";
            addressInputInit = false;
            Refresh();
        }

        /// <summary>
        /// Editor only: a predefined plausible calibration instead of touching points. The robot base is 0.4 m in front of the user
        /// (flat gaze direction) on a table 0.75 m above the floor; robot +Y points away from the user, +X to the right.
        /// Not saved. Meaningless for real work: the arm is not really there.
        /// </summary>
        public void FakeCalibrate()
        {
#if UNITY_EDITOR
            if (!IsFakeRobot) return; // never with a real or dry-run server: the frame would be fiction
            calibration = calibration != null ? calibration : RobotCalibration.Instance;
            Camera cam = Camera.main;
            if (calibration == null || cam == null) { Status = "Fake calibration needs a camera and a calibration component."; Refresh(); return; }
            Vector3 forward = Vector3.ProjectOnPlane(cam.transform.forward, Vector3.up);
            if (forward.sqrMagnitude < 1e-4f) forward = Vector3.forward;
            forward.Normalize();
            Vector3 right = Vector3.Cross(Vector3.up, forward);
            float tableZ = calibration.Config != null ? calibration.Config.tableZ : -19.6f;
            // floor = the XR Origin root (the tracking space may be a camera-offset child that sits at head height in the simulator)
            var xrOrigin = FindAnyObjectByType<Unity.XR.CoreUtils.XROrigin>();
            float floorY = xrOrigin != null ? xrOrigin.transform.position.y : 0f;
            Vector3 head = cam.transform.position;
            Vector3 origin = new Vector3(head.x, floorY + 0.75f - tableZ * 0.001f, head.z) + forward * 0.4f;
            Vector3[] robot = FakeRobot.CalibPoints;
            var world = new Vector3[robot.Length];
            for (int i = 0; i < robot.Length; i++) world[i] = origin + (right * robot[i].x + forward * robot[i].y + Vector3.up * robot[i].z) * 0.001f;
            if (!calibration.ApplyCalibration(world, robot, false, out string error))
            {
                Status = "Fake calibration failed: " + error;
                Refresh();
                return;
            }

            calibration.TipOverride = null;
            fitFailed = false;
            RmsMm = 0f;
            State = FlowStateOld.Ready;
            Status = string.Empty;
            Refresh();
#endif
        }

        /// <summary>Editor only: switch the link to the simulated robot so the whole flow can be tested.</summary>
        public void ContinueOffline()
        {
#if UNITY_EDITOR
            if (link == null) return;
            link.SetFakeRobot(true);
            Status = string.Empty;
            Refresh();
#endif
        }

        public void ToggleAdvanced()
        {
            AdvancedOn = !AdvancedOn;
            if (AdvancedOn) StopFollow(true);
            if (controller != null) controller.FollowEnabled = AdvancedOn;
            SetLegacyVisible(AdvancedOn);
            Refresh();
        }

        private void OnEStopChanged(bool on)
        {
            StopFollow(false);
            sampling = false;
            pendingId = null;
            if (on)
            {
                if (State == FlowStateOld.Moving || State == FlowStateOld.Touch) { State = FlowStateOld.Choose; }
            }
            else
            {
                needRelease = true; // release the grip and press it again before the arm follows
                if (link != null && link.IsConnected && (State == FlowStateOld.Choose || State == FlowStateOld.Moving || State == FlowStateOld.Touch)) EnterCalibrate();
            }

            Refresh();
        }

        // ------------------------------------------------------------------------------------------------------
        // Update
        // ------------------------------------------------------------------------------------------------------

        private void Update()
        {
            if (link == null && RobotLink.Instance != null) Attach();
            FindParts();
            bool connected = link != null && link.IsConnected;
            if (!connected && State != FlowStateOld.Connect) HandleConnection(false);
            else if (connected && State == FlowStateOld.Connect) HandleConnection(true);

            if (connected && areaMm.Count == 0 && Time.unscaledTime >= nextInfoRequest)
            {
                nextInfoRequest = Time.unscaledTime + 3f;
                link.SendRaw("{\"type\":\"maint_info\"}");
            }

            bool estop = EStopActive;
            if (estop != lastEStop) { lastEStop = estop; OnEStopChanged(estop); }

            if (State == FlowStateOld.Moving && Time.unscaledTime - calibSentAt > 90f)
            {
                State = FlowStateOld.Choose;
                Status = "Robot did not reach the point.";
            }

            bool touching = State == FlowStateOld.Moving || State == FlowStateOld.Touch;
            SetRayBlocked(touching && !estop);
            UpdateCaptureInput(touching);

            if (State == FlowStateOld.Live && !AdvancedOn) UpdateLive();
            else
            {
                pointValid = false;
                StopFollow(true);
                aHeld = 0f;
            }

            if (actionLabel != null && labelClearAt > 0f && Time.unscaledTime > labelClearAt) { actionLabel.text = string.Empty; labelClearAt = 0f; }

            UpdateAnchors();
            UpdateVisuals();
            if (Time.unscaledTime - lastRefresh > 0.1f) Refresh();
        }

        private void UpdateCaptureInput(bool touching)
        {
            bool capture = capturePressed; capturePressed = false;
            bool undo = undoPressed; undoPressed = false;
            if (!touching && State != FlowStateOld.Result)
            {
                sampling = false;
                pinchHeldSince = -1f;
                return;
            }

            if (EStopActive) return;
            if (undo) UndoPoint();
            if (State != FlowStateOld.Touch) { sampling = false; return; }
            if (sampling) { UpdateSampling(); return; }
            bool press = capture;
            if (pinchAction != null && pinchAction.IsPressed())
            {
                if (pinchHeldSince < 0f) pinchHeldSince = Time.unscaledTime;
                else if (!pinchFired && Time.unscaledTime - pinchHeldSince >= PinchSeconds) { pinchFired = true; press = true; }
            }
            else { pinchHeldSince = -1f; pinchFired = false; }

            if (press) PressCapture();
        }

        // ------------------------------------------------------------------------------------------------------
        // 3D visuals
        // ------------------------------------------------------------------------------------------------------

        private static Material Unlit(Color c) => FlowShaders.UnlitMaterial(c);

        private void BuildVisuals()
        {
            ghost = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            ghost.name = "Flow_GhostNozzle";
            ghost.transform.localScale = Vector3.one * 0.014f;
            Destroy(ghost.GetComponent<Collider>());
            var gr = ghost.GetComponent<MeshRenderer>();
            gr.sharedMaterial = Unlit(Good);
            gr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            ghost.SetActive(false);

            robotMarker = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            robotMarker.name = "Flow_RobotMarker";
            robotMarker.transform.localScale = Vector3.one * 0.016f;
            Destroy(robotMarker.GetComponent<Collider>());
            var rr = robotMarker.GetComponent<MeshRenderer>();
            rr.sharedMaterial = Unlit(Gold);
            rr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            robotMarker.SetActive(false);

            var lineGo = new GameObject("Flow_AreaOutline");
            areaLine = lineGo.AddComponent<LineRenderer>();
            areaLine.loop = true;
            areaLine.useWorldSpace = true;
            areaLine.widthMultiplier = 0.003f;
            areaLine.sharedMaterial = Unlit(new Color(1f, 0.78f, 0.2f, 1f));
            areaLine.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            areaLine.positionCount = 0;

            var rayGo = new GameObject("Flow_RayLine");
            rayLine = rayGo.AddComponent<LineRenderer>();
            rayLine.useWorldSpace = true;
            rayLine.widthMultiplier = 0.002f;
            rayLine.positionCount = 2;
            rayLine.sharedMaterial = Unlit(new Color(1f, 1f, 1f, 1f));
            rayLine.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            rayLine.enabled = false;

            labelRoot = new GameObject("Flow_ActionLabel");
            actionLabel = labelRoot.AddComponent<TextMeshPro>();
            actionLabel.fontSize = 0.22f;
            actionLabel.fontStyle = FontStyles.Bold;
            actionLabel.alignment = TextAlignmentOptions.Center;
            actionLabel.rectTransform.sizeDelta = new Vector2(0.4f, 0.06f);
            actionLabel.text = string.Empty;

            axisX = NewArrow("Flow_AxisX", new Color(1f, 0.2f, 0.2f, 1f));
            axisY = NewArrow("Flow_AxisY", new Color(0.2f, 0.9f, 0.3f, 1f));
            axisXLabel = NewWorldLabel("Flow_AxisXLabel", 0.14f, new Vector2(0.2f, 0.04f), new Color(1f, 0.35f, 0.35f, 1f), "Robot X");
            axisYLabel = NewWorldLabel("Flow_AxisYLabel", 0.14f, new Vector2(0.2f, 0.04f), new Color(0.4f, 1f, 0.5f, 1f), "Robot Y");
            areaLabel = NewWorldLabel("Flow_AreaLabel", 0.13f, new Vector2(0.3f, 0.04f), new Color(1f, 0.82f, 0.3f, 1f), string.Empty);
            hintLabel = NewWorldLabel("Flow_ZHint", 0.1f, new Vector2(0.3f, 0.06f), Color.white, string.Empty);

            if (calibration != null) calibration.OnCalibrationChanged += UpdateAreaLine;
        }

        private LineRenderer NewArrow(string name, Color color)
        {
            var go = new GameObject(name);
            var line = go.AddComponent<LineRenderer>();
            line.useWorldSpace = true;
            line.widthMultiplier = 0.004f;
            line.numCapVertices = 2;
            line.positionCount = 5; // base, tip, wing, tip, wing
            line.sharedMaterial = Unlit(color);
            line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            line.enabled = false;
            return line;
        }

        private static TMP_Text NewWorldLabel(string name, float size, Vector2 box, Color color, string text)
        {
            var go = new GameObject(name);
            var t = go.AddComponent<TextMeshPro>();
            t.fontSize = size;
            t.fontStyle = FontStyles.Bold;
            t.alignment = TextAlignmentOptions.Center;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.rectTransform.sizeDelta = box;
            t.color = color;
            t.text = text;
            go.SetActive(false);
            return t;
        }

        private static void Billboard(TMP_Text label, Vector3 position, Camera cam)
        {
            label.transform.position = position;
            if (cam != null) label.transform.rotation = Quaternion.LookRotation(position - cam.transform.position);
        }

        // Robot base axes on the table (X red, Y green, 10 cm) + the size of the gold area in mm.
        private void UpdateGuides(bool on, Camera cam)
        {
            bool calibrated = on && calibration != null && calibration.IsCalibrated;
            if (axisX != null) axisX.enabled = calibrated;
            if (axisY != null) axisY.enabled = calibrated;
            axisXLabel.gameObject.SetActive(calibrated);
            axisYLabel.gameObject.SetActive(calibrated);
            bool area = calibrated && areaMm.Count >= 3;
            areaLabel.gameObject.SetActive(area);
            if (!calibrated) return;

            float z = calibration.Config != null ? calibration.Config.tableZ : 0f;
            const float length = 100f, head = 15f, side = 7f;
            Vector3 origin = calibration.RobotToUnity(new Vector3(0f, 0f, z));
            axisX.SetPosition(0, origin);
            axisX.SetPosition(1, calibration.RobotToUnity(new Vector3(length, 0f, z)));
            axisX.SetPosition(2, calibration.RobotToUnity(new Vector3(length - head, side, z)));
            axisX.SetPosition(3, calibration.RobotToUnity(new Vector3(length, 0f, z)));
            axisX.SetPosition(4, calibration.RobotToUnity(new Vector3(length - head, -side, z)));
            axisY.SetPosition(0, origin);
            axisY.SetPosition(1, calibration.RobotToUnity(new Vector3(0f, length, z)));
            axisY.SetPosition(2, calibration.RobotToUnity(new Vector3(side, length - head, z)));
            axisY.SetPosition(3, calibration.RobotToUnity(new Vector3(0f, length, z)));
            axisY.SetPosition(4, calibration.RobotToUnity(new Vector3(-side, length - head, z)));
            Billboard(axisXLabel, calibration.RobotToUnity(new Vector3(length + 25f, 0f, z)) + Vector3.up * 0.015f, cam);
            Billboard(axisYLabel, calibration.RobotToUnity(new Vector3(0f, length + 25f, z)) + Vector3.up * 0.015f, cam);

            if (area)
            {
                Vector2 lo = areaMm[0], hi = areaMm[0];
                foreach (Vector2 p in areaMm) { lo = Vector2.Min(lo, p); hi = Vector2.Max(hi, p); }
                areaLabel.text = string.Format(CultureInfo.InvariantCulture, "Area {0:F0} x {1:F0} mm", hi.x - lo.x, hi.y - lo.y);
                Billboard(areaLabel, calibration.RobotToUnity(new Vector3((lo.x + hi.x) * 0.5f, lo.y + 24f, z)) + Vector3.up * 0.012f, cam);
            }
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

        private void UpdateVisuals()
        {
            Camera cam = Camera.main;
            bool live = State == FlowStateOld.Live && !AdvancedOn && !EStopActive;
            if (areaLine != null)
            {
                bool want = live && areaMm.Count >= 3 && calibration != null && calibration.IsCalibrated;
                if (want && areaLine.positionCount != areaMm.Count) UpdateAreaLine();
                areaLine.enabled = want;
            }

            // robot marker
            bool markerOn = live && HasPose && calibration != null && calibration.IsCalibrated;
            robotMarker.SetActive(markerOn);
            if (markerOn) robotMarker.transform.position = calibration.RobotToUnity(poseMm);

            // ghost nozzle + ray line
            ghost.SetActive(live && pointValid);
            Transform origin = rightInteractor != null ? rightInteractor.curveOrigin : null;
            bool lineOn = live && pointValid && (origin != null || RayOverride != null);
            rayLine.enabled = lineOn;
            if (live && pointValid)
            {
                ghost.transform.position = pointUnity;
                ghost.GetComponent<MeshRenderer>().sharedMaterial.color = pointInside ? Good : ErrorRed;
                if (lineOn)
                {
                    Vector3 from = RayOverride != null ? RayOverride().origin : origin.position;
                    rayLine.SetPosition(0, from);
                    rayLine.SetPosition(1, pointUnity);
                    Color c = pointInside ? new Color(1f, 1f, 1f, 0.9f) : ErrorRed;
                    rayLine.sharedMaterial.color = c;
                }
            }

            UpdateGuides(live, cam);

            // Z hint under the ghost: makes it clear the height is not controlled by the hand
            bool hintOn = live && pointValid && string.IsNullOrEmpty(actionLabel.text) && !float.IsNaN(hoverZMm);
            hintLabel.gameObject.SetActive(hintOn);
            if (hintOn)
            {
                hintLabel.text = string.Format(CultureInfo.InvariantCulture, "Z locked at {0:0.#} mm\npress A to pick", hoverZMm);
                Billboard(hintLabel, pointUnity + Vector3.up * 0.04f, cam);
            }

            // label above the ghost (or above the robot marker when there is no ghost)
            bool labelOn = live && actionLabel != null && !string.IsNullOrEmpty(actionLabel.text) && (pointValid || markerOn);
            labelRoot.SetActive(labelOn);
            if (labelOn && cam != null)
            {
                Vector3 basePos = pointValid ? pointUnity : robotMarker.transform.position;
                labelRoot.transform.position = basePos + Vector3.up * 0.045f;
                labelRoot.transform.rotation = Quaternion.LookRotation(labelRoot.transform.position - cam.transform.position);
            }

            // calibration tip sphere
            bool tipOn = (State == FlowStateOld.Moving || State == FlowStateOld.Touch) && calibration != null;
            if (tipOn && tipSphere == null)
            {
                tipSphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                tipSphere.name = "Flow_TipSphere";
                tipSphere.transform.localScale = Vector3.one * 0.005f; // 5 mm
                Destroy(tipSphere.GetComponent<Collider>());
                var mr = tipSphere.GetComponent<MeshRenderer>();
                mr.sharedMaterial = Unlit(Color.white);
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                var tl = new GameObject("Flow_TipLabel");
                tipLabel = tl.AddComponent<TextMeshPro>();
                tipLabel.fontSize = 0.16f;
                tipLabel.alignment = TextAlignmentOptions.Center;
                tipLabel.rectTransform.sizeDelta = new Vector2(0.5f, 0.1f);
                tl.transform.SetParent(tipSphere.transform, false);
                tl.transform.localScale = Vector3.one / 0.005f;
            }

            if (!tipOn && tipSphere != null) { Destroy(tipSphere); tipSphere = null; tipLabel = null; }
            if (tipOn && tipSphere != null)
            {
                Vector3 tip = calibration.TipPosition;
                tipSphere.transform.position = tip;
                if (tipLabel != null)
                {
                    tipLabel.text = "P" + (calibIndex + 1) + "/" + PointCount;
                    Transform t = tipLabel.transform;
                    t.position = tip + Vector3.up * 0.025f;
                    if (cam != null) t.rotation = Quaternion.LookRotation(t.position - cam.transform.position);
                }
            }
        }

        // ------------------------------------------------------------------------------------------------------
        // Anchors (panel follows the gaze lazily, tooltips on the right hand)
        // ------------------------------------------------------------------------------------------------------

        private void UpdateAnchors()
        {
            Camera cam = Camera.main;
            if (cam == null) return;
            Transform ct = cam.transform;
            float camYaw = ct.eulerAngles.y;
            if (!anchorInit) { anchorYaw = camYaw; anchorInit = true; }
            if (Mathf.Abs(Mathf.DeltaAngle(anchorYaw, camYaw)) > 18f) anchorYaw = Mathf.MoveTowardsAngle(anchorYaw, camYaw, 70f * Time.unscaledDeltaTime);
            else anchorYaw = Mathf.MoveTowardsAngle(anchorYaw, camYaw, 6f * Time.unscaledDeltaTime);
            Vector3 flat = Quaternion.Euler(0f, anchorYaw, 0f) * Vector3.forward;
            Vector3 pos = ct.position + flat * 0.7f + Vector3.down * 0.02f;
            Quaternion rot = Quaternion.LookRotation(flat, Vector3.up);

            bool estop = EStopActive;
            bool mainOn = !estop && !AdvancedOn && State != FlowStateOld.Live;
            if (mainRoot != null)
            {
                mainRoot.gameObject.SetActive(mainOn);
                mainRoot.SetPositionAndRotation(pos, rot);
            }

            if (bannerRoot != null)
            {
                bannerRoot.gameObject.SetActive(estop);
                bannerRoot.SetPositionAndRotation(pos, rot);
            }

            // the old address panel stays under Advanced only: the Connect screen has its own address field
            if (addressPanel != null && addressPanel.activeSelf != AdvancedOn) addressPanel.SetActive(AdvancedOn);

            if (badgeRoot != null)
            {
                bool fake = IsFakeRobot;
                badgeRoot.gameObject.SetActive(fake);
                if (fake)
                {
                    Vector3 bp = pos + Vector3.up * 0.15f;
                    badgeRoot.SetPositionAndRotation(bp, rot);
                }
            }

            if (debugRoot != null)
            {
                debugRoot.SetPositionAndRotation(pos + Vector3.down * 0.19f, rot);
                if (Time.unscaledTime >= nextDebug && debugText != null)
                {
                    nextDebug = Time.unscaledTime + 0.5f;
                    debugText.text = PassthroughMode.StatusLine() + " | " + BuildStamp.Text;
                }
            }

            if (tipsRoot != null)
            {
                bool on = State == FlowStateOld.Live && !AdvancedOn && !estop && rightAnchor != null;
                tipsRoot.gameObject.SetActive(on);
                if (on)
                {
                    Vector3 p = rightAnchor.position + Vector3.up * 0.06f;
                    tipsRoot.SetPositionAndRotation(p, Quaternion.LookRotation(p - ct.position, Vector3.up));
                }
            }
        }

        // ------------------------------------------------------------------------------------------------------
        // Legacy panels (kept, hidden; shown under Advanced)
        // ------------------------------------------------------------------------------------------------------

        private void CollectLegacy()
        {
            AddLegacyPanel(FindAnyObjectByType<TeleopHud>(FindObjectsInactive.Include));
            AddLegacyPanel(FindAnyObjectByType<CalibrationPanel>(FindObjectsInactive.Include));
            AddLegacyPanel(FindAnyObjectByType<TeleopActionsPanel>(FindObjectsInactive.Include));
            AddLegacyPanel(FindAnyObjectByType<EStopPanel>(FindObjectsInactive.Include));
            RobotAddressPanel address = FindAnyObjectByType<RobotAddressPanel>(FindObjectsInactive.Include);
            if (address != null) addressPanel = RootOf(address);
            AddLegacyBehaviour(FindAnyObjectByType<ControlVolume>(FindObjectsInactive.Include));
            AddLegacyBehaviour(FindAnyObjectByType<TeleopVisuals>(FindObjectsInactive.Include));
            AddLegacyBehaviour(FindAnyObjectByType<RobotFrameOverlay>(FindObjectsInactive.Include));
        }

        private GameObject RootOf(Component c)
        {
            Canvas canvas = c.GetComponentInParent<Canvas>(true);
            GameObject go = canvas != null ? canvas.gameObject : c.gameObject;
            return go.GetComponent<TeleopController>() != null || go.GetComponent<RobotCalibration>() != null || go == gameObject ? null : go;
        }

        private void AddLegacyPanel(Component c)
        {
            if (c == null) return;
            GameObject go = RootOf(c);
            if (go != null && !legacyPanels.Contains(go)) legacyPanels.Add(go);
        }

        private void AddLegacyBehaviour(Behaviour b)
        {
            if (b != null && !legacyBehaviours.Contains(b)) legacyBehaviours.Add(b);
        }

        // A disabled legacy component keeps whatever lines it drew before (control volume box, robot-frame box, axes): hide their renderers too.
        private readonly Dictionary<Renderer, bool> legacyRenderers = new Dictionary<Renderer, bool>();

        private void SetLegacyVisible(bool on)
        {
            foreach (GameObject go in legacyPanels) if (go != null) go.SetActive(on);
            if (!on)
            {
                foreach (Behaviour b in legacyBehaviours)
                {
                    if (b == null) continue;
                    foreach (Renderer r in b.GetComponentsInChildren<Renderer>(true))
                    {
                        if (r == null) continue;
                        if (!legacyRenderers.ContainsKey(r)) legacyRenderers[r] = r.enabled;
                        r.enabled = false;
                    }
                }
            }

            foreach (Behaviour b in legacyBehaviours) if (b != null) b.enabled = on;
            if (on)
            {
                foreach (var kv in legacyRenderers) if (kv.Key != null) kv.Key.enabled = kv.Value;
                legacyRenderers.Clear();
                foreach (Behaviour b in legacyBehaviours)
                {
                    if (b is RobotFrameOverlay overlay) overlay.Redraw();
                    else if (b is ControlVolume volume) volume.Redraw();
                }
            }

            if (addressPanel != null) addressPanel.SetActive(on);
        }

        // ------------------------------------------------------------------------------------------------------
        // UI building
        // ------------------------------------------------------------------------------------------------------

        private static Sprite roundedSprite, circleSprite;

        private static Sprite MakeSprite(int size, float radius, bool sliced)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float cx = Mathf.Clamp(x + 0.5f, radius, size - radius), cy = Mathf.Clamp(y + 0.5f, radius, size - radius);
                    float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), new Vector2(cx, cy));
                    px[y * size + x] = new Color32(255, 255, 255, (byte)(Mathf.Clamp01(radius - d + 0.5f) * 255f));
                }
            }

            tex.SetPixels32(px);
            tex.Apply();
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect,
                sliced ? new Vector4(radius, radius, radius, radius) : Vector4.zero);
        }

        private static Sprite Rounded() => roundedSprite != null ? roundedSprite : roundedSprite = MakeSprite(64, 22f, true);

        private static Sprite Circle() => circleSprite != null ? circleSprite : circleSprite = MakeSprite(64, 32f, false);

        private RectTransform NewCanvas(string name, Vector2 size, float scale)
        {
            var go = new GameObject(name, typeof(RectTransform));
            var rect = go.GetComponent<RectTransform>();
            rect.sizeDelta = size;
            rect.localScale = Vector3.one * scale;
            go.AddComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            go.AddComponent<TrackedDeviceGraphicRaycaster>();
            go.layer = LayerMask.NameToLayer("UI");
            Image bg = NewImage("Background", rect, PanelColor, true);
            bg.raycastTarget = false;
            Stretch(bg.rectTransform);
            return rect;
        }

        private static Image NewImage(string name, Transform parent, Color color, bool rounded)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            go.layer = parent.gameObject.layer;
            var img = go.AddComponent<Image>();
            img.color = color;
            if (rounded) { img.sprite = Rounded(); img.type = Image.Type.Sliced; }
            return img;
        }

        private static TMP_Text NewText(string name, Transform parent, float size, FontStyles style, Vector2 pos, Vector2 box, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            go.layer = parent.gameObject.layer;
            Place((RectTransform)go.transform, pos, box);
            var t = go.AddComponent<TextMeshProUGUI>();
            t.fontSize = size;
            t.fontStyle = style;
            t.color = color;
            t.alignment = TextAlignmentOptions.Center;
            t.textWrappingMode = TextWrappingModes.Normal;
            t.raycastTarget = false;
            return t;
        }

        private static Button NewButton(string name, Transform parent, Vector2 pos, Vector2 size, Color fill, Color textColor, string label, float fontSize, out TMP_Text text)
        {
            Image img = NewImage(name, parent, fill, true);
            Place(img.rectTransform, pos, size);
            var button = img.gameObject.AddComponent<Button>();
            button.targetGraphic = img;
            button.navigation = new Navigation { mode = Navigation.Mode.None };
            ColorBlock cb = button.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(1.15f, 1.15f, 1.15f);
            cb.pressedColor = new Color(0.7f, 0.7f, 0.7f);
            cb.disabledColor = new Color(0.5f, 0.5f, 0.5f, 0.6f);
            button.colors = cb;
            text = NewText("Label", img.transform, fontSize, FontStyles.Bold, Vector2.zero, Vector2.zero, textColor);
            Stretch(text.rectTransform);
            text.text = label;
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

        // Main panel: 700 x 440 px at 0.0005 = 35 x 22 cm.
        private void BuildMain()
        {
            mainRoot = NewCanvas("Flow_MainPanel", new Vector2(700f, 470f), 0.0005f);
            NewText("BuildStamp", mainRoot, 16f, FontStyles.Normal, new Vector2(0f, -222f), new Vector2(660f, 24f), new Color(1f, 1f, 1f, 0.45f)).text = BuildStamp.Text;
            titleText = NewText("Title", mainRoot, Big, FontStyles.Bold, new Vector2(0f, 180f), new Vector2(640f, 56f), Gold);
            for (int i = 0; i < PointCount; i++)
            {
                dots[i] = NewImage("Dot" + i, mainRoot, Color.grey, false);
                dots[i].sprite = Circle();
                dots[i].raycastTarget = false;
                Place(dots[i].rectTransform, new Vector2(-105f + 70f * i, 128f), new Vector2(34f, 34f));
            }

            bodyText = NewText("Body", mainRoot, Big, FontStyles.Normal, new Vector2(0f, 40f), new Vector2(640f, 150f), Color.white);
            for (int i = 0; i < PointCount; i++)
                residualTexts[i] = NewText("Residual" + i, mainRoot, Small, FontStyles.Bold, new Vector2(-255f + 170f * i, -50f), new Vector2(165f, 40f), Soft);
            foreach (TMP_Text r in residualTexts) r.textWrappingMode = TextWrappingModes.NoWrap;
            statusText = NewText("Status", mainRoot, Small, FontStyles.Normal, new Vector2(0f, -100f), new Vector2(660f, 60f), Soft);
            for (int i = 0; i < slots.Length; i++)
            {
                int index = i;
                slots[i] = NewButton("Button" + i, mainRoot, new Vector2(0f, -170f), new Vector2(200f, 76f), Secondary, Color.white, string.Empty, Big, out slotTexts[i]);
                slots[i].onClick.AddListener(() => slotActions[index]?.Invoke());
            }

            BuildAddressField();
            BuildBadge();
        }

        // Editable host:port field on the Connect screen (no separate panel).
        private void BuildAddressField()
        {
            Image bg = NewImage("AddressField", mainRoot, new Color(0.08f, 0.08f, 0.1f, 1f), true);
            Place(bg.rectTransform, new Vector2(0f, -15f), new Vector2(460f, 56f));
            inputRoot = bg.rectTransform;

            var area = new GameObject("TextArea", typeof(RectTransform), typeof(RectMask2D));
            area.transform.SetParent(bg.transform, false);
            area.layer = bg.gameObject.layer;
            var areaRect = (RectTransform)area.transform;
            Stretch(areaRect);
            areaRect.offsetMin = new Vector2(14f, 4f);
            areaRect.offsetMax = new Vector2(-14f, -4f);

            TMP_Text text = NewText("Text", area.transform, Big, FontStyles.Normal, Vector2.zero, Vector2.zero, Color.white);
            Stretch(text.rectTransform);
            text.alignment = TextAlignmentOptions.Left;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            TMP_Text hint = NewText("Placeholder", area.transform, Big, FontStyles.Italic, Vector2.zero, Vector2.zero, new Color(1f, 1f, 1f, 0.35f));
            Stretch(hint.rectTransform);
            hint.alignment = TextAlignmentOptions.Left;
            hint.textWrappingMode = TextWrappingModes.NoWrap;
            hint.text = "192.168.1.20:5005";

            addressInput = bg.gameObject.AddComponent<TMP_InputField>();
            bg.raycastTarget = true;
            addressInput.targetGraphic = bg;
            addressInput.textViewport = areaRect;
            addressInput.textComponent = text;
            addressInput.placeholder = hint;
            addressInput.lineType = TMP_InputField.LineType.SingleLine;
            addressInput.characterLimit = 21;
            addressInput.contentType = TMP_InputField.ContentType.Standard;
            addressInput.onSubmit.AddListener(_ => Retry());
            inputRoot.gameObject.SetActive(false);
        }

        // Clear "FAKE ROBOT" marker: a small amber badge above the panel on every screen while the simulated robot is on.
        private void BuildBadge()
        {
            badgeRoot = NewCanvas("Flow_FakeBadge", new Vector2(420f, 90f), 0.0005f);
            badgeRoot.GetComponentInChildren<Image>().color = new Color(1f, 0.6f, 0.05f, 0.95f);
            NewText("Text", badgeRoot, 44f, FontStyles.Bold, Vector2.zero, new Vector2(400f, 80f), Color.black).text = "FAKE ROBOT";
            var raycaster = badgeRoot.GetComponent<TrackedDeviceGraphicRaycaster>();
            if (raycaster != null) Destroy(raycaster);
            badgeRoot.gameObject.SetActive(false);
        }

        private void BuildBanner()
        {
            bannerRoot = NewCanvas("Flow_EStopBanner", new Vector2(700f, 260f), 0.0005f);
            bannerRoot.GetComponentInChildren<Image>().color = new Color(0.75f, 0.1f, 0.1f, 0.92f);
            NewText("Text", bannerRoot, 54f, FontStyles.Bold, new Vector2(0f, 60f), new Vector2(640f, 90f), Color.white).text = "E-STOP";
            NewButton("Reset", bannerRoot, new Vector2(0f, -55f), new Vector2(360f, 90f), Color.white, new Color(0.6f, 0.05f, 0.05f), "Reset", Big, out _).onClick.AddListener(DoReset);
            bannerRoot.gameObject.SetActive(false);
        }

        // One small line under the panel on every screen (also in device builds): AR session, camera subsystem, background alpha, build time.
        private void BuildDebugLine()
        {
            debugRoot = NewCanvas("Flow_DebugLine", new Vector2(1000f, 40f), 0.0004f);
            debugRoot.GetComponentInChildren<Image>().color = new Color(0f, 0f, 0f, 0.55f);
            debugText = NewText("Text", debugRoot, 22f, FontStyles.Normal, Vector2.zero, new Vector2(990f, 36f), new Color(1f, 1f, 1f, 0.85f));
            debugText.textWrappingMode = TextWrappingModes.NoWrap;
            var raycaster = debugRoot.GetComponent<TrackedDeviceGraphicRaycaster>();
            if (raycaster != null) Destroy(raycaster);
        }

        // Small corner buttons on the main panel (Calibrate + Ready screens only): Exit (left), Recalibrate (right).
        private void BuildCornerButtons()
        {
            exitButton = NewButton("Exit", mainRoot, new Vector2(-265f, 205f), new Vector2(150f, 48f), Secondary, Color.white, "Exit", Small, out _);
            exitButton.onClick.AddListener(Exit);
            recalButton = NewButton("Recalibrate", mainRoot, new Vector2(235f, 205f), new Vector2(210f, 48f), Secondary, Color.white, "Recalibrate", Small, out _);
            recalButton.onClick.AddListener(Recalibrate);
        }

        private void BuildTips()
        {
            // small: 240 x 120 px at 0.00025 = 6 x 3 cm, floating just above the right controller
            tipsRoot = NewCanvas("Flow_Tooltips", new Vector2(240f, 120f), 0.00025f);
            NewText("Lines", tipsRoot, 26f, FontStyles.Bold, Vector2.zero, new Vector2(232f, 112f), Color.white).text =
                "<color=#FFC733>Grip</color>  Follow\n<color=#FFC733>A (hold)</color>  Pick\n<color=#FF6B5E>B</color>  E-STOP";
            tipsRoot.gameObject.SetActive(false);
        }

        // ------------------------------------------------------------------------------------------------------
        // Screen content
        // ------------------------------------------------------------------------------------------------------

        private void SetButtons(params (string label, Action action, bool primary, bool enabled)[] defs)
        {
            int n = Mathf.Min(defs.Length, slots.Length);
            float width = n == 1 ? 360f : n == 2 ? 300f : 205f;
            float gap = n == 3 ? 12f : 20f;
            float start = -(n * width + (n - 1) * gap) * 0.5f + width * 0.5f;
            for (int i = 0; i < slots.Length; i++)
            {
                bool on = i < n;
                slots[i].gameObject.SetActive(on);
                if (!on) continue;
                var (label, action, primary, enabled) = defs[i];
                slotActions[i] = action;
                slots[i].interactable = enabled;
                slots[i].image.color = primary ? Gold : Secondary;
                slotTexts[i].color = primary ? GoldText : Color.white;
                slotTexts[i].text = label;
                slotTexts[i].fontSize = n == 3 ? (label.Length > 16 ? 22f : 28f) : Big;
                Place(slots[i].image.rectTransform, new Vector2(start + i * (width + gap), -170f), new Vector2(width, 76f));
            }
        }

        private string RobotLine()
        {
            if (link == null || !link.IsConnected) return "Robot offline";
            if (!HasPose) return "Robot connected";
            return string.Format(CultureInfo.InvariantCulture, "Robot {0}  x {1:F0}  y {2:F0}  z {3:F0} mm", poseMoving ? "moving" : "stopped", poseMm.x, poseMm.y, poseMm.z);
        }

        private void Refresh()
        {
            lastRefresh = Time.unscaledTime;
            if (mainRoot == null) return;
            bool connected = link != null && link.IsConnected;
            bool calibrated = calibration != null && calibration.IsCalibrated;

            // small Exit / Recalibrate buttons: Calibrate + Ready screens only (Recalibrate is a main button on the Choose screen already)
            bool calibScreen = State == FlowStateOld.Choose || State == FlowStateOld.Moving || State == FlowStateOld.Touch || State == FlowStateOld.Result || State == FlowStateOld.Ready;
            if (exitButton != null) exitButton.gameObject.SetActive(calibScreen);
            if (recalButton != null) recalButton.gameObject.SetActive(calibScreen && State != FlowStateOld.Choose);

            foreach (Image d in dots) d.gameObject.SetActive(false);
            foreach (TMP_Text r in residualTexts) r.gameObject.SetActive(false);
            statusText.color = Soft;
            bodyText.color = Color.white;
            titleText.color = Gold;
            Vector3 tipOffset = calibration != null ? calibration.TipOffsetMm : Vector3.zero;

            bool connectScreen = State == FlowStateOld.Connect;
            if (inputRoot != null) inputRoot.gameObject.SetActive(connectScreen);
            bodyText.fontSize = connectScreen ? Small : Big;
            Place(bodyText.rectTransform, connectScreen ? new Vector2(0f, 95f) : new Vector2(0f, 40f), connectScreen ? new Vector2(640f, 100f) : new Vector2(640f, 150f));
            Place(statusText.rectTransform, connectScreen ? new Vector2(0f, -85f) : new Vector2(0f, -100f), new Vector2(660f, connectScreen ? 50f : 60f));

            switch (State)
            {
                case FlowStateOld.Connect:
                    titleText.text = "Robot offline";
                    titleText.color = ErrorRed;
                    if (link != null && !addressInputInit && addressInput != null && !addressInput.isFocused)
                    {
                        addressInput.text = link.IsConnected || link.Port <= 0 ? string.Empty : link.Host + ":" + link.Port;
                        addressInputInit = true;
                    }

                    bodyText.text = ConnectBody();
                    statusText.text = Status;
#if UNITY_EDITOR
                    SetButtons(("Use 127.0.0.1", UseLoopback, false, true), ("Retry", Retry, true, true), ("Continue offline (test)", ContinueOffline, false, true));
#else
                    SetButtons(("Use 127.0.0.1", UseLoopback, false, true), ("Retry", Retry, true, true));
#endif
                    break;
                case FlowStateOld.Choose:
                    titleText.text = "Calibrate";
                    bodyText.text = calibrated ? "A saved calibration was found." : "The headset must learn where the robot is.";
                    statusText.text = string.IsNullOrEmpty(Status) ? RobotLine() : Status;
#if UNITY_EDITOR
                    if (IsFakeRobot)
                    {
                        if (calibrated) SetButtons(("Use saved calibration", UseSaved, true, true), ("Recalibrate", BeginCalibration, false, true), ("Fake calibration (test)", FakeCalibrate, false, true));
                        else SetButtons(("Fake calibration (test)", FakeCalibrate, true, true), ("Start calibration", BeginCalibration, false, true));
                    }
                    else if (calibrated) SetButtons(("Use saved calibration", UseSaved, true, true), ("Recalibrate", BeginCalibration, false, true));
                    else SetButtons(("Start calibration", BeginCalibration, true, true));
#else
                    if (calibrated) SetButtons(("Use saved calibration", UseSaved, true, true), ("Recalibrate", BeginCalibration, false, true));
                    else SetButtons(("Start calibration", BeginCalibration, true, true));
#endif
                    break;
                case FlowStateOld.Moving:
                case FlowStateOld.Touch:
                    titleText.text = "Calibrate";
                    ShowDots(calibIndex, -1);
                    bodyText.text = State == FlowStateOld.Moving
                        ? "Robot is moving to point " + (calibIndex + 1) + " of " + PointCount + ".\nKeep your hands clear."
                        : sampling ? "Hold still..." : HoldStillWarning ? "Hold still - try again" : "Touch the nozzle tip with the controller tip, hold still, press A";
                    bodyText.color = HoldStillWarning ? ErrorRed : Color.white;
                    statusText.text = TouchStatus(tipOffset);
                    if (State == FlowStateOld.Touch) SetButtons(("Tip -2 mm", () => AdjustTip(-2f), false, true), ("Tip +2 mm", () => AdjustTip(2f), false, true));
                    else SetButtons();
                    break;
                case FlowStateOld.Result:
                    titleText.text = "Check the fit";
                    if (fitFailed)
                    {
                        ShowDots(PointCount, -1);
                        bodyText.text = "That did not work:\n" + Status;
                        bodyText.color = ErrorRed;
                        statusText.text = string.Empty;
                        SetButtons(("Redo all", RedoAll, true, true));
                        break;
                    }

                    ShowDots(PointCount, OutlierIndex);
                    int grade = RigidFit.Grade(RmsMm);
                    bodyText.text = string.Format(CultureInfo.InvariantCulture, "RMS {0:F1} mm - {1}", RmsMm, grade == 0 ? "good" : grade == 1 ? "usable" : "poor");
                    bodyText.color = GradeColor(grade);
                    for (int i = 0; i < PointCount; i++)
                    {
                        residualTexts[i].gameObject.SetActive(true);
                        residualTexts[i].color = GradeColor(RigidFit.Grade(residuals[i]));
                        residualTexts[i].text = string.Format(CultureInfo.InvariantCulture, "P{0}  {1:F1} mm", i + 1, residuals[i]);
                    }

                    bool armed = Time.unscaledTime < acceptArmedUntil;
                    statusText.text = armed ? string.Format(CultureInfo.InvariantCulture, "RMS is above {0:F0} mm. Press again to accept anyway.", RigidFit.GoodRmsMm)
                        : OutlierIndex >= 0 ? "Point " + (OutlierIndex + 1) + " looks off." : string.Empty;
                    statusText.color = armed ? Amber : Soft;
                    if (OutlierIndex >= 0) SetButtons((armed ? "Accept anyway" : "Accept", Accept, true, true), ("Redo all", RedoAll, false, true), ("Redo point " + (OutlierIndex + 1), () => RedoPoint(OutlierIndex), false, true));
                    else SetButtons((armed ? "Accept anyway" : "Accept", Accept, true, true), ("Redo all", RedoAll, false, true));
                    break;
                case FlowStateOld.Ready:
                    titleText.text = "Calibrated";
                    bodyText.text = string.Format(CultureInfo.InvariantCulture, "Fit RMS {0:F1} mm.\nReady to control the arm in AR.", RmsMm);
                    statusText.text = RobotLine();
                    SetButtons(("Start control", StartControl, true, true), ("Recalibrate", BeginCalibration, false, true));
                    break;
                case FlowStateOld.Live:
                    titleText.text = string.Empty;
                    bodyText.text = string.Empty;
                    statusText.text = string.Empty;
                    SetButtons();
                    break;
            }
        }

        // "Trying 127.0.0.1:5005 (attempt 3)" + the last connection error, so a wrong address is obvious.
        private string ConnectBody()
        {
            if (link == null) return "No robot link in this scene.";
            string tried = link.Port > 0 ? link.Host + ":" + link.Port : "(no address)";
            string text = "Trying <color=#FFC733>" + tried + "</color>  (attempt " + link.Attempts + ")";
            text += string.IsNullOrEmpty(link.LastError) ? "\nNo answer yet." : "\n<color=#FF6B5E>Last error: " + link.LastError + "</color>";
            return text;
        }

        private string TouchStatus(Vector3 tipOffset)
        {
            string offset = string.Format(CultureInfo.InvariantCulture, "tip +{0:F0} mm", tipOffset.z);
            if (State == FlowStateOld.Touch && !string.IsNullOrEmpty(Status) && HoldStillWarning) return Status;
            if (State == FlowStateOld.Touch && TryExpectedPoint(out Vector3 expected) && calibration != null)
                return string.Format(CultureInfo.InvariantCulture, "Tip is {0:F0} mm from the nozzle  |  {1}", (calibration.TipPosition - expected).magnitude * 1000f, offset);
            return RobotLine() + "  |  " + offset;
        }

        private static Color GradeColor(int grade) => grade == 0 ? Good : grade == 1 ? Amber : ErrorRed;

        private void ShowDots(int done, int flagged)
        {
            for (int i = 0; i < PointCount; i++)
            {
                dots[i].gameObject.SetActive(true);
                Color c = i < done ? Gold : i == done ? Color.white : new Color(0.35f, 0.37f, 0.43f);
                if (State == FlowStateOld.Result && residuals != null && i < residuals.Length) c = GradeColor(RigidFit.Grade(residuals[i]));
                if (i == flagged) c = ErrorRed;
                dots[i].color = c;
            }
        }
    }
}
