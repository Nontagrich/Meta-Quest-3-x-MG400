using System;
using System.Collections.Generic;
using System.Globalization;
using GemStore.Network;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using UnityEngine.XR;
using UnityEngine.XR.Interaction.Toolkit.Interactors;
using UnityEngine.XR.Interaction.Toolkit.Inputs.Readers;
using UnityEngine.XR.Interaction.Toolkit.UI;

namespace GemStore.Teleop
{
    /// <summary>The four screens of the Maintenance mode, in order.</summary>
    public enum MaintStep
    {
        Connect,      // host:port, Retry; auto-advance once the robot answers
        Hand,         // left or right hand (remembered)
        MoveToStart,  // the arm goes to the fixed start pose (maintenance.start_pose); "Arrived" only when the server
                      // reports done AND a fresh pose shows the arm stopped there (1 mm). "Skip" if already there
        Control       // clutch control, suction toggle
    }

    /// <summary>Progress of the MOVE TO START step.</summary>
    public enum StartPhase
    {
        Idle,       // waiting for the user to press Move to start (or Skip)
        Moving,     // move_to_start sent, no reply yet
        Verifying,  // the server said move_to_start_done; waiting for a fresh pose that shows the arm stopped at safe_z
        Arrived     // verified: the arm is at the start position
    }

    /// <summary>The Control step is in exactly one of these (Part A): Follow while A/X is held (the clutch), Z jog
    /// (the chosen hand's thumbstick Y moves z only, X/Y/R locked) whenever A/X is NOT held and the arm is not
    /// following, or Stopped (E-STOP, moving to start, tracking lost, or simply idle with the stick centred).</summary>
    public enum MaintControlMode { Stopped, Follow, ZJog }

    /// <summary>
    /// Maintenance mode (Meta Quest, passthrough): steer the MG400 by hand, in the real room.
    ///   CONNECT -> CHOOSE HAND -> MOVE TO START -> REAL-TIME CONTROL (clutch) + SUCTION TOGGLE
    /// There is no nozzle touch: the app does not know where the robot stands in the room, so nothing robot-related is
    /// drawn in the headset (the robot ghost exists in the Editor only). The arm moves on its own only in MOVE TO START,
    /// and only when the user presses "Move to start". Control is relative to the user's body: at every A/X press the
    /// fresh robot pose and the controller tip are anchored and the head yaw at that moment fixes the directions.
    /// The previous nozzle-point flow is archived in Assets/_Project/Legacy/Scripts/Teleop/MaintenanceFlow_NozzlePoint.cs.txt.
    /// The chosen hand does everything: its primary button (A right / X left) is the clutch, its trigger or grip
    /// toggles the suction, the secondary button of either hand (B / Y) is the E-STOP. The other hand only pokes buttons.
    /// Control is relative ("clutch"): while the button is held the arm copies the hand 1:1 from where both were when
    /// the button went down, through <see cref="AxisMap"/>. Release = the arm stops. All limits are enforced by the
    /// server (RobotControl/robot_server.py), this app only shows them.
    /// </summary>
    [DefaultExecutionOrder(50)]
    public class MaintenanceFlow : MonoBehaviour
    {
        // ---- JSON shapes (JsonUtility) ----------------------------------------------------------------------
        [Serializable] private class SpeedInfo { public int setup, live, orders, setup_cap, live_cap; }
        [Serializable] private class ConfigMsg { public float table_z, safe_z, hover_z, z_low; public float[] start_pose; public string mode, version, requestId; public float zjog_deadzone = 0.2f, zjog_max_speed_mm_s = 30f; public float rjog_deadzone = 0.2f, rjog_max_speed_deg_s = 20f, rjog_r_min_deg = -90f, rjog_r_max_deg = 90f; public SpeedInfo speed; }
        [Serializable] private class ZjogStateMsg { public bool zjogging; public float z; public string mode, reason; }
        [Serializable] private class PoseMsg { public float x, y, z, r; public int mode, age_ms = -1; public bool moving, grip, following; public string requestId; }
        [Serializable] private class EStopStateMsg { public bool active; public string source; }
        [Serializable] private class TeleopStateMsg { public bool following, clamped; public float x, y, z; public string reason; }
        [Serializable] private class GripStateMsg { public bool on; public string requestId; }
        [Serializable] private class ErrorMsg { public string cmd, reason, requestId; }
        [Serializable] private class MoveToStartMsg { public float x, y, z, r; public bool at_start; public string requestId; }

        /// <summary>Every hand-built outgoing float goes through this: fixed decimals, InvariantCulture always
        /// (a Thai/other locale that writes "," for the decimal point would otherwise break every JSON number).
        /// Used instead of composite-format placeholders ("{0:F2}") so a single shared path is tested once by
        /// <see cref="MaintenanceJsonSelfTest"/> rather than re-checking every call site by eye.</summary>
        public static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        /// <summary>Builds the exact "teleop" message HandleClutch sends. Internal + static so the Editor self-test
        /// can call it directly with sample values (including negative and zero) without touching network state.</summary>
        public static string BuildTeleopJson(int seq, float x, float y, float z) =>
            "{\"type\":\"teleop\",\"seq\":" + seq + ",\"enable\":true,\"x\":" + F(x) + ",\"y\":" + F(y) + ",\"z\":" + F(z) + ",\"mode\":\"live\"}";

        /// <summary>Builds the exact "zjog" message HandleZjog sends. vr (deg/s) = the r jog from thumbstick X of
        /// either controller; it rides on the same message (same 10 Hz stream, watchdog and server checks).</summary>
        public static string BuildZjogJson(int seq, float vz, float vr = 0f) =>
            "{\"type\":\"zjog\",\"seq\":" + seq + ",\"vz\":" + F(vz) + ",\"vr\":" + F(vr) + "}";

        // ---- test hooks (Play Mode tests drive the flow with these; null = real input) -----------------------
        public static Func<bool> PrimaryOverride, SuctionOverride, EStopOverride;
        public static Func<Vector3> TipOverride;      // controller tip, world space
        public static Func<bool> TrackedOverride;     // false = the controller lost tracking
        public static Func<bool> RayOverUiOverride;   // true = the chosen hand's ray points at a panel

        public static MaintenanceFlow Instance { get; private set; }

        // ---- public state (panel, tests) --------------------------------------------------------------------
        public MaintStep Step { get; private set; } = MaintStep.Connect;
        public MaintHand Hand { get; private set; } = MaintHand.None;
        public AxisMap Map { get; private set; } = AxisMap.Default;
        public bool EStopActive { get; private set; }
        public bool Clamped { get; private set; }
        public bool Following { get; private set; }
        public bool Zjogging { get; private set; }
        /// <summary>The r jog speed (deg/s) last sent with zjog: + = stick left, - = stick right, 0 = r holds.</summary>
        public float JogVr { get; private set; }
        public float RjogMinDeg => rjogMinDeg;
        public float RjogMaxDeg => rjogMaxDeg;
        public MaintControlMode Mode => Zjogging ? MaintControlMode.ZJog : Following ? MaintControlMode.Follow : MaintControlMode.Stopped;
        public bool SuctionOn { get; private set; }
        public Vector3 RobotPoseMm => robotPose;
        public Vector3 TargetMm => targetRobot;
        public string Message => statusText != null ? statusText.text : string.Empty;
        public string Title => titleText != null ? titleText.text : string.Empty;

        /// <summary>The last teleop_state / grip_state / cmd_error the server sent, for the panel and for tests
        /// ("nothing happens" diagnosis: if this never changes, no reply is coming back at all).</summary>
        public string LastReply { get; private set; } = "(no reply yet)";

        /// <summary>"sim" / "armed" / "fake" / "dry-run" from the server's config (shown on the panel).</summary>
        public string ServerMode { get; private set; } = "?";

        /// <summary>Maintenance boundary from get_config: the 15 mm inset the server clamps into, and the taught one.</summary>
        public List<Vector2> BoundaryInset { get; private set; }
        public List<Vector2> BoundaryRaw { get; private set; }
        /// <summary>Keep-out ring around the robot body (margin-adjusted and raw taught) - the arm must stay OUTSIDE.</summary>
        public List<Vector2> KeepoutInset { get; private set; }
        public List<Vector2> KeepoutRaw { get; private set; }
        public float TableZ => tableZ;
        public float SafeZ => safeZ;

        /// <summary>maintenance.start_pose from the server's config (mm) and its r (deg).</summary>
        public bool HaveStartPose { get; private set; }
        public Vector3 StartPoseMm { get; private set; }
        public float StartR { get; private set; }
        public float RobotR => robotR;

        // for the Editor robot ghost
        public float ClutchYaw => pressYaw;
        public bool ClutchActive => clutchHeld;
        public Vector3 ClutchHandStartTracking => handStart;
        public Vector3 ClutchRobotStartMm => robotStart;
        public Transform TrackingSpace => tracking;
        public bool PrimaryDown => clutchGate.Down;

        // ---- robot facts -------------------------------------------------------------------------------------
        private float tableZ = -19.6f, safeZ = 160f;
        private float zjogDeadzone = 0.2f, zjogMaxSpeedMmS = 30f;
        private float rjogDeadzone = 0.2f, rjogMaxSpeedDegS = 20f, rjogMinDeg = -90f, rjogMaxDeg = 90f;
        private bool haveConfig;

        /// <summary>Part 3: current live-teleop speed %, as last reported by the server (the server is the final
        /// authority - the +/- buttons ask for a new value, clamped to LiveSpeedCapPercent, and wait for the
        /// server's own "config" broadcast to confirm it before the display changes).</summary>
        public int LiveSpeedPercent { get; private set; } = 60;
        public int LiveSpeedCapPercent { get; private set; } = 80;

        // ---- link + pose --------------------------------------------------------------------------------------
        private RobotLink link;
        private Vector3 robotPose;
        private int poseAgeMs = -1;
        private float robotR;
        private bool havePose, poseMoving;
        private float poseTime = -99f;
        private bool wasConnected;
        private float nextConfigRequest;

        // ---- clutch (step 5) ----------------------------------------------------------------------------------
        private bool clutchHeld;
        private readonly ClutchGate clutchGate = new ClutchGate();
        private Vector3 handStart, robotStart;
        private float pressYaw;           // head yaw (degrees, tracking space) at the moment A/X was pressed
        private Vector3 targetRobot;
        private float nextTeleop;
        private int seq;
        private bool followSent;
        private float lostSince = -1f;

        // ---- z jog (Part A) -----------------------------------------------------------------------------------
        [NonSerialized] private InputAction leftStickAction, rightStickAction;
        private float nextZjog;
        private int zjogSeq;
        private bool zjogSent;
        public static Func<float> StickYOverride;   // test hook: the chosen hand's thumbstick Y, -1..1
        public static Func<float> StickXOverride;   // test hook: thumbstick X of either hand, -1..1 (right = +1)

        // ---- suction (steps 6/7) -------------------------------------------------------------------------------
        private readonly Debounce suctionDebounce = new Debounce(2f);   // minimum cooldown between suction toggles
        private bool suctionBusy;
        private string suctionId;

        // ---- move to start ---------------------------------------------------------------------------------------
        public bool MovingToStart { get; private set; }
        public StartPhase StartState { get; private set; } = StartPhase.Idle;
        /// <summary>The arm is at the start position right now (fresh pose, still, safe_z, inside the inset boundary).</summary>
        /// <summary>The streamed pose is recent: received within 0.3 s and read by the server less than 200 ms before
        /// it was sent (age_ms; -1 = an old server without age_ms, accepted).</summary>
        private bool PoseFresh => havePose && Time.unscaledTime - poseTime < 0.3f && poseAgeMs <= 200;

        public bool AtStartNow => HaveStartPose && PoseFresh && !poseMoving && StartPosition.Near(robotPose, robotR, StartPoseMm, StartR);
        private string moveToStartId;
        private float startDoneTime = -1f;
        private string startButtonsKey;

        // ---- inputs --------------------------------------------------------------------------------------------
        // leftPrimaryAction/rightPrimaryAction are per-hand (not rebuilt on hand change, unlike suctionAction):
        // PrimaryHeld() reads whichever matches the chosen Hand, and each ray's own uiPressInput is rebound to its
        // OWN hand's action (see RebindUiPress) so a controller's A/X clicks UI only through ITS OWN ray.
        // leftUiClickAction/rightUiClickAction are separate CLONES of the same binding, used ONLY by the ray's
        // uiPressInput - never shared with leftPrimaryAction/rightPrimaryAction: anything XRI does to the ray's own
        // readers (enable/disable) can never touch the action PrimaryHeld() reads. The ray is never disabled by this
        // flow any more (that was the "one teleop, then enable:false" bug); a UI click cannot start the follow
        // because ClutchGate ignores a press that started over a panel.
        // [NonSerialized]: InputAction is a [Serializable] class, and Unity's Editor serializer filled these fields with
        // EMPTY actions (no name, 0 bindings) before Start, so "if (leftPrimaryAction == null)" skipped building them
        // and the real A/X button never reached the clutch (found by the Play Mode self-test). Built once, by flag.
        [NonSerialized] private InputAction leftPrimaryAction, rightPrimaryAction, leftUiClickAction, rightUiClickAction, suctionAction, estopAction;
        [NonSerialized] private bool primaryActionsBuilt;
        private bool estopEdge;
        private Transform leftAnchorT, rightAnchorT, leftTip, rightTip;
        private NearFarInteractor leftRay, rightRay;
        private bool leftRayOverUi, rightRayOverUi;
        private bool leftRayUiRebound, rightRayUiRebound;
        private float nextFindParts;
        private Transform tracking;

        // ---- UI -------------------------------------------------------------------------------------------------
        private RectTransform panel, bannerRoot, badgeRoot;
        private TMP_Text titleText, bodyText, statusText;
        private readonly Button[] buttons = new Button[3];
        private readonly TMP_Text[] buttonTexts = new TMP_Text[3];
        private readonly Action[] actions = new Action[3];
        private Button exitButton, backButton, estopButton;
        private TMP_InputField addressInput;
        private bool addressInit;
        private float panelYaw;
        private bool panelYawInit;
        private float noticeUntil;

        // =========================================================================================================
        // Lifecycle
        // =========================================================================================================

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Instance = null;
            PrimaryOverride = SuctionOverride = EStopOverride = TrackedOverride = RayOverUiOverride = null;
            TipOverride = null;
            StickYOverride = null;
            StickXOverride = null;
        }

        private void Awake() => Instance = this;

        private static void Safe(Action step)
        {
            try { step(); }
            catch (Exception exception) { Debug.LogException(exception); }
        }

        private void Start()
        {
            Debug.Log("[Maintenance] " + BuildStamp.Text);
            Hand = MaintPrefs.Hand;
            Map = MaintPrefs.Map;
            Safe(FindParts);
            Safe(BuildPanel);
            Safe(BuildBanner);
            Safe(BuildBadge);
            Safe(RebuildActions);
            if (RobotLink.Instance != null) Attach();
            Step = MaintStep.Connect;
            Refresh();
#if UNITY_EDITOR
            if (GetComponent<MaintenanceEditorOverlay>() == null) gameObject.AddComponent<MaintenanceEditorOverlay>();
            if (UnityEditor.SessionState.GetBool("GemStore.SelfTest", false))
            {
                UnityEditor.SessionState.SetBool("GemStore.SelfTest", false);
                EditorTools.MaintenanceSelfTest.Begin();
            }
#endif
        }

        private bool quitting;

        private void OnApplicationQuit() => quitting = true;

        private void OnDestroy()
        {
            StopFollow("scene closed");
            Detach();
            DisposeActions();
            if (Instance == this) Instance = null;
            // while the app (or Play Mode) is shutting down Unity destroys everything itself; destroying our canvases
            // here as well makes XRI's TrackedDeviceGraphicRaycaster throw in its own OnDisable
            if (quitting) return;
            foreach (GameObject go in new[] { panel != null ? panel.gameObject : null,
                                              bannerRoot != null ? bannerRoot.gameObject : null,
                                              badgeRoot != null ? badgeRoot.gameObject : null })
            {
                if (go != null) Destroy(go);
            }
        }

        private void OnApplicationFocus(bool focused)
        {
            if (!focused) StopFollow("the app lost focus");
        }

        private void OnApplicationPause(bool paused)
        {
            if (paused) StopFollow("the app was paused");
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

        // =========================================================================================================
        // Input
        // =========================================================================================================

        private static InputAction MakeAction(string name, params string[] bindings)
        {
            var action = new InputAction(name, InputActionType.Button);
            foreach (string b in bindings) action.AddBinding(b);
            return action;
        }

        /// <summary>leftPrimaryAction/rightPrimaryAction are built once (not hand-dependent) and live for the whole
        /// scene, since each ray's uiPressInput is bound to its own one. suctionAction/estopAction depend on the
        /// chosen hand (suction) or not at all (E-STOP, both hands already), so they alone are rebuilt here.</summary>
        private void RebuildActions()
        {
            if (!primaryActionsBuilt)
            {
                primaryActionsBuilt = true;
                leftPrimaryAction = MakeAction("MaintPrimaryLeft", "<XRController>{LeftHand}/primaryButton", "<Keyboard>/n");
                rightPrimaryAction = MakeAction("MaintPrimaryRight", "<XRController>{RightHand}/primaryButton", "<Keyboard>/n");
                leftPrimaryAction.Enable();
                rightPrimaryAction.Enable();

                // separate clones for the rays' uiPressInput - never the same instance as leftPrimaryAction/
                // rightPrimaryAction, so XRI enabling/disabling the ray's own button readers can't touch the
                // action PrimaryHeld() reads for the clutch.
                leftUiClickAction = MakeAction("MaintUiClickLeft", "<XRController>{LeftHand}/primaryButton", "<Keyboard>/n");
                rightUiClickAction = MakeAction("MaintUiClickRight", "<XRController>{RightHand}/primaryButton", "<Keyboard>/n");
                leftUiClickAction.Enable();
                rightUiClickAction.Enable();

                leftStickAction = new InputAction("MaintStickLeft", InputActionType.Value, expectedControlType: "Vector2");
                leftStickAction.AddBinding("<XRController>{LeftHand}/primary2DAxis");
                rightStickAction = new InputAction("MaintStickRight", InputActionType.Value, expectedControlType: "Vector2");
                rightStickAction.AddBinding("<XRController>{RightHand}/primary2DAxis");
                leftStickAction.Enable();
                rightStickAction.Enable();
            }

            DisposeHandActions();
            string side = Hand == MaintHand.Left ? "LeftHand" : "RightHand";
            suctionAction = MakeAction("MaintSuction", "<XRController>{" + side + "}/triggerPressed", "<XRController>{" + side + "}/gripPressed", "<Keyboard>/g");
            estopAction = MakeAction("MaintEStop", "<XRController>{RightHand}/secondaryButton", "<XRController>{LeftHand}/secondaryButton", "<Keyboard>/b");
            estopAction.performed += OnEStopPerformed;
            suctionAction.Enable();
            estopAction.Enable();
        }

        private void OnEStopPerformed(InputAction.CallbackContext _) => estopEdge = true;

        private void DisposeHandActions()
        {
            if (estopAction != null) estopAction.performed -= OnEStopPerformed;
            foreach (InputAction a in new[] { suctionAction, estopAction })
            {
                if (a == null) continue;
                a.Disable();
                a.Dispose();
            }

            suctionAction = estopAction = null;
        }

        private void DisposeActions()
        {
            DisposeHandActions();
            foreach (InputAction a in new[] { leftPrimaryAction, rightPrimaryAction, leftUiClickAction, rightUiClickAction, leftStickAction, rightStickAction })
            {
                if (a == null) continue;
                a.Disable();
                a.Dispose();
            }

            leftPrimaryAction = rightPrimaryAction = leftUiClickAction = rightUiClickAction = null;
            leftStickAction = rightStickAction = null;
            primaryActionsBuilt = false;
        }

        /// <summary>The chosen hand's A / X. Read from TWO independent sources and OR-ed: the Input System action
        /// (also fed by the XR Interaction Simulator and the N key in the Editor) and the raw XR device button
        /// (UnityEngine.XR, the OpenXR controller itself). Neither depends on the ray being enabled, so nothing the
        /// UI does can make a held button read "up". (The old code disabled the ray while the clutch was held.)</summary>
        /// <summary>Diagnosis line for the A/X input (Editor debug panel, logcat on a "button does nothing" report).</summary>
        public string PrimaryInputDebug()
        {
            InputAction a = Hand == MaintHand.Left ? leftPrimaryAction : rightPrimaryAction;
            UnityEngine.XR.InputDevice device = HandDevice();
            bool raw = device.isValid && device.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primaryButton, out bool pressed) && pressed;
            return "action " + (a == null ? "null" : (a.enabled ? "enabled" : "DISABLED") + " pressed=" + a.IsPressed() + " controls=" + a.controls.Count)
                   + "; xr device " + (device.isValid ? device.name + " pressed=" + raw : "none") + "; override " + (PrimaryOverride != null);
        }

        private int primaryReenabled;

        /// <summary>Something outside this flow can disable our standalone InputActions (seen in Play Mode: the A/X
        /// action read DISABLED with 0 controls, so holding A did nothing). Re-enable every frame and say so once.</summary>
        private void KeepActionsEnabled()
        {
            InputAction[] all = { leftPrimaryAction, rightPrimaryAction, leftUiClickAction, rightUiClickAction, suctionAction, estopAction, leftStickAction, rightStickAction };
            string[] names = { "leftPrimary", "rightPrimary", "leftUiClick", "rightUiClick", "suction", "estop", "leftStick", "rightStick" };
            for (int i = 0; i < all.Length; i++)
            {
                InputAction a = all[i];
                if (a == null || a.enabled) continue;
                if (primaryReenabled++ < 8)
                    Debug.LogWarning("[Maintenance] input action " + names[i] + " ('" + a.name + "', " + a.bindings.Count + " bindings) was DISABLED by something else (frame "
                                     + Time.frameCount + ", step " + Step + ") - re-enabling");
                a.Enable();
            }
        }

        private bool PrimaryHeld()
        {
            if (PrimaryOverride != null) return PrimaryOverride();
            InputAction a = Hand == MaintHand.Left ? leftPrimaryAction : rightPrimaryAction;
            bool action = a != null && a.IsPressed();
            UnityEngine.XR.InputDevice device = HandDevice();
            bool raw = device.isValid && device.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primaryButton, out bool pressed) && pressed;
            return action || raw;
        }

        /// <summary>Is the chosen hand's own ray currently hovering a Maintenance panel? Used to keep a press that
        /// started on UI from also starting the clutch, and to stop a press over UI from toggling suction.</summary>
        private bool ChosenRayOverUi() => RayOverUiOverride != null ? RayOverUiOverride() : Hand == MaintHand.Left ? leftRayOverUi : rightRayOverUi;

        /// <summary>Rebinds a ray's UI click away from its (XRI-default) select/trigger input to the given hand's
        /// own primary button (A right / X left), so clicking a panel never also fires the trigger/grip suction
        /// toggle. Poking (XRPokeInteractor) is untouched: it clicks UI by physical touch, not by this input.</summary>
        private static void RebindUiPress(NearFarInteractor ray, InputAction primary)
        {
            var reader = new XRInputButtonReader("MaintUIPress", null, false, XRInputButtonReader.InputSourceMode.InputAction);
            reader.inputActionPerformed = primary;
            reader.inputActionValue = primary;
            reader.EnableDirectActionIfModeUsed();
            ray.uiPressInput = reader;
        }

        private bool SuctionHeld() => SuctionOverride != null ? SuctionOverride() : suctionAction != null && suctionAction.IsPressed();

        /// <summary>A controller's thumbstick, -1..1 per axis: the InputAction first, the raw XR device axis as fallback.</summary>
        private Vector2 ReadStick(MaintHand hand)
        {
            InputAction a = hand == MaintHand.Left ? leftStickAction : rightStickAction;
            Vector2 v = a != null ? a.ReadValue<Vector2>() : Vector2.zero;
            if (v.sqrMagnitude < 1e-4f)
            {
                UnityEngine.XR.InputDevice device = InputDevices.GetDeviceAtXRNode(hand == MaintHand.Left ? XRNode.LeftHand : XRNode.RightHand);
                if (device.isValid && device.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primary2DAxis, out Vector2 raw)) v = raw;
            }

            return v;
        }

        /// <summary>The chosen hand's thumbstick Y, -1..1 (up = +1). Device axis first; Up/Down arrow keys as an
        /// Editor fallback. Dominant axis: a push that is mostly sideways is an r jog (<see cref="StickX"/>), never
        /// also a z jog. Dead zone / scaling to mm/s happens in <see cref="ZjogFromStick"/>; the server re-caps it.</summary>
        private float StickY()
        {
            if (StickYOverride != null) return StickYOverride();
            Vector2 v = ReadStick(Hand);
            if (Mathf.Abs(v.x) > Mathf.Abs(v.y)) v.y = 0f;

            if (Mathf.Abs(v.y) < 0.01f && Keyboard.current != null)
            {
                if (Keyboard.current.upArrowKey.isPressed) v.y = 1f;
                else if (Keyboard.current.downArrowKey.isPressed) v.y = -1f;
            }

            return Mathf.Clamp(v.y, -1f, 1f);
        }

        /// <summary>Thumbstick X of EITHER controller, -1..1 (right = +1): whichever hand pushes further sideways wins.
        /// Only a mostly-sideways push counts (dominant axis, so a z jog never also rotates). Left/Right arrow keys
        /// as an Editor fallback. Hand tracking has no stick: then this stays 0 and r simply does not jog.</summary>
        private float StickX()
        {
            if (StickXOverride != null) return StickXOverride();
            float best = 0f;
            foreach (MaintHand h in new[] { MaintHand.Left, MaintHand.Right })
            {
                Vector2 v = ReadStick(h);
                if (Mathf.Abs(v.x) > Mathf.Abs(v.y) && Mathf.Abs(v.x) > Mathf.Abs(best)) best = v.x;
            }

            if (Mathf.Abs(best) < 0.01f && Keyboard.current != null)
            {
                if (Keyboard.current.rightArrowKey.isPressed) best = 1f;
                else if (Keyboard.current.leftArrowKey.isPressed) best = -1f;
            }

            return Mathf.Clamp(best, -1f, 1f);
        }

        /// <summary>Is the chosen controller tracked? Lost tracking stops the arm (0.5 s watchdog).</summary>
        private bool HandTracked()
        {
            if (TrackedOverride != null) return TrackedOverride();
            UnityEngine.XR.InputDevice device = HandDevice();
            if (!device.isValid) return Application.isEditor;   // Editor without a headset: do not fight the simulator
            return device.TryGetFeatureValue(UnityEngine.XR.CommonUsages.isTracked, out bool tracked) && tracked;
        }

        private UnityEngine.XR.InputDevice HandDevice() =>
            InputDevices.GetDeviceAtXRNode(Hand == MaintHand.Left ? XRNode.LeftHand : XRNode.RightHand);

        private void Pulse(float amplitude = 0.4f, float duration = 0.08f)
        {
            UnityEngine.XR.InputDevice device = HandDevice();
            if (device.isValid && device.TryGetHapticCapabilities(out HapticCapabilities caps) && caps.supportsImpulse)
                device.SendHapticImpulse(0u, amplitude, duration);
        }

        private Transform HandAnchorTransform => Hand == MaintHand.Left ? leftAnchorT : rightAnchorT;

        private Transform HandTipTransform => Hand == MaintHand.Left ? leftTip : rightTip;

        /// <summary>Controller tip in world space: the poke point plus the saved forward offset.</summary>
        public Vector3 TipWorld()
        {
            if (TipOverride != null) return TipOverride();
            Transform t = HandTipTransform;
            if (t != null) return t.TransformPoint(new Vector3(0f, 0f, MaintPrefs.TipForwardMm * 0.001f));
            Camera cam = Camera.main;
            return cam != null ? cam.transform.position + cam.transform.forward * 0.4f : Vector3.zero;
        }

        private Vector3 ToTracking(Vector3 world) => tracking != null ? tracking.InverseTransformPoint(world) : world;

        private Vector3 ToWorld(Vector3 local) => tracking != null ? tracking.TransformPoint(local) : local;

        private float HeadYaw()
        {
            Camera cam = Camera.main;
            if (cam == null) return 0f;
            Vector3 f = tracking != null ? tracking.InverseTransformDirection(cam.transform.forward) : cam.transform.forward;
            return Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
        }

        private void FindParts()
        {
            if (tracking == null)
            {
                Camera cam = Camera.main;
                if (cam != null) tracking = cam.transform.parent != null ? cam.transform.parent : cam.transform;
            }

            if ((leftTip != null && rightTip != null && leftRay != null && rightRay != null && leftRayUiRebound && rightRayUiRebound)
                || Time.unscaledTime < nextFindParts) return;
            nextFindParts = Time.unscaledTime + 1f;
            foreach (NearFarInteractor nf in FindObjectsByType<NearFarInteractor>(FindObjectsInactive.Include))
            {
                string parent = nf.transform.parent != null ? nf.transform.parent.name : string.Empty;
                if (parent.StartsWith("Right")) { rightRay = nf; rightAnchorT = nf.transform.parent; }
                else if (parent.StartsWith("Left")) { leftRay = nf; leftAnchorT = nf.transform.parent; }
            }

            if (!rightRayUiRebound && rightRay != null && rightUiClickAction != null)
            {
                RebindUiPress(rightRay, rightUiClickAction);
                rightRay.uiHoverEntered.AddListener(_ => rightRayOverUi = true);
                rightRay.uiHoverExited.AddListener(_ => rightRayOverUi = false);
                rightRayUiRebound = true;
            }

            if (!leftRayUiRebound && leftRay != null && leftUiClickAction != null)
            {
                RebindUiPress(leftRay, leftUiClickAction);
                leftRay.uiHoverEntered.AddListener(_ => leftRayOverUi = true);
                leftRay.uiHoverExited.AddListener(_ => leftRayOverUi = false);
                leftRayUiRebound = true;
            }

            foreach (XRPokeInteractor poke in FindObjectsByType<XRPokeInteractor>(FindObjectsInactive.Include))
            {
                string parent = poke.transform.parent != null ? poke.transform.parent.name : string.Empty;
                Transform point = poke.attachTransform != null ? poke.attachTransform : poke.transform;
                if (parent.StartsWith("Right")) rightTip = point;
                else if (parent.StartsWith("Left")) leftTip = point;
            }

            if (rightTip == null) rightTip = rightAnchorT;
            if (leftTip == null) leftTip = leftAnchorT;
        }

        // =========================================================================================================
        // Link messages
        // =========================================================================================================

        private void HandleConnection(bool up)
        {
            if (up)
            {
                nextConfigRequest = 0f;
                return;
            }

            followSent = false;
            Following = false;
            Clamped = false;
            zjogSent = false;
            Zjogging = false;    // not StopZjog(): the link is already down, nothing to send
            haveConfig = false;
            suctionBusy = false;   // a reply in flight when the link drops would otherwise never clear and lock out every later suction press
            MovingToStart = false;
            // after a reconnect the flow goes Connect -> MOVE TO START (AfterConnect): the arm position is unknown
            StartState = StartPhase.Idle;
            if (Step != MaintStep.Connect)
            {
                Step = MaintStep.Connect;
                Refresh();
                SetNotice("The link to the robot dropped.", FlowUi.ErrorRed, 6f);
            }
        }

        private void HandleMessage(string type, string json)
        {
            switch (type)
            {
                case "config": OnConfig(json); break;
                case "robot_pose": OnPose(json); break;
                case "teleop_state": OnTeleopState(json); break;
                case "grip_state": OnGripState(json); break;
                case "cmd_error": OnCmdError(json); break;
                case "zjog_state": OnZjogState(json); break;
                case "move_to_start_done": OnMoveToStartDone(json); break;
                case "estop_state": OnEStopState(json); break;
            }
        }

        private void OnConfig(string json)
        {
            ConfigMsg c = JsonUtility.FromJson<ConfigMsg>(json);
            if (c == null) return;
            tableZ = c.table_z;
            safeZ = c.safe_z;
            zjogDeadzone = c.zjog_deadzone;
            zjogMaxSpeedMmS = c.zjog_max_speed_mm_s;
            rjogDeadzone = c.rjog_deadzone;
            rjogMaxSpeedDegS = c.rjog_max_speed_deg_s;
            rjogMinDeg = c.rjog_r_min_deg;
            rjogMaxDeg = c.rjog_r_max_deg;
            if (c.speed != null)
            {
                LiveSpeedPercent = c.speed.live;
                LiveSpeedCapPercent = c.speed.live_cap;
            }

            ServerMode = string.IsNullOrEmpty(c.mode) ? "?" : c.mode;
            BoundaryInset = PolygonAfter(json, "\"boundary\"");
            BoundaryRaw = PolygonAfter(json, "\"boundary_raw\"");
            KeepoutInset = PolygonAfter(json, "\"keepout\"");
            KeepoutRaw = PolygonAfter(json, "\"keepout_raw\"");
            HaveStartPose = c.start_pose != null && c.start_pose.Length == 4;
            if (HaveStartPose)
            {
                StartPoseMm = new Vector3(c.start_pose[0], c.start_pose[1], c.start_pose[2]);
                StartR = c.start_pose[3];
            }

            haveConfig = true;
            Debug.Log("[Maintenance] <- config: server " + c.version + ", mode " + ServerMode + ", safe_z " + safeZ + ", table_z " + tableZ
                      + ", boundary " + (BoundaryInset != null ? BoundaryInset.Count + " points" : "missing")
                      + ", start pose " + (HaveStartPose ? StartPoseMm.ToString("F1") + " r " + StartR.ToString("F2", CultureInfo.InvariantCulture) : "MISSING"));
            if (Step == MaintStep.Connect) AfterConnect();
        }

        /// <summary>{"key":{"shape":"polygon","points":[[x,y],...]}} -> points, or null.</summary>
        private static List<Vector2> PolygonAfter(string json, string quotedKey)
        {
            int at = json.IndexOf(quotedKey, StringComparison.Ordinal);
            return at < 0 ? null : MiniJson.Pairs(json.Substring(at + quotedKey.Length), "points");
        }

        private void AfterConnect()
        {
            Step = Hand == MaintHand.None ? MaintStep.Hand : MaintStep.MoveToStart;
            StartState = StartPhase.Idle;
            if (Hand != MaintHand.None) RebuildActions();
            Refresh();
        }

        private void OnPose(string json)
        {
            PoseMsg p = JsonUtility.FromJson<PoseMsg>(json);
            if (p == null) return;
            robotPose = new Vector3(p.x, p.y, p.z);
            robotR = p.r;
            poseAgeMs = p.age_ms;
            poseMoving = p.moving;
            poseTime = Time.unscaledTime;
            havePose = true;
            if (!suctionBusy) SuctionOn = p.grip;
        }

        private void OnTeleopState(string json)
        {
            TeleopStateMsg s = JsonUtility.FromJson<TeleopStateMsg>(json);
            if (s == null) return;
            Clamped = s.clamped;
            LastReply = "teleop_state: following=" + s.following + " clamped=" + s.clamped + (string.IsNullOrEmpty(s.reason) ? string.Empty : " (" + s.reason + ")");
            Debug.Log("[Maintenance] <- " + LastReply);
        }

        private void OnZjogState(string json)
        {
            ZjogStateMsg s = JsonUtility.FromJson<ZjogStateMsg>(json);
            if (s == null) return;
            Zjogging = s.zjogging;
            LastReply = "zjog_state: zjogging=" + s.zjogging + (string.IsNullOrEmpty(s.reason) ? string.Empty : " (" + s.reason + ")");
            Debug.Log("[Maintenance] <- " + LastReply);
            if (!string.IsNullOrEmpty(s.reason) && s.reason.StartsWith("Limit reached")) SetNotice(s.reason, FlowUi.Amber, 1f);
        }

        private void OnGripState(string json)
        {
            GripStateMsg g = JsonUtility.FromJson<GripStateMsg>(json);
            if (g == null) return;
            suctionBusy = false;
            SuctionOn = g.on;
            LastReply = "grip_state: on=" + g.on;
            Debug.Log("[Maintenance] <- " + LastReply);
            SetNotice(g.on ? "Suction ON" : "Released", g.on ? FlowUi.Gold : FlowUi.Soft, 2f);
            Pulse();
        }

        private void OnCmdError(string json)
        {
            ErrorMsg e = JsonUtility.FromJson<ErrorMsg>(json);
            if (e == null) return;
            string reason = string.IsNullOrEmpty(e.reason) ? "command refused" : e.reason;
            if (e.cmd == "grip") suctionBusy = false;
            if (e.cmd == "zjog") StopZjog();
            if (e.cmd == "move_to_start")
            {
                MovingToStart = false;
                if (StartState != StartPhase.Arrived) StartState = StartPhase.Idle;
            }
            LastReply = "cmd_error: " + e.cmd + " refused (" + reason + ")";
            Debug.LogWarning("[Maintenance] <- " + LastReply);
            SetNotice(reason, FlowUi.ErrorRed, 5f);
        }

        private void OnEStopState(string json)
        {
            EStopStateMsg e = JsonUtility.FromJson<EStopStateMsg>(json);
            if (e == null) return;
            LastReply = "estop_state: active=" + e.active + " (" + e.source + ")";
            Debug.Log("[Maintenance] <- " + LastReply);
            if (e.active && !EStopActive)
            {
                // the server latched an E-STOP we did not send (Ctrl+C on the PC, another client): show it here too
                StopFollow("E-STOP on the server");
                EStopActive = true;
                MovingToStart = false;
                clutchGate.RequireRepress();
                if (Step == MaintStep.MoveToStart || Step == MaintStep.Control) BackToStartStep();
                Refresh();
            }
        }

        private void OnMoveToStartDone(string json)
        {
            MoveToStartMsg d = JsonUtility.FromJson<MoveToStartMsg>(json);
            MovingToStart = false;
            LastReply = d != null ? "move_to_start_done: x=" + d.x + " y=" + d.y + " z=" + d.z + " r=" + d.r + " at_start=" + d.at_start : "move_to_start_done";
            Debug.Log("[Maintenance] <- " + LastReply);
            if (Step == MaintStep.MoveToStart)
            {
                // not "Arrived" yet: that needs a pose received AFTER this reply showing the arm stopped at the start pose
                StartState = StartPhase.Verifying;
                startDoneTime = Time.unscaledTime;
                SetNotice("The server reports done. Checking the arm position...", FlowUi.Soft, 2f);
            }
            else
            {
                SetNotice("Arrived at the start position.", FlowUi.Good, 3f);
            }
        }

        // =========================================================================================================
        // Update
        // =========================================================================================================

        private void Update()
        {
            Safe(FindParts);
            Safe(KeepActionsEnabled);
            if (link == null && RobotLink.Instance != null) Attach();
            bool connected = link != null && link.IsConnected;
            if (connected != wasConnected) { wasConnected = connected; Refresh(); }

            if (estopEdge || (EStopOverride != null && EStopOverride()))
            {
                estopEdge = false;
                EStopOverride = null;
                EStop();
            }

            switch (Step)
            {
                case MaintStep.Connect: UpdateConnect(connected); break;
                case MaintStep.Hand: SetStatus("Pick the hand that will steer the arm.", FlowUi.Soft); break;
                case MaintStep.MoveToStart: UpdateMoveToStart(connected); break;
                case MaintStep.Control: UpdateControl(connected); break;
            }

            UpdateAnchors();
        }

        // ---- 2 CONNECT ------------------------------------------------------------------------------------------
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
                SetBody("Not connected.\nType the PC address and press Retry.");
                if (Time.unscaledTime >= noticeUntil) SetStatus("Last error: " + err + "  (attempt " + link.Attempts + ")", FlowUi.Soft);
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
                SetNotice("Use the form 192.168.1.20:5005", FlowUi.ErrorRed);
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

        // ---- 3 HAND ---------------------------------------------------------------------------------------------
        public void ChooseHand(MaintHand hand)
        {
            Hand = hand;
            MaintPrefs.Hand = hand;
            RebuildActions();
            Step = MaintStep.MoveToStart;
            StartState = StartPhase.Idle;
            Refresh();
        }

        public void ChangeHand()
        {
            StopFollow("changing hand");
            StartState = StartPhase.Idle;
            Step = MaintStep.Hand;
            Refresh();
        }

        private string HandName => Hand == MaintHand.Left ? "left" : "right";

        private string PrimaryName => Hand == MaintHand.Left ? "X" : "A";

        private string EStopName => Hand == MaintHand.Left ? "Y" : "B";

        // ---- 3 MOVE TO START ------------------------------------------------------------------------------------
        // The arm goes to the FIXED start pose of robot_config.json (maintenance.start_pose): lift straight up to safe_z
        // at the current x,y, across at safe_z, then the start z and r (all decided by the server). "Arrived" only when
        // the server reported move_to_start_done AND a pose received after that reply is fresh, still and within 1 mm of
        // the start pose. "Skip" only when that is already true.
        private void UpdateMoveToStart(bool connected)
        {
            if (!connected || EStopActive) return;
            float now = Time.unscaledTime;
            bool atStart = AtStartNow;
            if (StartState == StartPhase.Verifying)
            {
                if (poseTime > startDoneTime && atStart)
                {
                    StartState = StartPhase.Arrived;
                    Debug.Log("[Maintenance] start pose verified: " + robotPose.ToString("F1") + " r " + robotR.ToString("F2", CultureInfo.InvariantCulture)
                              + " (pose age " + poseAgeMs + " ms)");
                    Pulse(0.5f, 0.1f);
                    SetNotice("Arrived.", FlowUi.Good, 2f);
                }
                else if (now - startDoneTime > 3f)
                {
                    StartState = StartPhase.Idle;
                    Debug.LogWarning("[Maintenance] move_to_start_done, but no fresh still pose at the start pose within 3 s (pose " + robotPose.ToString("F1") +
                                     " r " + robotR.ToString("F2", CultureInfo.InvariantCulture) + ", moving " + poseMoving + ", age " + poseAgeMs + " ms)");
                    SetNotice("The server said done, but the arm is not confirmed at the start pose. Press Move to start again.", FlowUi.ErrorRed, 6f);
                }
            }
            else if (StartState == StartPhase.Arrived && havePose && (poseMoving || !StartPosition.Near(robotPose, robotR, StartPoseMm, StartR)))
            {
                StartState = StartPhase.Idle;   // something moved the arm away (another client, the pendant): go again
            }

            string where = havePose
                ? "x " + robotPose.x.ToString("F0", CultureInfo.InvariantCulture) + "   y " + robotPose.y.ToString("F0", CultureInfo.InvariantCulture)
                  + "   z " + robotPose.z.ToString("F0", CultureInfo.InvariantCulture) + " mm"
                : "no pose yet";
            string goal = HaveStartPose
                ? "start  x " + StartPoseMm.x.ToString("F0", CultureInfo.InvariantCulture) + "   y " + StartPoseMm.y.ToString("F0", CultureInfo.InvariantCulture)
                  + "   z " + StartPoseMm.z.ToString("F0", CultureInfo.InvariantCulture)
                : "<color=#FF6B5B>the server has no start pose</color>";
            string head = StartState == StartPhase.Arrived ? "<color=#5BD16E>Arrived</color> at the start position."
                : StartState == StartPhase.Moving ? "<color=#FFC733>Moving to start...</color>  Keep hands clear."
                : StartState == StartPhase.Verifying ? "<color=#FFC733>Checking the arm position...</color>"
                : "The arm will move to the start position.\nKeep hands clear.";
            SetBody(head + "\n<size=80%>" + where + "\n" + goal + "   <size=80%>server: " + ServerMode + "</size></size>");

            if (now >= noticeUntil)
            {
                string hint = StartState == StartPhase.Arrived ? "Press Start control."
                    : StartState == StartPhase.Idle ? (atStart ? "The arm is already at the start position: Skip, or Move to start." : "Press Move to start (point at it and press " + PrimaryName + ", or poke it).")
                    : EStopName + " = E-STOP.";
                SetStatus(hint, StartState == StartPhase.Arrived ? FlowUi.Good : FlowUi.Soft);
            }

            RenderStartButtons(atStart);
        }

        /// <summary>The three step buttons of MOVE TO START, rebuilt only when the phase or "already there" changes.</summary>
        private void RenderStartButtons(bool atStart)
        {
            string key = StartState + "|" + atStart;
            if (key == startButtonsKey) return;
            startButtonsKey = key;
            switch (StartState)
            {
                case StartPhase.Arrived:
                    SetButton(0, "Move to start", StartMoveToStart, FlowUi.Secondary);
                    SetButton(1, "Start control", GoToControl, FlowUi.Gold);
                    break;
                case StartPhase.Moving:
                case StartPhase.Verifying:
                    SetButton(0, "Moving...", StartMoveToStart, FlowUi.Secondary, false);
                    SetButton(1, string.Empty, null, FlowUi.Secondary);
                    break;
                default:
                    SetButton(0, "Move to start", StartMoveToStart, FlowUi.Gold);
                    SetButton(1, "Skip", atStart ? SkipStart : null, FlowUi.Secondary);
                    break;
            }

            SetButton(2, "Change hand", ChangeHand, FlowUi.Secondary, StartState != StartPhase.Moving && StartState != StartPhase.Verifying);
        }

        /// <summary>The "Move to start" button of the MOVE TO START step.</summary>
        public void StartMoveToStart()
        {
            if (Step != MaintStep.MoveToStart || MovingToStart || EStopActive) return;
            if (link == null || !link.IsConnected) { SetNotice("Not connected.", FlowUi.ErrorRed); return; }
            if (!HaveStartPose) { SetNotice("The server has no start pose (maintenance.start_pose in robot_config.json).", FlowUi.ErrorRed, 6f); return; }
            MoveToStart();
            StartState = StartPhase.Moving;
        }

        /// <summary>"Skip": only when a fresh pose shows the arm already stopped at the start pose (1 mm).</summary>
        public void SkipStart()
        {
            if (Step != MaintStep.MoveToStart || StartState == StartPhase.Moving || StartState == StartPhase.Verifying) return;
            if (!AtStartNow)
            {
                SetNotice("Skip is only possible when the arm is already at the start position.", FlowUi.ErrorRed);
                return;
            }

            Debug.Log("[Maintenance] move to start skipped: already at " + robotPose.ToString("F1"));
            StartState = StartPhase.Arrived;
            GoToControl();
        }

        /// <summary>MOVE TO START -> real-time control. The A/X press that clicked the button never starts the follow.</summary>
        public void GoToControl()
        {
            if (Step != MaintStep.MoveToStart || StartState != StartPhase.Arrived) return;
            clutchGate.Reset();
            clutchGate.Update(PrimaryHeld(), true, false, Time.unscaledTime);
            clutchGate.RequireRepress();
            suctionDebounce.Reset();
            Step = MaintStep.Control;
            Refresh();
            SetNotice("Point away from the panel and hold " + PrimaryName + " to move the arm.", FlowUi.Good, 4f);
        }

        /// <summary>Back to MOVE TO START (after an E-STOP, a link drop before control, or a hand change).</summary>
        public void BackToStartStep()
        {
            StopFollow("back to the start step");
            MovingToStart = false;
            StartState = StartPhase.Idle;
            Step = MaintStep.MoveToStart;
            Refresh();
        }

        // ---- 5 CONTROL (clutch) ---------------------------------------------------------------------------------
        private void UpdateControl(bool connected)
        {
            if (!connected) return;
            float now = Time.unscaledTime;
            bool tracked = HandTracked();
            if (!tracked) { if (lostSince < 0f) lostSince = now; }
            else lostSince = -1f;
            bool lostTooLong = lostSince >= 0f && now - lostSince > 0.5f;
            if (lostTooLong && followSent) StopFollow("the controller lost tracking");

            // ClutchGate: a press that STARTED on a panel (UI click) never starts the clutch; a release counts only
            // after 60 ms up; after a stop (E-STOP, lost tracking, mapping change) the button must be pressed anew
            bool blocked = EStopActive || lostTooLong || MovingToStart;
            bool held = clutchGate.Update(PrimaryHeld(), ChosenRayOverUi(), blocked, now);
            HandleZjog(held, tracked, blocked);
            if (clutchGate.Pressed)
            {
                Debug.Log("[Maintenance] " + PrimaryName + " pressed at t=" + now.ToString("F2", CultureInfo.InvariantCulture) +
                          (clutchGate.StartedOnUi ? " (ray over panel: UI click, will not start the follow)" : string.Empty) +
                          (blocked ? " (blocked: " + (EStopActive ? "E-STOP" : MovingToStart ? "moving to start" : "tracking lost") + ")" : string.Empty));
                if (clutchGate.StartedOnUi) SetStopReason("that press was a panel click - press " + PrimaryName + " again off any panel to move the arm");
                if (MovingToStart) SetNotice("Wait: the arm is moving to the start position.", FlowUi.Amber, 2f);
            }

            if (clutchGate.Released)
                Debug.Log("[Maintenance] " + PrimaryName + " released at t=" + now.ToString("F2", CultureInfo.InvariantCulture));

            HandleClutch(held, tracked);

            bool suctionInput = SuctionHeld() && !EStopActive && !ChosenRayOverUi();
            if (suctionDebounce.Fired(suctionInput, Time.unscaledTime, out bool suppressed)) ToggleSuction();
            else if (suppressed) SetNotice("Wait " + suctionDebounce.SecondsLeft(Time.unscaledTime).ToString("F1", CultureInfo.InvariantCulture) + " s before toggling suction again.", FlowUi.Amber, 1f);

            if (Time.unscaledTime >= noticeUntil) SetStatus(ControlStatus(), Clamped ? FlowUi.Amber : FlowUi.Soft);
            SetBody(ControlBody());
            if (moveToStartButton != null) moveToStartButton.interactable = !MovingToStart && !EStopActive;
        }

        private void HandleClutch(bool held, bool tracked = true)
        {
            if (!held)
            {
                if (followSent) StopFollow("button released");
                clutchHeld = false;
                return;
            }

            if (!clutchHeld)
            {
                // anchor afresh on every press: the user can lift and reposition their hand like a mouse
                // robot0 must be FRESH: the arm's real position now, not a pose from before the last move
                if (!PoseFresh)
                {
                    SetNotice("No fresh robot pose (last " + (havePose ? ((Time.unscaledTime - poseTime) * 1000f).ToString("F0", CultureInfo.InvariantCulture) + " ms ago, age " + poseAgeMs + " ms" : "never") + "). Release " + PrimaryName + " and try again.", FlowUi.ErrorRed);
                    clutchGate.RequireRepress();
                    return;
                }

                clutchHeld = true;
                handStart = ToTracking(TipWorld());
                robotStart = robotPose;
                targetRobot = robotStart;
                pressYaw = HeadYaw();     // directions are relative to the user's body at THIS press: no fixed standing spot
                Debug.Log("[Maintenance] clutch anchored: hand " + handStart.ToString("F3") + " <-> robot " + robotStart.ToString("F1")
                          + " (pose age " + poseAgeMs + " ms, head yaw " + pressYaw.ToString("F0", CultureInfo.InvariantCulture) + " deg, " + Map.Describe() + ")");
            }

            // tracking dropped for < 0.5 s: keep sending the last good target (the arm holds still), never a jump
            if (tracked) targetRobot = Clutch.Target(robotStart, handStart, ToTracking(TipWorld()), pressYaw, Map);
            if (Time.unscaledTime < nextTeleop) return;
            nextTeleop = Time.unscaledTime + 0.1f;   // 10 Hz
            followSent = true;
            Following = true;
            string json = BuildTeleopJson(++seq, targetRobot.x, targetRobot.y, targetRobot.z);
            // 10 Hz while held: throttle the console line (not the message itself) so logcat stays readable
            if (Time.unscaledTime >= nextTeleopLog)
            {
                nextTeleopLog = Time.unscaledTime + 1f;
                Debug.Log("[Maintenance] -> " + json + (link == null ? " (NOT SENT: no RobotLink)" : !link.IsConnected ? " (NOT SENT: link not connected)" : string.Empty));
            }

            link?.SendRaw(json);
        }

        private float nextTeleopLog;

        /// <summary>Thumbstick Y (-1..1) -> target vz (mm/s), mirroring Maintenance.zjog_from_stick on the server
        /// (dead zone, then proportional to deflection past it, up to zjogMaxSpeedMmS). The server re-applies the
        /// same dead zone/cap and the floor slowdown/clamp - this is only so the panel and the sent vz already
        /// reflect what will happen.</summary>
        private float ZjogFromStick(float stick)
        {
            float a = Mathf.Min(1f, Mathf.Abs(stick));
            if (a <= zjogDeadzone) return 0f;
            float frac = (a - zjogDeadzone) / Mathf.Max(1e-6f, 1f - zjogDeadzone);
            float speed = frac * zjogMaxSpeedMmS;
            return stick > 0f ? speed : -speed;
        }

        /// <summary>Thumbstick X (-1..1) -> vr (deg/s), mirroring Maintenance.rjog_from_stick on the server: dead zone,
        /// then proportional up to rjogMaxSpeedDegS. Stick LEFT = +r, RIGHT = -r (r is counter-clockwise seen from
        /// above). The server re-caps the speed and clamps r to [rjog_r_min_deg, rjog_r_max_deg].</summary>
        private float RjogFromStick(float stick)
        {
            float a = Mathf.Min(1f, Mathf.Abs(stick));
            if (a <= rjogDeadzone) return 0f;
            float frac = (a - rjogDeadzone) / Mathf.Max(1e-6f, 1f - rjogDeadzone);
            float speed = frac * rjogMaxSpeedDegS;
            return stick > 0f ? -speed : speed;
        }

        /// <summary>Part A: while A/X is NOT held (and nothing blocks it) the chosen hand's thumbstick Y jogs z
        /// only, at 10 Hz, like the clutch's teleop. Pressing A/X (held == true) stops it immediately so the
        /// follow can take over (the server also stops zjog itself the moment a teleop enable=true arrives).</summary>
        private void HandleZjog(bool held, bool tracked, bool blocked)
        {
            if (held || blocked || !tracked)
            {
                if (zjogSent) StopZjog();
                return;
            }

            if (Time.unscaledTime < nextZjog) return;
            nextZjog = Time.unscaledTime + 0.1f;   // 10 Hz, same cadence as teleop
            zjogSent = true;
            Zjogging = true;
            float vz = ZjogFromStick(StickY());
            float vr = RjogFromStick(StickX());
            if (Mathf.Sign(vr) != Mathf.Sign(JogVr) || (vr == 0f) != (JogVr == 0f))
                Debug.Log("[Maintenance] r jog: " + (vr == 0f ? "released" : (vr > 0f ? "+r " : "-r ") + F(vr) + " deg/s"));
            JogVr = vr;
            string json = BuildZjogJson(++zjogSeq, vz, vr);
            link?.SendRaw(json);
        }

        private void StopZjog()
        {
            zjogSent = false;
            Zjogging = false;
            JogVr = 0f;
        }

        private void StopFollow(string why)
        {
            clutchHeld = false;
            StopZjog();
            if (!followSent) { Following = false; return; }
            followSent = false;
            Following = false;
            Clamped = false;
            const string json = "{\"type\":\"teleop\",\"enable\":false}";
            Debug.Log("[Maintenance] -> " + json + " (" + why + ")" + (link == null ? " (NOT SENT: no RobotLink)" : !link.IsConnected ? " (NOT SENT: link not connected)" : string.Empty));
            link?.SendRaw(json);
            SetStopReason(why);
            if (!string.IsNullOrEmpty(why) && why != "button released") SetNotice("Arm stopped: " + why + ".", FlowUi.Amber, 4f);
        }

        private string lastStopReason;
        private float lastStopReasonUntil = -1f;

        /// <summary>Remembers why following last stopped (or never started), so the Control panel can show it for a
        /// couple of seconds even when nothing else is overriding the status line (Clamped, ...).</summary>
        private void SetStopReason(string why)
        {
            lastStopReason = why;
            lastStopReasonUntil = Time.unscaledTime + 2f;
        }

        private string ModeLabel => Mode switch
        {
            MaintControlMode.Follow => "<color=#FFC733>Follow</color>",
            MaintControlMode.ZJog => JogVr != 0f ? "<color=#5BC8FF>R jog</color>" : "<color=#5BC8FF>Z jog</color>",
            _ => "Stopped"
        };

        private string ControlStatus()
        {
            if (Clamped) return "Limit reached - the robot clamped the target.";
            if (Following) return "Following your hand. Release " + PrimaryName + " to stop.";
            if (Zjogging) return "Jog: stick up/down = z, left/right (either hand) = rotate r. Hold " + PrimaryName + " to follow instead.";
            if (Time.unscaledTime < lastStopReasonUntil) return "Stopped: " + lastStopReason + ".";
            return "Hold " + PrimaryName + " to follow your hand (also clicks panel buttons when pointed at one). " +
                   "Stick up/down = z jog, left/right = rotate r.   Trigger/grip = suction (2 s between toggles).   " + EStopName + " = E-STOP.";
        }

        private string ControlBody()
        {
            string where = havePose
                ? "x " + robotPose.x.ToString("F0", CultureInfo.InvariantCulture) + "   y " + robotPose.y.ToString("F0", CultureInfo.InvariantCulture)
                  + "   z " + robotPose.z.ToString("F0", CultureInfo.InvariantCulture) + " mm"
                  + "   r " + robotR.ToString("F1", CultureInfo.InvariantCulture) + "°"
                : "no pose";
            string floor = havePose ? "   floor " + Mathf.Max(0f, robotPose.z - (tableZ + 2f)).ToString("F0", CultureInfo.InvariantCulture) + " mm away" : string.Empty;
            string limits = Clamped
                ? "\nz limit " + (tableZ + 2f).ToString("F0", CultureInfo.InvariantCulture) + " .. " + safeZ.ToString("F0", CultureInfo.InvariantCulture) + " mm"
                : string.Empty;
            string speed = "   <size=70%>live speed " + LiveSpeedPercent.ToString(CultureInfo.InvariantCulture) + " % (cap " + LiveSpeedCapPercent.ToString(CultureInfo.InvariantCulture) + " %)</size>";
            return (MovingToStart ? "Moving to start..." : ModeLabel) + "   <size=70%>server: " + ServerMode + "</size>" + speed + "\n" + where + floor + "\nSuction " + (SuctionOn ? "<color=#FFC733>ON</color>" : "OFF") + limits
                   + "\n<size=70%><color=#AAAAAA>" + LastReply + "</color></size>";
        }

        // ---- 6/7 SUCTION ------------------------------------------------------------------------------------------
        private void ToggleSuction()
        {
            if (link == null || !link.IsConnected)
            {
                Debug.LogWarning("[Maintenance] suction press ignored: " + (link == null ? "no RobotLink" : "link not connected"));
                return;
            }

            if (suctionBusy)
            {
                Debug.LogWarning("[Maintenance] suction press ignored: a grip request is already in flight");
                return;
            }

            bool want = !SuctionOn;
            suctionBusy = true;
            suctionId = "grip" + (++seq);
            string json = "{\"type\":\"grip\",\"on\":" + (want ? "true" : "false") + ",\"requestId\":\"" + suctionId + "\"}";
            Debug.Log("[Maintenance] -> " + json);
            SetNotice(want ? "Suction on..." : "Releasing...", FlowUi.Soft, 2f);
            link.SendRaw(json);
        }

        /// <summary>Item 2: the server refuses teleop when the arm's current pose is outside the maintenance
        /// boundary or the z limits ("Arm outside the maintenance boundary - press Move to start"). This sends
        /// that command: the server lifts straight up to safe z at the current xy, and only then - if that xy is
        /// outside the boundary - moves across at safe z to the nearest point inside it. It never descends toward
        /// the gem tray on its own.</summary>
        public void MoveToStart()
        {
            if (link == null || !link.IsConnected || MovingToStart) return;
            StopFollow("moving to start");
            MovingToStart = true;
            moveToStartId = "move" + (++seq);
            string json = "{\"type\":\"move_to_start\",\"requestId\":\"" + moveToStartId + "\"}";
            Debug.Log("[Maintenance] -> " + json);
            SetNotice("Moving to start...", FlowUi.Soft, 3f);
            link.SendRaw(json);
        }

        /// <summary>Part 3: +/- live-teleop speed, step 10, clamped to [1, LiveSpeedCapPercent] - the server
        /// re-validates against its own configured cap regardless, so this clamp is only to avoid sending an
        /// obviously-refused request. Does not affect a follow/zjog session already running.</summary>
        public void IncreaseLiveSpeed() => RequestLiveSpeed(LiveSpeedPercent + 10);
        public void DecreaseLiveSpeed() => RequestLiveSpeed(LiveSpeedPercent - 10);

        private void RequestLiveSpeed(int percent)
        {
            if (link == null || !link.IsConnected) return;
            percent = Mathf.Clamp(percent, 1, Mathf.Max(1, LiveSpeedCapPercent));
            string json = "{\"type\":\"set_live_speed\",\"percent\":" + percent + "}";
            Debug.Log("[Maintenance] -> " + json);
            link.SendRaw(json);
        }

        // ---- safety ------------------------------------------------------------------------------------------------
        public void EStop()
        {
            EStopActive = true;
            clutchHeld = false;
            followSent = false;
            Following = false;
            Clamped = false;
            StopZjog();
            suctionBusy = false;
            MovingToStart = false;
            suctionDebounce.Reset();
            link?.SendRaw("{\"type\":\"estop\"}");
            // after an E-STOP (and its Reset) the flow starts over from MOVE TO START
            if (Step == MaintStep.MoveToStart || Step == MaintStep.Control) BackToStartStep();
            Refresh();
        }

        public void ResetEStop()
        {
            link?.SendRaw("{\"type\":\"estop_reset\"}");
            EStopActive = false;
            clutchGate.RequireRepress();   // release the button and press it again before the arm follows
            suctionDebounce.Reset();
            Refresh();
        }

        public void Exit()
        {
            StopFollow("leaving maintenance");
            ModeSwitcher.LoadModeSelect();
        }

        // ---- mapping buttons ------------------------------------------------------------------------------------------
        public void FlipLeftRight() => ApplyMap(Map.WithFlipLeftRight(!Map.flipLeftRight));

        public void FlipForwardBack() => ApplyMap(Map.WithFlipForwardBack(!Map.flipForwardBack));

        public void RotateQuarter() => ApplyMap(Map.Rotated());

        private void ApplyMap(AxisMap map)
        {
            Map = map;
            MaintPrefs.Map = map;
            StopFollow("mapping changed");
            clutchGate.RequireRepress();
            Refresh();
            SetNotice("Mapping: " + map.Describe() + ". Press " + PrimaryName + " again.", FlowUi.Gold, 4f);
        }

        // =========================================================================================================
        // UI
        // =========================================================================================================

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

        /// <summary>A message that stays for a few seconds; the per-frame hint must not wipe it.</summary>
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
            titleText = FlowUi.NewText("Title", panel, FlowUi.Big, FontStyles.Bold, new Vector2(0f, 148f), new Vector2(520f, 52f), FlowUi.Gold);
            bodyText = FlowUi.NewText("Body", panel, FlowUi.Big, FontStyles.Normal, new Vector2(0f, 25f), new Vector2(640f, 170f), Color.white);
            addressInput = FlowUi.NewInput("AddressField", panel, new Vector2(0f, -20f), new Vector2(460f, 56f), "192.168.1.20:5005");
            addressInput.onSubmit.AddListener(_ => Retry());
            statusText = FlowUi.NewText("Status", panel, FlowUi.Small, FontStyles.Normal, new Vector2(0f, -95f), new Vector2(660f, 76f), FlowUi.Soft);
            statusText.enableAutoSizing = true;
            statusText.fontSizeMin = 17f;
            statusText.fontSizeMax = FlowUi.Small;
            for (int i = 0; i < 3; i++)
            {
                int index = i;
                buttons[i] = FlowUi.NewButton("Button" + i, panel, new Vector2(-225f + 225f * i, -178f), new Vector2(210f, 76f), FlowUi.Secondary, Color.white, string.Empty, FlowUi.Small, out buttonTexts[i]);
                buttons[i].onClick.AddListener(() => actions[index]?.Invoke());
            }

            estopButton = FlowUi.NewButton("EStop", panel, new Vector2(-258f, 205f), new Vector2(160f, 50f), FlowUi.ErrorRed, Color.white, "E-STOP", FlowUi.Small, out _);
            estopButton.onClick.AddListener(EStop);
            moveToStartButton = FlowUi.NewButton("MoveToStart", panel, new Vector2(-30f, 205f), new Vector2(220f, 50f), FlowUi.Secondary, Color.white, "Move to start", 22f, out _);
            moveToStartButton.onClick.AddListener(MoveToStart);
            backButton = FlowUi.NewButton("Back", panel, new Vector2(140f, 205f), new Vector2(190f, 50f), FlowUi.Secondary, Color.white, "Change hand", 22f, out backText);
            exitButton = FlowUi.NewButton("Exit", panel, new Vector2(290f, 205f), new Vector2(100f, 50f), FlowUi.Secondary, Color.white, "Exit", FlowUi.Small, out _);
            exitButton.onClick.AddListener(Exit);
        }

        private Button moveToStartButton;

        private TMP_Text backText;

        private void BuildBanner()
        {
            bannerRoot = FlowUi.NewCanvas("Maint_EStopBanner", new Vector2(700f, 190f));
            bannerRoot.GetComponentInChildren<Image>().color = new Color(0.55f, 0.05f, 0.05f, 0.92f);
            FlowUi.NewText("Text", bannerRoot, 40f, FontStyles.Bold, new Vector2(0f, 38f), new Vector2(640f, 70f), Color.white).text = "E-STOP - arm stopped";
            FlowUi.NewButton("Reset", bannerRoot, new Vector2(-110f, -45f), new Vector2(240f, 70f), Color.white, new Color(0.5f, 0.05f, 0.05f, 1f), "Reset", 34f, out _)
                .onClick.AddListener(ResetEStop);
            FlowUi.NewButton("ExitBanner", bannerRoot, new Vector2(160f, -45f), new Vector2(200f, 70f), new Color(0.3f, 0.1f, 0.1f, 1f), Color.white, "Exit", 34f, out _)
                .onClick.AddListener(Exit);
            bannerRoot.gameObject.SetActive(false);
        }

        private void BuildBadge()
        {
            badgeRoot = FlowUi.NewCanvas("Maint_FakeBadge", new Vector2(420f, 90f), false);
            badgeRoot.GetComponentInChildren<Image>().color = new Color(1f, 0.6f, 0.05f, 0.95f);
            FlowUi.NewText("Text", badgeRoot, 44f, FontStyles.Bold, Vector2.zero, new Vector2(400f, 80f), Color.black).text = "FAKE ROBOT";
            badgeRoot.gameObject.SetActive(false);
        }

        /// <summary>Rebuilds the panel for the current step.</summary>
        private void Refresh()
        {
            if (panel == null) return;
            noticeUntil = 0f;
            startButtonsKey = null;
            SetStatus(string.Empty, FlowUi.Soft);
            for (int i = 0; i < 3; i++) SetButton(i, string.Empty, null, FlowUi.Secondary);
            addressInput.gameObject.SetActive(Step == MaintStep.Connect);
            estopButton.gameObject.SetActive(Step == MaintStep.MoveToStart || Step == MaintStep.Control);
            moveToStartButton.gameObject.SetActive(Step == MaintStep.Control);
            backButton.gameObject.SetActive(false);
            bodyText.rectTransform.anchoredPosition = new Vector2(0f, 25f);

            switch (Step)
            {
                case MaintStep.Connect:
                    titleText.text = "1  Connect";
                    SetButton(0, "Retry", Retry, FlowUi.Gold);
#if UNITY_EDITOR
                    SetButton(1, "Use 127.0.0.1", UseLocalhost, FlowUi.Secondary);
#endif
                    break;

                case MaintStep.Hand:
                    titleText.text = "2  Which hand?";
                    SetBody("Which controller do you want to steer the arm with?\nThe other hand only presses buttons.");
                    SetButton(0, "Left hand", () => ChooseHand(MaintHand.Left), FlowUi.Gold);
                    SetButton(2, "Right hand", () => ChooseHand(MaintHand.Right), FlowUi.Gold);
                    break;

                case MaintStep.MoveToStart:
                    titleText.text = "3  Move to start";
                    SetBody("The arm will move to the start position.\nKeep hands clear.");
                    RenderStartButtons(AtStartNow);
                    break;

                case MaintStep.Control:
                    titleText.text = "4  Control";
                    SetButton(0, "Flip left/right", FlipLeftRight, Map.flipLeftRight ? FlowUi.Gold : FlowUi.Secondary);
                    SetButton(1, "Flip fwd/back", FlipForwardBack, Map.flipForwardBack ? FlowUi.Gold : FlowUi.Secondary);
                    SetButton(2, "Rotate 90", RotateQuarter, Map.Turns != 0 ? FlowUi.Gold : FlowUi.Secondary);
                    backButton.gameObject.SetActive(true);
                    backText.text = "Change hand";
                    backButton.onClick.RemoveAllListeners();
                    backButton.onClick.AddListener(ChangeHand);
                    break;
            }
        }

        /// <summary>Panel, banner and badge follow the gaze lazily, ~0.7 m in front.</summary>
        private void UpdateAnchors()
        {
            Camera cam = Camera.main;
            if (cam == null) return;
            Transform ct = cam.transform;
            float camYaw = ct.eulerAngles.y;
            if (!panelYawInit) { panelYaw = camYaw; panelYawInit = true; }
            float speed = Mathf.Abs(Mathf.DeltaAngle(panelYaw, camYaw)) > 18f ? 70f : 6f;
            panelYaw = Mathf.MoveTowardsAngle(panelYaw, camYaw, speed * Time.unscaledDeltaTime);
            Vector3 flat = Quaternion.Euler(0f, panelYaw, 0f) * Vector3.forward;
            Quaternion rot = Quaternion.LookRotation(flat, Vector3.up);
            Vector3 pos = ct.position + flat * 0.7f + Vector3.down * 0.05f;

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

            if (badgeRoot != null)
            {
                badgeRoot.gameObject.SetActive(IsFake);
                if (IsFake) badgeRoot.SetPositionAndRotation(pos + Vector3.up * 0.2f, rot);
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
    }
}
