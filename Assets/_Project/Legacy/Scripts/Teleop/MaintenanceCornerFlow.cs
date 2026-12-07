using System;
using System.Collections.Generic;
using System.Globalization;
using GemStore.Network;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.Interaction.Toolkit.Interactors;

namespace GemStore.Teleop
{
    public enum MaintCornerState
    {
        Connect,   // B: host:port, Retry
        Choose,    // B2: a saved set-up exists: use it or set up again
        Corner,    // C: four corners, the arm follows the right hand
        Result,    // C2: residuals + outline, Accept / Redo
        Live       // D: follow (grip), pick (hold A), E-STOP (B)
    }

    /// <summary>
    /// LEGACY (not in any scene in the build): the old work-area Maintenance flow, kept for reference.
    /// One small panel at a time, in front of the user.
    ///   A AR CHECK  -> B CONNECT (host:port, get_config) -> [saved set-up? use it / set up again]
    ///   C SET WORK AREA (= calibration): corners 1-2 relative hand mapping, then absolute (yaw fit), after 4 corners least-squares fit
    ///   D LIVE: grip = the arm follows the right controller tip, hold A = pick_here, B = E-STOP.
    /// Talks to RobotControl/robot_server.py through <see cref="RobotLink"/> (newline-JSON, see Docs/Robot_TCP_Interface.md).
    /// All UI is World Space + TextMeshPro. Nothing of the older Teleoperation / Calibration UI is used.
    /// </summary>
    [DefaultExecutionOrder(50)]
    public class MaintenanceCornerFlow : MonoBehaviour
    {
        // ---- JSON shapes (JsonUtility) -------------------------------------------------------------------
        [Serializable] private class ConfigMsg { public float table_z, safe_z, hover_z; public float[] drop; public bool hand_flip_lr, hand_flip_fb; public string requestId; }
        [Serializable] private class PoseMsg { public float x, y, z, r; public int mode; public bool moving, grip; public string requestId; }
        [Serializable] private class WorkAreaMsg { public bool ok; public string reason, requestId; }
        [Serializable] private class TeleopStateMsg { public bool following, clamped; public float x, y, z; public string reason; }
        [Serializable] private class StatusMsg { public string status, message, requestId, orderId; }
        [Serializable] private class ErrorMsg { public string cmd, reason, requestId; }

        // ---- test hooks (Play Mode tests drive the flow with these; null = real input) -------------------
        public static Func<bool> GripOverride, AOverride, BOverride, XOverride;
        public static Func<Vector3> TipOverride;          // controller tip, world space
        public static MaintenanceCornerFlow Instance { get; private set; }

        public MaintCornerState State { get; private set; } = MaintCornerState.Connect;
        public int CornerIndex => corners;
        public bool EStopActive { get; private set; }
        public bool Clamped { get; private set; }
        public string Message => statusText != null ? statusText.text : string.Empty;
        public RobotFrame Frame => frame;
        public IReadOnlyList<Vector2> WorkArea => workArea;
        public float Rms { get; private set; }
        public float[] Residuals => residuals;
        public Vector3 RobotPoseMm => robotPose;
        public bool ArmIsStill => ArmStill;
        public string PickStatus => pickStatus;

        // ---- robot facts (from get_config) -------------------------------------------------------------
        private float tableZ = -19.6f, safeZ = 160f, hoverZ = 20.4f;
        private List<Vector2> reach;
        private List<Vector2> workArea;               // from the server / accepted
        private bool haveConfig;
        private bool flipLeftRight, flipForwardBack;

        // ---- link + latest robot pose --------------------------------------------------------------------
        private RobotLink link;
        private Vector3 robotPose;                    // mm
        private bool poseMoving;
        private float poseTime = -99f, stillSince;
        private bool havePose;
        private string pendingPoseId;
        private float pendingPoseDeadline;
        private bool wasConnected;
        private float nextConfigRequest;

        // ---- inputs ----------------------------------------------------------------------------------------
        private InputAction gripAction, aAction, bAction, xAction;
        private NearFarInteractor rightRay, leftRay;
        private Transform rightAnchor, leftAnchor, tipSource;
        private float nextFindParts;
        private Transform tracking;                   // tracking space (calibration lives here)

        // ---- set-up state ---------------------------------------------------------------------------------------
        private int corners;                          // captured corner count 0..4
        private readonly Vector3[] tipPts = new Vector3[4];     // tracking-local metres
        private readonly Vector3[] robotPts = new Vector3[4];   // mm
        private RobotFrame frame;
        private float[] residuals = new float[0];
        private List<Vector2> pendingQuad;
        private bool gripWasHeld, needRegrip, relativeActive;
        private Vector3 handStart, robotStart;
        private float yawStart;
        private float nextTeleop;
        private int seq;
        private bool followSent;
        private float captureStart = -1f;
        private readonly List<Vector3> samples = new List<Vector3>();
        private bool waitingPair;
        private Vector3 pairTip;
        private string sampleNote = string.Empty;

        // ---- live -----------------------------------------------------------------------------------------------
        private float aHeldFor;
        private bool pickSent;
        private string pickId, pickStatus = string.Empty;
        private float controlsHintUntil;
        private Vector3 targetRobot;                  // clamped target the server reported / we computed
        private bool haveTarget;

        // ---- connect -------------------------------------------------------------------------------------------
        private bool addressInit;

        // ---- UI ------------------------------------------------------------------------------------------------------
        private RectTransform panel, bannerRoot, badgeRoot, tipRoot;
        private TMP_Text titleText, bodyText, statusText, bannerText;
        private TMP_Text[] resTexts = new TMP_Text[4];
        private readonly Image[] dots = new Image[4];
        private readonly Button[] buttons = new Button[3];
        private readonly TMP_Text[] buttonTexts = new TMP_Text[3];
        private readonly Action[] actions = new Action[3];
        private TMP_InputField addressInput;
        private Button tipMinus, tipPlus;
        private float anchorYaw;
        private bool anchorInit;
        private LineRenderer outline;
        private GameObject tipSphere, nozzleMarker, ghost;
        private readonly GameObject[] cornerDots = new GameObject[4];
        private TMP_Text ghostLabel;

        // ====================================================================================================
        // Lifecycle
        // ====================================================================================================

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Instance = null;
            GripOverride = AOverride = BOverride = XOverride = null;
            TipOverride = null;
        }

        private void Awake() => Instance = this;

        private void OnEnable()
        {
            if (gripAction == null)
            {
                gripAction = MakeAction("MaintGrip", "<XRController>{RightHand}/gripPressed", "<Keyboard>/g");
                aAction = MakeAction("MaintA", "<XRController>{RightHand}/primaryButton", "<Keyboard>/n");
                bAction = MakeAction("MaintB", "<XRController>{RightHand}/secondaryButton", "<Keyboard>/b");
                xAction = MakeAction("MaintX", "<XRController>{LeftHand}/primaryButton", "<Keyboard>/u");
                xAction.performed += _ => xPressed = true;
                bAction.performed += _ => bPressed = true;
            }

            gripAction.Enable();
            aAction.Enable();
            bAction.Enable();
            xAction.Enable();
        }

        private bool xPressed, bPressed;

        private static InputAction MakeAction(string name, params string[] bindings)
        {
            var action = new InputAction(name, InputActionType.Button);
            foreach (string b in bindings) action.AddBinding(b);
            return action;
        }

        private void OnDisable()
        {
            gripAction?.Disable();
            aAction?.Disable();
            bAction?.Disable();
            xAction?.Disable();
            SetRayBlocked(false);
        }

        private void OnDestroy()
        {
            Detach();
            SetRayBlocked(false);
            if (Instance == this) Instance = null;
            foreach (GameObject go in new[] { tipSphere, nozzleMarker, ghost, ghostLabel != null ? ghostLabel.gameObject : null,
                                              panel != null ? panel.gameObject : null, bannerRoot != null ? bannerRoot.gameObject : null,
                                              badgeRoot != null ? badgeRoot.gameObject : null,
                                              tipRoot != null ? tipRoot.gameObject : null, outline != null ? outline.gameObject : null })
            {
                if (go != null) Destroy(go);
            }

            foreach (GameObject d in cornerDots) if (d != null) Destroy(d);
        }

        private static void Safe(Action step)
        {
            try { step(); }
            catch (Exception exception) { Debug.LogException(exception); }
        }

        private void Start()
        {
            Debug.Log("[Maintenance] " + BuildStamp.Text);
            Safe(FindParts);
            Safe(BuildPanel);
            Safe(BuildBanner);
            Safe(BuildBadge);
            Safe(BuildTipButtons);
            Safe(BuildVisuals);
            if (RobotLink.Instance != null) Attach();
            State = MaintCornerState.Connect; // no passthrough check panel: diagnostics are in the log ([Passthrough] lines)
            addressInit = false;
            nextConfigRequest = 0f;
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
            if (tracking == null)
            {
                Camera cam = Camera.main;
                if (cam != null) tracking = cam.transform.parent != null ? cam.transform.parent : cam.transform;
            }

            if ((rightRay == null || leftRay == null || tipSource == null) && Time.unscaledTime >= nextFindParts)
            {
                nextFindParts = Time.unscaledTime + 1f;
                foreach (NearFarInteractor nf in FindObjectsByType<NearFarInteractor>(FindObjectsInactive.Include))
                {
                    string parent = nf.transform.parent != null ? nf.transform.parent.name : string.Empty;
                    if (parent.StartsWith("Right")) { rightRay = nf; rightAnchor = nf.transform.parent; }
                    else if (parent.StartsWith("Left")) { leftRay = nf; leftAnchor = nf.transform.parent; }
                }

                foreach (UnityEngine.XR.Interaction.Toolkit.Interactors.XRPokeInteractor poke in FindObjectsByType<UnityEngine.XR.Interaction.Toolkit.Interactors.XRPokeInteractor>(FindObjectsInactive.Include))
                {
                    if (poke.transform.parent != null && poke.transform.parent.name.StartsWith("Right"))
                        tipSource = poke.attachTransform != null ? poke.attachTransform : poke.transform;
                }

                if (tipSource == null && rightAnchor != null) tipSource = rightAnchor;
            }
        }

        // ====================================================================================================
        // Inputs and geometry
        // ====================================================================================================

        private bool GripHeld() => GripOverride != null ? GripOverride() : gripAction != null && gripAction.IsPressed();

        private bool AHeld() => AOverride != null ? AOverride() : aAction != null && aAction.IsPressed();

        private const string TipKey = "GemStore.TipOffsetMm";

        private float TipForwardMm
        {
            get => PlayerPrefs.GetFloat(TipKey + ".z", 0f);
            set { PlayerPrefs.SetFloat(TipKey + ".z", value); PlayerPrefs.Save(); }
        }

        /// <summary>Controller tip in world space (the poke attach point + the saved forward offset).</summary>
        public Vector3 TipWorld()
        {
            if (TipOverride != null) return TipOverride();
            if (tipSource != null) return tipSource.TransformPoint(new Vector3(PlayerPrefs.GetFloat(TipKey + ".x", 0f), PlayerPrefs.GetFloat(TipKey + ".y", 0f), TipForwardMm) * 0.001f);
            Camera cam = Camera.main;
            return cam != null ? cam.transform.position + cam.transform.forward * 0.4f : Vector3.zero;
        }

        private Vector3 ToTracking(Vector3 world) => tracking != null ? tracking.InverseTransformPoint(world) : world;

        private Vector3 ToWorld(Vector3 trackingLocal) => tracking != null ? tracking.TransformPoint(trackingLocal) : trackingLocal;

        private Vector3 RobotToWorld(Vector3 mm) => frame != null ? ToWorld(frame.ToUnity(mm)) : Vector3.zero;

        private Vector3 WorldToRobot(Vector3 world) => frame != null ? frame.ToRobot(ToTracking(world)) : Vector3.zero;

        private float HeadYawTracking()
        {
            Camera cam = Camera.main;
            if (cam == null) return 0f;
            Vector3 f = tracking != null ? tracking.InverseTransformDirection(cam.transform.forward) : cam.transform.forward;
            return Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
        }

        private void SetRayBlocked(bool blocked)
        {
            if (rightRay != null && rightRay.enabled == blocked) rightRay.enabled = !blocked;
        }

        // ====================================================================================================
        // Link
        // ====================================================================================================

        private void HandleConnection(bool up)
        {
            if (!up)
            {
                StopFollowLocal();
                waitingPair = false;
                captureStart = -1f;
                haveConfig = false;
                if (State >= MaintCornerState.Choose) { State = MaintCornerState.Connect; Refresh(); }
                return;
            }

            nextConfigRequest = 0f;
        }

        private void HandleMessage(string type, string json)
        {
            switch (type)
            {
                case "config": OnConfig(json); break;
                case "robot_pose": OnPose(json); break;
                case "work_area": OnWorkAreaReply(json); break;
                case "teleop_state": OnTeleopState(json); break;
                case "status": OnStatus(json); break;
                case "cmd_error": OnCmdError(json); break;
            }
        }

        private void OnConfig(string json)
        {
            ConfigMsg c = JsonUtility.FromJson<ConfigMsg>(json);
            if (c == null) return;
            tableZ = c.table_z;
            safeZ = c.safe_z;
            hoverZ = c.hover_z;
            reach = MiniJson.Pairs(json, "reach_area");
            workArea = MiniJson.Pairs(json, "work_area");
            if (workArea != null && workArea.Count < 3) workArea = null;
            if (c.hand_flip_lr) flipLeftRight = true;
            if (c.hand_flip_fb) flipForwardBack = true;
            haveConfig = true;
            if (State == MaintCornerState.Connect) AfterConfig();
        }

        private void AfterConfig()
        {
            bool saved = WorkCalibration.TryLoad(out RobotFrame savedFrame, out List<Vector2> savedCorners, out float savedRms);
            if (saved && workArea != null)
            {
                frame = savedFrame;
                pendingQuad = savedCorners;
                Rms = savedRms;
                State = MaintCornerState.Choose;
            }
            else
            {
                BeginSetup();
            }

            Refresh();
        }

        public void BeginSetup()
        {
            StopFollowLocal();
            corners = 0;
            frame = null;
            relativeActive = false;
            residuals = new float[0];
            Rms = 0f;
            waitingPair = false;
            captureStart = -1f;
            needRegrip = GripHeld();
            State = MaintCornerState.Corner;
            Refresh();
        }

        private void OnPose(string json)
        {
            PoseMsg p = JsonUtility.FromJson<PoseMsg>(json);
            if (p == null) return;
            robotPose = new Vector3(p.x, p.y, p.z);
            bool wasMoving = poseMoving;
            poseMoving = p.moving;
            poseTime = Time.unscaledTime;
            havePose = true;
            if (poseMoving) stillSince = -1f;
            else if (wasMoving || stillSince < 0f) stillSince = Time.unscaledTime;
            if (waitingPair && !string.IsNullOrEmpty(p.requestId) && p.requestId == pendingPoseId) FinishPair(p);
        }

        private void OnTeleopState(string json)
        {
            TeleopStateMsg s = JsonUtility.FromJson<TeleopStateMsg>(json);
            if (s == null) return;
            Clamped = s.clamped;
            if (s.clamped) { targetRobot = new Vector3(s.x, s.y, s.z); haveTarget = true; }
        }

        private void OnStatus(string json)
        {
            StatusMsg s = JsonUtility.FromJson<StatusMsg>(json);
            if (s == null || string.IsNullOrEmpty(pickId)) return;
            string id = string.IsNullOrEmpty(s.requestId) ? s.orderId : s.requestId;
            if (id != pickId) return;
            pickStatus = s.status + (string.IsNullOrEmpty(s.message) ? string.Empty : ": " + s.message);
            if (s.status == "done" || s.status == "error") { pickSent = false; }
            if (s.status == "error") SetStatus(s.message, FlowUi.ErrorRed);
        }

        private void OnCmdError(string json)
        {
            ErrorMsg e = JsonUtility.FromJson<ErrorMsg>(json);
            if (e == null) return;
            string reason = string.IsNullOrEmpty(e.reason) ? "command refused" : e.reason;
            Debug.LogWarning("[Maintenance] robot refused " + e.cmd + ": " + reason);
            SetStatus(reason, FlowUi.ErrorRed);
        }

        private void OnWorkAreaReply(string json)
        {
            WorkAreaMsg w = JsonUtility.FromJson<WorkAreaMsg>(json);
            if (w == null || State != MaintCornerState.Result) return;
            if (!w.ok)
            {
                SetStatus("The robot refused the area: " + w.reason, FlowUi.ErrorRed);
                return;
            }

            workArea = pendingQuad;
            WorkCalibration.Save(frame, pendingQuad, Rms);
            State = MaintCornerState.Live;
            controlsHintUntil = Time.unscaledTime + 15f;
            Refresh();
        }

        // ====================================================================================================
        // Update
        // ====================================================================================================

        private void Update()
        {
            Safe(FindParts);
            if (link == null && RobotLink.Instance != null) Attach();
            bool connected = link != null && link.IsConnected;
            if (connected != wasConnected) { wasConnected = connected; Refresh(); }

            if (bPressed)
            {
                bPressed = false;
                EStop();
            }

            if (BOverride != null && BOverride()) { BOverride = null; EStop(); }

            switch (State)
            {
                case MaintCornerState.Connect: UpdateConnect(connected); break;
                case MaintCornerState.Corner: UpdateCorner(connected); break;
                case MaintCornerState.Result: UpdateResult(); break;
                case MaintCornerState.Live: UpdateLive(connected); break;
            }

            if (waitingPair && Time.unscaledTime > pendingPoseDeadline)
            {
                waitingPair = false;
                SetNotice("No answer from the robot for the pose. Press A again.", FlowUi.ErrorRed);
            }

            UpdateVisuals();
            UpdateAnchors();
        }

        // ---- B: connect ----------------------------------------------------------------------------------------
        private void UpdateConnect(bool connected)
        {
            if (link == null) { SetBody("No RobotLink in this scene."); return; }
            if (addressInput != null && !addressInit && !addressInput.isFocused)
            {
                addressInit = true;
                addressInput.text = IsFake ? "FAKE ROBOT" : link.Host + ":" + link.Port;
            }

            if (!connected)
            {
                string err = string.IsNullOrEmpty(link.LastError) ? "waiting..." : link.LastError;
                SetBody("Robot not connected.\nEnter the PC address and press Retry.");
                SetStatus("Last error: " + err + "  (attempt " + link.Attempts + ")", FlowUi.Soft);
                return;
            }

            SetBody("Connected. Asking the robot for its settings...");
            if (!haveConfig && Time.unscaledTime >= nextConfigRequest)
            {
                nextConfigRequest = Time.unscaledTime + 1.5f;
                link.SendRaw("{\"type\":\"get_config\",\"requestId\":\"cfg\"}");
            }
        }

        private void Retry()
        {
            if (link == null) return;
            string text = addressInput != null ? addressInput.text.Trim() : string.Empty;
            if (!IsFake && text.Length > 0 && TryParseAddress(text, out string host, out int port))
            {
                if (host != link.Host || port != link.Port) link.SetAddress(host, port);
                addressInit = true;
            }
            else if (!IsFake && text.Length > 0)
            {
                SetStatus("Use the form 192.168.1.20:5005", FlowUi.ErrorRed);
                return;
            }

            haveConfig = false;
            nextConfigRequest = 0f;
            if (link.IsConnected) link.SendRaw("{\"type\":\"get_config\",\"requestId\":\"cfg\"}");
        }

        private void UseLocalhost()
        {
            if (link == null) return;
            addressInit = false;
            haveConfig = false;
            link.SetAddress("127.0.0.1", 5005);
        }

        public static bool TryParseAddress(string text, out string host, out int port)
        {
            host = null;
            port = 5005;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string[] parts = text.Trim().Split(':');
            if (parts.Length > 2 || parts[0].Length == 0) return false;
            host = parts[0];
            if (parts.Length == 2 && (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)) return false;
            return true;
        }

        // ---- C: corners --------------------------------------------------------------------------------------------
        private bool ArmStill => havePose && !poseMoving && stillSince >= 0f && Time.unscaledTime - stillSince > 0.5f && Time.unscaledTime - poseTime < 1f;

        private void UpdateCorner(bool connected)
        {
            if (!connected) return;
            bool grip = GripHeld();
            HandleFollow(grip, false);

            if (xPressed || (XOverride != null && XOverride()))
            {
                xPressed = false;
                XOverride = null;
                UndoCorner();
            }
            else xPressed = false;

            // capture (A): only with the grip released and the arm stopped
            if (!grip && !EStopActive)
            {
                if (captureStart >= 0f) UpdateSampling();
                else if (!waitingPair)
                {
                    bool a = AHeld();
                    if (a && !aWasDown) TryStartCapture();
                    aWasDown = a;
                    if (!a && Time.unscaledTime >= noticeUntil) SetStatus(HintForCorner(), FlowUi.Soft);
                }
            }
            else if (captureStart >= 0f) { captureStart = -1f; samples.Clear(); }

            if (grip && !needRegrip) { noticeUntil = 0f; SetStatus("Following your hand. Release the grip to stop the arm.", FlowUi.Gold); }
            bool pointed = RayAimedAtPanel();
            SetRayBlocked(!pointed || grip || captureStart >= 0f);
        }

        private bool aWasDown;

        private string HintForCorner()
        {
            if (needRegrip) return "Release the grip, then hold it again to move the arm.";
            string far = string.Empty;
            if (corners == 1 && havePose)
            {
                // corner 2 must be >= 30 mm from corner 1 for BOTH the arm and the hand: show the live numbers
                float arm = new Vector2(robotPose.x - robotPts[0].x, robotPose.y - robotPts[0].y).magnitude;
                Vector3 d = ToTracking(TipWorld()) - tipPts[0];
                float hand = new Vector2(d.x, d.z).magnitude * 1000f;
                far = "\nFrom corner 1: arm " + arm.ToString("F0", CultureInfo.InvariantCulture) + " mm, hand " + hand.ToString("F0", CultureInfo.InvariantCulture) + " mm (need " + HandMapping.MinSeparationMm.ToString("F0", CultureInfo.InvariantCulture) + " each)";
            }

            if (!ArmStill) return "Hold right GRIP and move your hand: the arm follows. Release to stop." + far;
            return "Touch the nozzle tip with the controller tip, hold still, press A.   (X = undo)" + far;
        }

        private void TryStartCapture()
        {
            if (!ArmStill)
            {
                string why = !havePose || Time.unscaledTime - poseTime >= 1f ? "No pose from the robot yet. Wait a moment and press A again." : "The arm is still moving. Wait until it stops, then press A.";
                SetNotice(why, FlowUi.ErrorRed);
                return;
            }

            if (EStopActive) return;
            samples.Clear();
            captureStart = Time.unscaledTime;
            SetStatus("Hold still...", FlowUi.Gold);
        }

        private void UpdateSampling()
        {
            samples.Add(ToTracking(TipWorld()));
            if (Time.unscaledTime - captureStart < 0.5f) return;
            captureStart = -1f;
            Vector3 mean = Vector3.zero;
            foreach (Vector3 s in samples) mean += s / samples.Count;
            float spread = 0f;
            foreach (Vector3 s in samples) spread = Mathf.Max(spread, (s - mean).magnitude);
            samples.Clear();
            if (spread * 1000f > 2f)
            {
                SetNotice("The tip moved " + (spread * 1000f).ToString("F1", CultureInfo.InvariantCulture) + " mm. Hold still and press A again.", FlowUi.ErrorRed);
                return;
            }

            pairTip = mean;
            pendingPoseId = "cap" + corners;
            pendingPoseDeadline = Time.unscaledTime + 2f;
            waitingPair = true;
            link.SendRaw("{\"type\":\"get_pose\",\"requestId\":\"" + pendingPoseId + "\"}");
        }

        private void FinishPair(PoseMsg p)
        {
            waitingPair = false;
            if (p.moving) { SetNotice("The arm was still moving. Press A again.", FlowUi.ErrorRed); return; }
            tipPts[corners] = pairTip;
            robotPts[corners] = new Vector3(p.x, p.y, p.z);
            corners++;
            if (corners == 2)
            {
                if (!HandMapping.TryFitYaw(new[] { tipPts[0], tipPts[1] }, new[] { robotPts[0], robotPts[1] }, out RobotFrame yaw, out string error))
                {
                    corners = 1;
                    Refresh();
                    SetNotice("Corner 2 not taken: " + error, FlowUi.ErrorRed, 6f);
                    return;
                }

                frame = yaw;
            }
            else if (corners == 4)
            {
                if (!RigidFit.TryFit(tipPts, robotPts, out RobotFrame fit, out string fitError))
                {
                    corners = 3;
                    Refresh();
                    SetNotice(fitError, FlowUi.ErrorRed, 6f);
                    return;
                }

                var xy = new List<Vector2>();
                for (int i = 0; i < 4; i++) xy.Add(new Vector2(robotPts[i].x, robotPts[i].y));
                if (!WorkAreaMath.TryMakeQuad(reach, xy, out pendingQuad, out string quadError))
                {
                    corners = 3;
                    Refresh();
                    SetNotice(quadError + " Undo (X) and touch that corner again.", FlowUi.ErrorRed, 6f);
                    return;
                }

                frame = fit;
                residuals = fit.ErrorsMm;
                Rms = RigidFit.Rms(residuals);
                State = MaintCornerState.Result;
            }

            relativeActive = false;
            Refresh();
            if (State == MaintCornerState.Corner)
                SetNotice("Corner " + corners + " captured. Now hold the GRIP, move the arm to corner " + (corners + 1) + ", release, press A.", FlowUi.Gold);
        }

        private void UndoCorner()
        {
            if (corners <= 0) return;
            corners--;
            if (corners < 2) frame = null;
            residuals = new float[0];
            Refresh();
            SetNotice("Corner " + (corners + 1) + " undone.", FlowUi.Soft);
        }

        // ---- following (corners and live) ----------------------------------------------------------------------
        private void HandleFollow(bool grip, bool live)
        {
            bool block = EStopActive || (link != null && !link.IsConnected);
            if (needRegrip)
            {
                if (!grip) needRegrip = false;
                grip = false;
            }

            if (block) grip = false;
            bool pressedNow = grip && !gripWasHeld;
            gripWasHeld = grip;
            if (!grip)
            {
                if (followSent) StopFollowLocal();
                return;
            }

            if (waitingPair || captureStart >= 0f) return;
            Vector3 hand = ToTracking(TipWorld());
            if (pressedNow)
            {
                relativeActive = frame == null;
                handStart = hand;
                yawStart = HeadYawTracking();
                if (relativeActive)
                {
                    if (!havePose || Time.unscaledTime - poseTime > 1f)
                    {
                        SetStatus("No robot pose yet. Release the grip and try again.", FlowUi.ErrorRed);
                        needRegrip = true;
                        return;
                    }

                    robotStart = robotPose;
                }
            }

            Vector3 target = relativeActive
                ? HandMapping.Relative(robotStart, handStart, hand, yawStart, flipLeftRight, flipForwardBack)
                : frame != null ? frame.ToRobot(hand) : robotStart;
            targetRobot = target;
            haveTarget = true;
            if (Time.unscaledTime >= nextTeleop)
            {
                nextTeleop = Time.unscaledTime + 0.05f;
                SendTeleop(target, live);
            }
        }

        private void SendTeleop(Vector3 mm, bool live)
        {
            if (link == null) return;
            followSent = true;
            link.SendRaw(string.Format(CultureInfo.InvariantCulture, "{{\"type\":\"teleop\",\"seq\":{0},\"enable\":true,\"x\":{1:F2},\"y\":{2:F2},\"z\":{3:F2},\"mode\":\"{4}\"}}",
                ++seq, mm.x, mm.y, mm.z, live ? "live" : "setup"));
        }

        private void StopFollowLocal()
        {
            if (followSent && link != null) link.SendRaw("{\"type\":\"teleop\",\"enable\":false}");
            followSent = false;
            gripWasHeld = false;
            Clamped = false;
        }

        // ---- C2: result ----------------------------------------------------------------------------------------------
        private void UpdateResult()
        {
            HandleFollow(false, false);
            SetRayBlocked(false);
        }

        public void Accept()
        {
            if (pendingQuad == null || link == null) return;
            if (Rms > RigidFit.AmberRmsMm) { SetStatus("The fit is too poor (RMS " + Rms.ToString("F1", CultureInfo.InvariantCulture) + " mm). Redo all.", FlowUi.ErrorRed); return; }
            link.SendRaw("{\"type\":\"set_work_area\",\"requestId\":\"wa\",\"corners\":" + MiniJson.FromPairs(pendingQuad) + "}");
            SetStatus("Sending the work area to the robot...", FlowUi.Soft);
        }

        public void UseSaved()
        {
            State = MaintCornerState.Live;
            controlsHintUntil = Time.unscaledTime + 15f;
            Refresh();
        }

        // ---- D: live ----------------------------------------------------------------------------------------------------
        private void UpdateLive(bool connected)
        {
            if (!connected || frame == null) return;
            bool grip = GripHeld();
            HandleFollow(grip, true);
            bool a = AHeld() && !grip && !EStopActive;
            aHeldFor = a ? aHeldFor + Time.unscaledDeltaTime : 0f;
            if (a && aHeldFor >= 0.5f && !pickSent && ArmStillOrPicked())
            {
                pickSent = true;
                pickId = "pick" + (++seq);
                pickStatus = "sent";
                aHeldFor = 0f;
                link.SendRaw("{\"type\":\"pick_here\",\"requestId\":\"" + pickId + "\"}");
            }

            if (pickSent && pickStatus.StartsWith("done")) pickSent = false;
            SetRayBlocked(!RayAimedAtPanel() || grip);
            if (!grip && haveTarget && !followSent) { /* the ghost follows the real nozzle again */ }
            SetStatus(LiveStatus(), pickStatus.StartsWith("error") ? FlowUi.ErrorRed : FlowUi.Soft);
        }

        private bool ArmStillOrPicked() => ArmStill;

        private string LiveStatus()
        {
            if (Time.unscaledTime < controlsHintUntil) return "Grip = follow    A (hold) = pick    B = E-STOP";
            if (!string.IsNullOrEmpty(pickStatus) && pickId != null) return "Pick: " + pickStatus;
            if (followSent) return Clamped ? "Following (limited by the work area)" : "Following";
            return "Ready";
        }

        // ---- E-STOP ----------------------------------------------------------------------------------------------------------
        public void EStop()
        {
            EStopActive = true;
            StopFollowLocalNoDisable();
            link?.SendRaw("{\"type\":\"estop\"}");
            needRegrip = true;
            pickSent = false;
            captureStart = -1f;
            waitingPair = false;
            Refresh();
        }

        private void StopFollowLocalNoDisable()
        {
            followSent = false;
            gripWasHeld = false;
        }

        public void ResetEStop()
        {
            link?.SendRaw("{\"type\":\"estop_reset\"}");
            EStopActive = false;
            needRegrip = true; // release the grip and press it again before the arm follows
            Refresh();
        }

        private void Exit()
        {
            StopFollowLocal();
            ModeSwitcher.LoadModeSelect();
        }

        private bool RayAimedAtPanel()
        {
            if (rightAnchor == null || panel == null || !panel.gameObject.activeInHierarchy) return false;
            Vector3 to = panel.position - rightAnchor.position;
            return Vector3.Angle(rightAnchor.forward, to) < 25f;
        }

        // ====================================================================================================
        // UI
        // ====================================================================================================

        private void SetBody(string text)
        {
            if (bodyText != null && bodyText.text != text) bodyText.text = text;
        }

        private void SetStatus(string text, Color color)
        {
            if (statusText == null) return;
            if (statusText.text != text) statusText.text = text;
            statusText.color = color;
        }

        private float noticeUntil;

        /// <summary>A result message (capture ok / failed) that stays for a few seconds; the per-frame hint must not wipe it.</summary>
        private void SetNotice(string text, Color color, float seconds = 4f)
        {
            SetStatus(text, color);
            noticeUntil = Time.unscaledTime + seconds;
        }

        private void SetButton(int slot, string label, Action action, Color fill, bool interactable = true)
        {
            bool on = action != null;
            buttons[slot].gameObject.SetActive(on);
            actions[slot] = action;
            if (!on) return;
            buttonTexts[slot].text = label;
            buttons[slot].image.color = fill;
            buttons[slot].interactable = interactable;
        }

        private void BuildPanel()
        {
            panel = FlowUi.NewCanvas("Maint_Panel", new Vector2(700f, 470f));
            titleText = FlowUi.NewText("Title", panel, FlowUi.Big, FontStyles.Bold, new Vector2(0f, 180f), new Vector2(640f, 56f), FlowUi.Gold);
            for (int i = 0; i < 4; i++)
            {
                dots[i] = FlowUi.NewImage("Dot" + i, panel, Color.grey, false);
                dots[i].sprite = FlowUi.Circle();
                dots[i].raycastTarget = false;
                FlowUi.Place(dots[i].rectTransform, new Vector2(-105f + 70f * i, 128f), new Vector2(34f, 34f));
            }

            bodyText = FlowUi.NewText("Body", panel, FlowUi.Big, FontStyles.Normal, new Vector2(0f, 30f), new Vector2(640f, 170f), Color.white);
            for (int i = 0; i < 4; i++)
            {
                resTexts[i] = FlowUi.NewText("Residual" + i, panel, FlowUi.Small, FontStyles.Bold, new Vector2(-170f + 340f * (i % 2), 125f - 42f * (i / 2)), new Vector2(320f, 40f), FlowUi.Soft);
                resTexts[i].textWrappingMode = TextWrappingModes.NoWrap;
            }

            addressInput = FlowUi.NewInput("AddressField", panel, new Vector2(0f, -20f), new Vector2(460f, 56f), "192.168.1.20:5005");
            addressInput.onSubmit.AddListener(_ => Retry());
            statusText = FlowUi.NewText("Status", panel, FlowUi.Small, FontStyles.Normal, new Vector2(0f, -95f), new Vector2(660f, 76f), FlowUi.Soft);
            statusText.enableAutoSizing = true; // long messages shrink instead of running over the buttons
            statusText.fontSizeMin = 17f;
            statusText.fontSizeMax = FlowUi.Small;
            for (int i = 0; i < 3; i++)
            {
                int index = i;
                buttons[i] = FlowUi.NewButton("Button" + i, panel, new Vector2(-225f + 225f * i, -178f), new Vector2(210f, 76f), FlowUi.Secondary, Color.white, string.Empty, FlowUi.Small + 2f, out buttonTexts[i]);
                buttons[i].onClick.AddListener(() => actions[index]?.Invoke());
            }

            // small "Exit to menu" button, top-right of the panel on every set-up step (the live panel has its own Exit)
            exitButton = FlowUi.NewButton("ExitMenu", panel, new Vector2(255f, 205f), new Vector2(190f, 50f), FlowUi.Secondary, Color.white, "Exit to menu", FlowUi.Small, out _);
            exitButton.onClick.AddListener(Exit);
        }

        private Button exitButton;

        private void BuildBanner()
        {
            bannerRoot = FlowUi.NewCanvas("Maint_EStopBanner", new Vector2(700f, 190f));
            bannerRoot.GetComponentInChildren<Image>().color = new Color(0.55f, 0.05f, 0.05f, 0.92f);
            bannerText = FlowUi.NewText("Text", bannerRoot, 40f, FontStyles.Bold, new Vector2(0f, 38f), new Vector2(640f, 70f), Color.white);
            bannerText.text = "E-STOP - arm stopped";
            FlowUi.NewButton("Reset", bannerRoot, new Vector2(0f, -45f), new Vector2(260f, 70f), Color.white, new Color(0.5f, 0.05f, 0.05f, 1f), "Reset", 36f, out _)
                .onClick.AddListener(ResetEStop);
            bannerRoot.gameObject.SetActive(false);
        }

        private void BuildBadge()
        {
            badgeRoot = FlowUi.NewCanvas("Maint_FakeBadge", new Vector2(420f, 90f), false);
            badgeRoot.GetComponentInChildren<Image>().color = new Color(1f, 0.6f, 0.05f, 0.95f);
            FlowUi.NewText("Text", badgeRoot, 44f, FontStyles.Bold, Vector2.zero, new Vector2(400f, 80f), Color.black).text = "FAKE ROBOT";
            badgeRoot.gameObject.SetActive(false);
        }

        // Left-hand "Tip -2 / +2 mm" nudge (only while touching corners).
        private void BuildTipButtons()
        {
            tipRoot = FlowUi.NewCanvas("Maint_TipButtons", new Vector2(360f, 110f));
            FlowUi.NewText("Label", tipRoot, 22f, FontStyles.Normal, new Vector2(0f, 38f), new Vector2(340f, 30f), FlowUi.Soft).text = "Tip length";
            tipMinus = FlowUi.NewButton("Minus", tipRoot, new Vector2(-85f, -12f), new Vector2(150f, 62f), FlowUi.Secondary, Color.white, "-2 mm", 30f, out _);
            tipPlus = FlowUi.NewButton("Plus", tipRoot, new Vector2(85f, -12f), new Vector2(150f, 62f), FlowUi.Secondary, Color.white, "+2 mm", 30f, out _);
            tipMinus.onClick.AddListener(() => TipForwardMm -= 2f);
            tipPlus.onClick.AddListener(() => TipForwardMm += 2f);
            tipRoot.gameObject.SetActive(false);
        }

        private void BuildVisuals()
        {
            outline = FlowUi.NewLine("Maint_Outline", FlowUi.Gold, 0.004f, 4, true);
            tipSphere = FlowUi.NewSphere("Maint_Tip", 0.005f, Color.white);
            nozzleMarker = FlowUi.NewSphere("Maint_Nozzle", 0.012f, FlowUi.Good);
            ghost = FlowUi.NewSphere("Maint_Ghost", 0.016f, FlowUi.Gold);
            for (int i = 0; i < 4; i++) cornerDots[i] = FlowUi.NewSphere("Maint_Corner" + i, 0.008f, FlowUi.Gold);
            ghostLabel = FlowUi.NewWorldLabel("Maint_GhostLabel", 0.12f, new Vector2(0.4f, 0.05f), Color.white, string.Empty);
        }

        // Rebuilds what is on the panel for the current state.
        private void Refresh()
        {
            if (panel == null) return;
            noticeUntil = 0f;
            if (exitButton != null) exitButton.gameObject.SetActive(State != MaintCornerState.Live);
            bool connected = link != null && link.IsConnected;
            addressInput.gameObject.SetActive(State == MaintCornerState.Connect);
            foreach (TMP_Text r in resTexts) r.gameObject.SetActive(false);
            foreach (Image d in dots) d.gameObject.SetActive(false);
            SetStatus(string.Empty, FlowUi.Soft);
            for (int i = 0; i < 3; i++) SetButton(i, string.Empty, null, FlowUi.Secondary);
            bodyText.rectTransform.anchoredPosition = new Vector2(0f, 30f);
            panel.sizeDelta = new Vector2(700f, 470f);
            titleText.rectTransform.anchoredPosition = new Vector2(0f, 180f);
            switch (State)
            {
                case MaintCornerState.Connect:
                    titleText.text = "B  Connect to the robot";
                    SetButton(0, "Retry", Retry, FlowUi.Gold);
#if UNITY_EDITOR
                    SetButton(1, "Use 127.0.0.1", UseLocalhost, FlowUi.Secondary);
#endif
                    break;
                case MaintCornerState.Choose:
                    titleText.text = "B  Saved work area found";
                    SetBody("A saved set-up exists for this robot.\nUse it, or set up the work area again.");
                    SetButton(0, "Use saved", UseSaved, FlowUi.Gold);
                    SetButton(1, "Set up again", BeginSetup, FlowUi.Secondary);
                    break;
                case MaintCornerState.Corner:
                    titleText.text = "C  Set the work area";
                    int n = Mathf.Min(corners + 1, 4);
                    SetBody("Move the arm to corner " + n + " of the area where dropped gems can be picked");
                    for (int i = 0; i < 4; i++)
                    {
                        dots[i].gameObject.SetActive(true);
                        dots[i].color = i < corners ? FlowUi.Good : i == corners ? FlowUi.Gold : Color.grey;
                    }

                    if (frame == null)
                    {
                        SetButton(0, "Flip left/right", () => { flipLeftRight = !flipLeftRight; Refresh(); }, flipLeftRight ? FlowUi.Gold : FlowUi.Secondary);
                        SetButton(1, "Flip forward/back", () => { flipForwardBack = !flipForwardBack; Refresh(); }, flipForwardBack ? FlowUi.Gold : FlowUi.Secondary);
                    }

                    SetButton(2, "Redo all", BeginSetup, FlowUi.Secondary);
                    break;
                case MaintCornerState.Result:
                    titleText.text = "C  Check the work area";
                    for (int i = 0; i < 4; i++)
                    {
                        float r = i < residuals.Length ? residuals[i] : 0f;
                        resTexts[i].gameObject.SetActive(true);
                        resTexts[i].text = "Corner " + (i + 1) + ": " + r.ToString("F1", CultureInfo.InvariantCulture) + " mm";
                        int grade = RigidFit.Grade(r);
                        resTexts[i].color = grade == 0 ? FlowUi.Good : grade == 1 ? FlowUi.Amber : FlowUi.ErrorRed;
                    }

                    bodyText.rectTransform.anchoredPosition = new Vector2(0f, -25f);
                    SetBody("RMS " + Rms.ToString("F1", CultureInfo.InvariantCulture) + " mm\nDoes the outline match the table and the dot sit on the nozzle?");
                    SetButton(0, "Accept", Accept, FlowUi.Gold, Rms <= RigidFit.AmberRmsMm);
                    SetButton(2, "Redo all", BeginSetup, FlowUi.Secondary);
                    break;
                case MaintCornerState.Live:
                    titleText.text = "D  Live";
                    panel.sizeDelta = new Vector2(700f, 330f);
                    titleText.rectTransform.anchoredPosition = new Vector2(0f, 120f);
                    bodyText.rectTransform.anchoredPosition = new Vector2(0f, 50f);
                    SetBody(string.Empty);
                    SetButton(0, "Set up again", BeginSetup, FlowUi.Secondary);
                    SetButton(1, "Exit", Exit, FlowUi.Secondary);
                    SetButton(2, "E-STOP", EStop, FlowUi.ErrorRed);
                    break;
            }

            SetButtonsAnchor();
        }

        private void SetButtonsAnchor()
        {
            float y = State == MaintCornerState.Live ? -95f : -178f;
            for (int i = 0; i < 3; i++)
            {
                RectTransform rt = buttons[i].image.rectTransform;
                rt.anchoredPosition = new Vector2(rt.anchoredPosition.x, y);
            }

            statusText.rectTransform.anchoredPosition = new Vector2(0f, State == MaintCornerState.Live ? -20f : -95f);
        }

        // Panel (and banner, badge, status line) follow the gaze lazily, ~0.7 m in front.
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
            Quaternion rot = Quaternion.LookRotation(flat, Vector3.up);
            Vector3 pos = ct.position + flat * 0.7f + Vector3.down * (State == MaintCornerState.Live ? 0.2f : 0.02f);

            if (panel != null)
            {
                panel.gameObject.SetActive(!EStopActive);
                panel.SetPositionAndRotation(pos, rot);
            }

            if (bannerRoot != null)
            {
                bannerRoot.gameObject.SetActive(EStopActive);
                bannerRoot.SetPositionAndRotation(ct.position + flat * 0.6f + Vector3.down * 0.08f, rot);
            }

            bool fake = IsFake;
            if (badgeRoot != null)
            {
                badgeRoot.gameObject.SetActive(fake);
                if (fake) badgeRoot.SetPositionAndRotation(pos + Vector3.up * (State == MaintCornerState.Live ? 0.2f : 0.18f) + flat * 0.0f, rot);
            }

            if (tipRoot != null)
            {
                bool show = State == MaintCornerState.Corner && leftAnchor != null && !EStopActive;
                tipRoot.gameObject.SetActive(show);
                if (show)
                {
                    Vector3 p = leftAnchor.position + Vector3.up * 0.12f;
                    tipRoot.SetPositionAndRotation(p, Quaternion.LookRotation(p - ct.position, Vector3.up));
                }
            }
        }

        private bool IsFake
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

        // ====================================================================================================
        // 3D visuals
        // ====================================================================================================

        private void UpdateVisuals()
        {
            if (nozzleMarker == null || ghost == null || tipSphere == null || outline == null) return; // built late or already torn down
            Camera cam = Camera.main;
            bool haveFrame = frame != null;
            bool arm = haveFrame && havePose && link != null && link.IsConnected;
            bool showOutline = haveFrame && ((State == MaintCornerState.Result || State == MaintCornerState.Live) && (pendingQuad != null || workArea != null));
            if (outline != null)
            {
                outline.enabled = showOutline;
                if (showOutline)
                {
                    List<Vector2> quad = State == MaintCornerState.Result || workArea == null ? pendingQuad : workArea;
                    if (quad != null && quad.Count >= 3)
                    {
                        if (outline.positionCount != quad.Count) outline.positionCount = quad.Count;
                        for (int i = 0; i < quad.Count; i++) outline.SetPosition(i, RobotToWorld(new Vector3(quad[i].x, quad[i].y, tableZ)));
                    }
                }
            }

            bool nozzleOn = arm && (State == MaintCornerState.Corner || State == MaintCornerState.Result || State == MaintCornerState.Live);
            nozzleMarker.SetActive(nozzleOn);
            if (nozzleOn) nozzleMarker.transform.position = RobotToWorld(robotPose);

            bool ghostOn = haveFrame && haveTarget && followSent && !relativeActive && !EStopActive && (State == MaintCornerState.Live || State == MaintCornerState.Corner);
            ghost.SetActive(ghostOn);
            if (ghostOn)
            {
                ghost.transform.position = RobotToWorld(targetRobot);
                FlowUi.SetColor(ghost, Clamped ? FlowUi.ErrorRed : FlowUi.Gold);
            }

            bool label = ghostLabel != null && State == MaintCornerState.Live && !string.IsNullOrEmpty(pickStatus) && pickId != null && nozzleOn;
            if (ghostLabel != null)
            {
                ghostLabel.gameObject.SetActive(label);
                if (label)
                {
                    ghostLabel.text = pickStatus;
                    FlowUi.Billboard(ghostLabel.transform, RobotToWorld(robotPose) + Vector3.up * 0.05f, cam);
                }
            }

            bool tipOn = State == MaintCornerState.Corner && !EStopActive;
            tipSphere.SetActive(tipOn);
            if (tipOn) tipSphere.transform.position = TipWorld();

            for (int i = 0; i < 4; i++)
            {
                bool on = State == MaintCornerState.Corner && i < corners && frame != null;
                cornerDots[i].SetActive(on);
                if (on) cornerDots[i].transform.position = RobotToWorld(robotPts[i]);
            }
        }
    }
}
