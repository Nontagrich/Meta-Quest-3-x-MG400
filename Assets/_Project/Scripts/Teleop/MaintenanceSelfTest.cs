#if UNITY_EDITOR
using System.Collections;
using System.Globalization;
using GemStore.Network;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.LowLevel;

namespace GemStore.Teleop.EditorTools
{
    /// <summary>
    /// Editor Play Mode driver for the Maintenance flow (Connect -> Hand -> Move to start -> Control): plays a "user" with the test hooks
    /// (primary button / suction / tip / tracking / ray-over-panel), once for the LEFT hand and once for the RIGHT
    /// hand. Checks the clutch mapping, hold detection, the suction cooldown, lost tracking and E-STOP.
    /// Robot: `python robot_server.py --sim` (the REAL server code with a simulated MG400) when SessionState
    /// "GemStore.SelfTest.SimPort" is set (e.g. 5005), else the in-Unity Fake robot.
    /// Started from RunCommand: SessionState "GemStore.SelfTest" = true, then enter Play Mode.
    /// </summary>
    public class MaintenanceSelfTest : MonoBehaviour
    {
        public static string Report = string.Empty;
        public static string WaitingAt = string.Empty;
        public static bool GoOn;
        public static bool Finished;
        public static bool Failed;
        public static bool UseGates;

        private Vector3 simTip = new Vector3(0.25f, 1.05f, 0.45f);
        private bool primary, suction, tracked = true, overUi;
        private MaintenanceFlow flow;
        private int simPort;
        private float stickX;

        public static void Begin()
        {
            Report = string.Empty;
            Finished = false;
            Failed = false;
            WaitingAt = string.Empty;
            GoOn = false;
            var go = new GameObject("MaintenanceSelfTest");
            go.AddComponent<MaintenanceSelfTest>();
        }

        private void Log(string text)
        {
            Report += text + "\n";
            Debug.Log("[SelfTest] " + text);
        }

        private void Check(bool ok, string what)
        {
            if (!ok) Failed = true;
            Log((ok ? "OK   " : "FAIL ") + what);
        }

        private IEnumerator Gate(string name)
        {
            if (!UseGates) yield break;
            WaitingAt = name;
            GoOn = false;
            Log("GATE " + name);
            while (!GoOn) yield return null;
            WaitingAt = string.Empty;
        }

        private IEnumerator WaitFor(System.Func<bool> condition, float seconds, string what)
        {
            float end = Time.realtimeSinceStartup + seconds;
            while (!condition())
            {
                if (Time.realtimeSinceStartup > end) { Check(false, "timeout waiting for " + what); yield break; }
                yield return null;
            }
        }

        private IEnumerator Start()
        {
            MaintenanceFlow.PrimaryOverride = () => primary;
            MaintenanceFlow.SuctionOverride = () => suction;
            MaintenanceFlow.TipOverride = () => simTip;
            MaintenanceFlow.TrackedOverride = () => tracked;
            MaintenanceFlow.RayOverUiOverride = () => overUi;
            MaintHand remembered = MaintPrefs.Hand;   // read before the flow changes it: a saved hand skips question 2

            yield return WaitFor(() => MaintenanceFlow.Instance != null, 5f, "the flow");
            flow = MaintenanceFlow.Instance;
            if (flow == null) { Finish(); yield break; }

            simPort = UnityEditor.SessionState.GetInt("GemStore.SelfTest.SimPort", 0);
            if (simPort > 0)
            {
                if (RobotLink.Instance != null && RobotLink.Instance.IsFake) RobotLink.Instance.SetFakeRobot(false);
                RobotLink.Instance?.SetAddress("127.0.0.1", simPort);
                yield return WaitFor(() => RobotLink.Instance != null && RobotLink.Instance.IsConnected, 8f, "robot_server.py --sim on 127.0.0.1:" + simPort);
                Log("robot: robot_server.py --sim on 127.0.0.1:" + simPort);
            }
            else
            {
                if (RobotLink.Instance != null && !RobotLink.Instance.IsFake) RobotLink.Instance.SetFakeRobot(true);
                yield return WaitFor(() => RobotLink.Instance != null && RobotLink.Instance.IsConnected, 6f, "the fake robot");
                Log("robot: in-Unity Fake robot");
            }
            Log("step " + flow.Step + " (connect)");
            yield return Gate("1-Connect");

            MaintStep wanted = remembered == MaintHand.None ? MaintStep.Hand : MaintStep.MoveToStart;
            yield return WaitFor(() => flow.Step == wanted, 8f, "step " + wanted + " after connecting");
            if (remembered == MaintHand.None)
            {
                Check(flow.Step == MaintStep.Hand, "with no saved hand the flow asks which hand");
            }
            else
            {
                Check(flow.Step == MaintStep.MoveToStart && flow.Hand == remembered,
                      "a saved hand (" + remembered + ") skips the question and goes straight to MOVE TO START");
                flow.ChangeHand();
                yield return null;
                Check(flow.Step == MaintStep.Hand, "\"Change hand\" brings the question back");
            }

            yield return Gate("2-Hand");

            yield return RunHand(MaintHand.Left);
            yield return RunHand(MaintHand.Right);

            Check(MaintPrefs.Hand == MaintHand.Right, "the chosen hand is remembered (PlayerPrefs = " + MaintPrefs.Hand + ")");
            Log(Failed ? "DONE with FAILURES" : "DONE - all checks passed");
            Finish();
        }

        private void Finish()
        {
            Finished = true;
            MaintenanceFlow.PrimaryOverride = MaintenanceFlow.SuctionOverride = MaintenanceFlow.TrackedOverride = MaintenanceFlow.RayOverUiOverride = null;
            MaintenanceFlow.TipOverride = null;
            MaintenanceFlow.StickXOverride = null;
        }

        private IEnumerator RunHand(MaintHand hand)
        {
            Log("---- " + hand + " hand ----");
            if (flow.Step != MaintStep.Hand) { flow.ChangeHand(); yield return null; }
            flow.ChooseHand(hand);
            yield return null;
            Check(flow.Step == MaintStep.MoveToStart && flow.Hand == hand, "step 3: MOVE TO START comes right after the hand, hand = " + flow.Hand);
            Check(flow.HaveStartPose, "the server sent maintenance.start_pose " + flow.StartPoseMm.ToString("F1"));

            // nothing moves by itself on this screen
            yield return WaitFor(() => flow.RobotPoseMm != Vector3.zero, 3f, "a robot pose");
            Vector3 idle = flow.RobotPoseMm;
            yield return new WaitForSecondsRealtime(0.8f);
            Check(!flow.MovingToStart && (flow.RobotPoseMm - idle).magnitude < 0.5f, "MOVE TO START: the arm does not move until the button is pressed");
            yield return Gate("3-MoveToStart-" + hand);

            if (hand == MaintHand.Left)
            {
                // E-STOP before control starts: the flow comes back to MOVE TO START
                flow.EStop();
                yield return new WaitForSecondsRealtime(0.3f);
                flow.ResetEStop();
                yield return new WaitForSecondsRealtime(0.3f);
                Check(flow.Step == MaintStep.MoveToStart && flow.StartState == StartPhase.Idle, "E-STOP on MOVE TO START -> back to MOVE TO START (got " + flow.Step + ")");

                // link drop before control: Connect, then (after the automatic reconnect) MOVE TO START again
                bool sawConnect = false;
                RobotLink.Instance.SetAddress(RobotLink.Instance.Host, RobotLink.Instance.Port);   // restarts the link: a drop
                float until = Time.realtimeSinceStartup + 10f;
                while (Time.realtimeSinceStartup < until && !(sawConnect && flow.Step == MaintStep.MoveToStart))
                {
                    if (flow.Step == MaintStep.Connect) sawConnect = true;
                    yield return null;
                }

                Check(sawConnect && flow.Step == MaintStep.MoveToStart && flow.StartState == StartPhase.Idle,
                      "link drop before control -> Connect -> back to MOVE TO START after the reconnect (got " + flow.Step + ")");
                yield return WaitFor(() => flow.RobotPoseMm != Vector3.zero, 4f, "a pose after the reconnect");
                yield return new WaitForSecondsRealtime(0.3f);
            }

            yield return ReachStart(hand);
            if (flow.Step == MaintStep.MoveToStart && hand == MaintHand.Left)
            {
                // the arm is at the start pose now: coming back to this screen must offer Skip
                flow.BackToStartStep();
                yield return WaitFor(() => flow.AtStartNow, 3f, "a fresh still pose at the start pose");
                Check(flow.AtStartNow, "back on MOVE TO START with the arm at the start pose: Skip is offered");
                flow.SkipStart();
                yield return null;
                Check(flow.Step == MaintStep.Control, "Skip goes straight to real-time control");
            }

            flow.GoToControl();
            yield return null;
            Check(flow.Step == MaintStep.Control, "Start control -> real-time control");
            Vector3 atStart = flow.RobotPoseMm;
            yield return new WaitForSecondsRealtime(1.0f);
            Check(!flow.MovingToStart && !flow.Following && (flow.RobotPoseMm - atStart).magnitude < 0.5f, "entering control does not move the arm");
            yield return Gate("4-Control-" + hand);

            // Item 5 (real report: "Trigger/Grip suction did not work"): bypass SuctionOverride entirely and press
            // a REAL fake XR controller's triggerPressed/gripPressed, for THIS hand, to prove the actual input
            // binding (<XRController>{LeftHand|RightHand}/triggerPressed|gripPressed) resolves and reaches the
            // server - not just that the override hook can flip SuctionOn.
            yield return CheckRealInputBinding(hand);

            // Real report: "holding A/X does not move the arm, one teleop then enable:false": bypass PrimaryOverride
            // and hold a REAL fake controller's primaryButton for 1.5 s; the follow must stay on the whole time.
            yield return CheckRealPrimaryBinding(hand);

            // hold detection: a press that starts with the ray on a panel is a UI click - it must not move the arm
            Vector3 beforeUi = flow.RobotPoseMm;
            overUi = true;
            primary = true;
            yield return new WaitForSecondsRealtime(0.1f);
            overUi = false;                          // the ray leaves the panel while the button is still held
            simTip += new Vector3(0f, 0.03f, 0f);
            yield return new WaitForSecondsRealtime(0.8f);
            Check(!flow.Following && (flow.RobotPoseMm - beforeUi).magnitude < 2f, "a press that started over a panel (UI click) does not start the follow");
            primary = false;
            simTip -= new Vector3(0f, 0.03f, 0f);
            yield return new WaitForSecondsRealtime(0.3f);

            // 5. clutch: hold the button, move the hand 50 mm sideways -> the arm must move 50 mm in robot Y.
            // The direction is chosen towards the middle of the reach area so the robot never clamps the target here.
            Vector3 before = flow.RobotPoseMm;
            float dir = before.y > 300f ? -1f : 1f;
            primary = true;
            yield return new WaitForSecondsRealtime(0.2f);
            simTip += new Vector3(0.05f * dir, 0f, 0f);
            yield return WaitFor(() => (flow.RobotPoseMm - before).magnitude > 45f, 6f, "the arm to follow");
            Vector3 moved = flow.RobotPoseMm - before;
            Check(flow.Following, "step 5: Following while the button is held");
            Check(Mathf.Abs(moved.y - 50f * dir) < 6f && Mathf.Abs(moved.x) < 6f && Mathf.Abs(moved.z) < 6f,
                  "hand 50 mm " + (dir > 0f ? "right" : "left") + " -> robot " + (dir > 0f ? "+" : "-") + "50 mm Y (got " + Fmt(moved) + ")");
            Check(flow.LastReply.Contains("teleop_state"), "the panel's last reply reflects the teleop_state the fake robot sent back (got '" + flow.LastReply + "')");
            yield return Gate("5-Following-" + hand);

            // release: the arm stops and stays where it is
            primary = false;
            yield return new WaitForSecondsRealtime(0.4f);
            Vector3 stopped = flow.RobotPoseMm;
            Check(!flow.Following, "releasing the button stops the follow");
            simTip += new Vector3(0.05f, 0f, 0f);
            yield return new WaitForSecondsRealtime(0.5f);
            Check((flow.RobotPoseMm - stopped).magnitude < 3f, "with the button released the arm ignores the hand");

            // re-anchor: pressing again starts from where both are now (no jump)
            Vector3 beforeRepress = flow.RobotPoseMm;
            primary = true;
            yield return new WaitForSecondsRealtime(0.5f);
            Check((flow.RobotPoseMm - beforeRepress).magnitude < 5f, "pressing again re-anchors instead of jumping");
            primary = false;
            yield return new WaitForSecondsRealtime(0.3f);

            // 6/7. suction toggle, with the 2 s debounce
            Check(!flow.SuctionOn, "suction starts OFF");
            yield return Tap(0.15f);
            yield return WaitFor(() => flow.SuctionOn, 3f, "suction ON");
            Check(flow.SuctionOn, "step 6: trigger toggles the suction ON");
            Check(flow.LastReply.Contains("grip_state"), "the panel's last reply reflects the grip_state the fake robot sent back (got '" + flow.LastReply + "')");
            yield return Gate("6-Suction-" + hand);
            yield return new WaitForSecondsRealtime(2.05f);   // clear the dead time so THIS tap actually toggles
            yield return Tap(0.05f);
            yield return WaitFor(() => !flow.SuctionOn, 3f, "suction OFF");
            yield return Tap(0.05f);      // immediately after: inside the new 2 s dead time, ignored
            yield return new WaitForSecondsRealtime(0.5f);
            Check(!flow.SuctionOn, "step 7: a second press inside the 2 s dead time is ignored");

            // r jog: thumbstick X (either hand) rotates the end effector while A/X is released (sim server only:
            // the in-Unity fake robot does not model r)
            if (simPort > 0) yield return RunRjog(hand);

            // lost tracking stops the arm
            primary = true;
            yield return WaitFor(() => flow.Following, 3f, "the follow to start again");
            Check(flow.Following, "following again before the tracking test");
            tracked = false;
            yield return new WaitForSecondsRealtime(0.9f);
            Check(!flow.Following, "lost controller tracking stops the arm after 0.5 s");
            tracked = true;
            primary = false;
            yield return new WaitForSecondsRealtime(0.3f);

            // E-STOP and reset: the arm must not move again until the button is released and pressed anew
            primary = true;
            yield return new WaitForSecondsRealtime(0.3f);
            flow.EStop();
            yield return new WaitForSecondsRealtime(0.3f);
            Check(flow.EStopActive && !flow.Following, "E-STOP stops the arm");
            yield return Gate("7-EStop-" + hand);
            flow.ResetEStop();
            Vector3 afterReset = flow.RobotPoseMm;
            simTip += new Vector3(0.04f, 0f, 0f);
            yield return new WaitForSecondsRealtime(0.8f);
            Check(flow.Step == MaintStep.MoveToStart, "after E-STOP + Reset the flow is back at MOVE TO START (got " + flow.Step + ")");
            Check((flow.RobotPoseMm - afterReset).magnitude < 3f, "after Reset the still-held button does not move the arm");
            primary = false;
            yield return new WaitForSecondsRealtime(0.2f);

            // back to control the normal way: Move to start (the arm left the start pose while following), Start control
            yield return ReachStart(hand);
            flow.GoToControl();
            yield return null;
            primary = true;
            yield return new WaitForSecondsRealtime(0.8f);
            Check(flow.Following, "after Move to start + Start control, pressing " + (hand == MaintHand.Left ? "X" : "A") + " follows again");
            primary = false;
            yield return new WaitForSecondsRealtime(0.3f);
        }

        /// <summary>Leaves MOVE TO START: Skip (straight into control) when the arm is already at the start pose, else
        /// Move to start until Arrived (checking Skip is refused first).</summary>
        private IEnumerator RunRjog(MaintHand hand)
        {
            primary = false;
            MaintenanceFlow.StickXOverride = () => stickX;
            yield return new WaitForSecondsRealtime(0.4f);
            float r0 = flow.RobotR;
            stickX = -1f;                                   // full LEFT = +r
            yield return new WaitForSecondsRealtime(1.5f);
            Check(flow.JogVr > 0f, "stick left sends +vr (got " + flow.JogVr.ToString("F1", CultureInfo.InvariantCulture) + " deg/s)");
            stickX = 0f;
            yield return new WaitForSecondsRealtime(0.5f);
            float r1 = flow.RobotR;
            Check(r1 > r0 + 5f, "stick LEFT rotates +r (" + hand + "): r " + r0.ToString("F1", CultureInfo.InvariantCulture) + " -> " + r1.ToString("F1", CultureInfo.InvariantCulture));
            yield return new WaitForSecondsRealtime(0.5f);
            Check(Mathf.Abs(flow.RobotR - r1) < 0.3f, "stick released: r holds at " + flow.RobotR.ToString("F1", CultureInfo.InvariantCulture));
            stickX = 1f;                                    // full RIGHT = -r
            yield return new WaitForSecondsRealtime(1.2f);
            stickX = 0f;
            yield return new WaitForSecondsRealtime(0.5f);
            float r2 = flow.RobotR;
            Check(r2 < r1 - 5f, "stick RIGHT rotates -r (" + hand + "): r " + r1.ToString("F1", CultureInfo.InvariantCulture) + " -> " + r2.ToString("F1", CultureInfo.InvariantCulture));
            MaintenanceFlow.StickXOverride = null;
        }

        private IEnumerator ReachStart(MaintHand hand)
        {
            if (flow.AtStartNow && flow.StartState == StartPhase.Idle)
            {
                Log("   the arm is already at the start pose: using Skip");
                flow.SkipStart();
                yield return null;
                Check(flow.Step == MaintStep.Control, "Skip works when the arm is already at the start pose");
                yield break;   // already in control; the caller's GoToControl() does nothing then
            }

            Check(!flow.AtStartNow, "Skip is NOT offered when the arm is not at the start pose (pose " + flow.RobotPoseMm.ToString("F1") + ")");
            flow.SkipStart();
            yield return null;
            Check(flow.Step == MaintStep.MoveToStart && flow.StartState == StartPhase.Idle, "Skip is refused while the arm is not at the start pose");
            yield return RunMoveToStart();
        }

        /// <summary>Presses "Move to start" and checks: the arm first rises straight up (no x,y change below safe_z),
        /// never descends below its starting height before reaching safe_z, ends at maintenance.start_pose (1 mm), and
        /// "Arrived" comes only after the server's done AND a fresh still pose at the start pose.</summary>
        private IEnumerator RunMoveToStart()
        {
            Vector3 from = flow.RobotPoseMm;
            float lowest = from.z;
            bool sawVerifying = false, sideways = false;
            flow.StartMoveToStart();
            Check(flow.StartState == StartPhase.Moving, "Move to start: progress shown (" + flow.StartState + ")");
            float end = Time.realtimeSinceStartup + 25f;
            while (flow.StartState != StartPhase.Arrived && flow.StartState != StartPhase.Idle && Time.realtimeSinceStartup < end)
            {
                Vector3 p = flow.RobotPoseMm;
                if (p.z < flow.SafeZ - 0.5f)
                {
                    lowest = Mathf.Min(lowest, p.z);
                    if (new Vector2(p.x - from.x, p.y - from.y).magnitude > 0.5f && Inside(from)) sideways = true;
                }

                if (flow.StartState == StartPhase.Verifying) sawVerifying = true;
                yield return null;
            }

            Vector3 at = flow.RobotPoseMm;
            Check(flow.StartState == StartPhase.Arrived, "Move to start: Arrived (state " + flow.StartState + ", reply '" + flow.LastReply + "')");
            Check(sawVerifying, "Arrived only after move_to_start_done and a fresh pose check");
            Check(flow.LastReply.Contains("at_start=True"), "the server reports at_start=True (got '" + flow.LastReply + "')");
            Check((at - flow.StartPoseMm).magnitude < 1.5f && Mathf.Abs(Mathf.DeltaAngle(flow.RobotR, flow.StartR)) <= 1f,
                  "Move to start: at the start pose " + flow.StartPoseMm.ToString("F1") + " (got " + at.ToString("F1") + " r " + flow.RobotR.ToString("F2", CultureInfo.InvariantCulture) + ")");
            Check(!sideways, "Move to start: the arm went straight up before moving sideways");
            Check(lowest >= from.z - 0.5f, "Move to start: the arm never descended on the way up");
            Check(flow.Step == MaintStep.MoveToStart, "Arrived does not advance by itself (Start control is a button)");
        }

        private bool Inside(Vector3 mm) => WorkAreaMath.Inside(flow.BoundaryInset, new Vector2(mm.x, mm.y), 1f);

        private IEnumerator Tap(float seconds)
        {
            suction = true;
            yield return new WaitForSecondsRealtime(seconds);
            suction = false;
            yield return new WaitForSecondsRealtime(seconds);
        }

        private static string Fmt(Vector3 v) =>
            v.x.ToString("F0", CultureInfo.InvariantCulture) + ", " + v.y.ToString("F0", CultureInfo.InvariantCulture) + ", " + v.z.ToString("F0", CultureInfo.InvariantCulture);

        /// <summary>Presses a named button control on a device by writing directly into a state event - works for
        /// any device layout without the Input System test-framework assembly.</summary>
        private static void PressButton(InputDevice device, string controlName, bool pressed)
        {
            var control = device.TryGetChildControl<ButtonControl>(controlName);
            if (control == null) { Debug.LogError("[SelfTest] " + device.layout + " has no control '" + controlName + "'"); return; }
            using (StateEvent.From(device, out var eventPtr))
            {
                control.WriteValueIntoEvent(pressed ? 1f : 0f, eventPtr);
                InputSystem.QueueEvent(eventPtr);
            }
            InputSystem.Update();
        }

        /// <summary>
        /// Adds a REAL fake Quest controller (not the SuctionOverride hook) for this hand, presses its trigger
        /// then its grip, and checks the flow's REAL input binding resolves both into a suction toggle. This is
        /// the end-to-end check for the real report "Trigger/Grip suction did not work on the Quest although the
        /// server handles grip": it would fail here if the binding path, the usage tag, or the debounce ever stop
        /// matching the actual device - independent of every other override-driven check in this file.
        /// </summary>
        private IEnumerator CheckRealInputBinding(MaintHand hand)
        {
            var device = InputSystem.AddDevice("QuestTouchPlusController");
            InputSystem.SetDeviceUsage(device, hand == MaintHand.Left ? CommonUsages.LeftHand : CommonUsages.RightHand);
            yield return null;   // let the input system resolve the new device into the action's bindings

            var savedOverride = MaintenanceFlow.SuctionOverride;
            MaintenanceFlow.SuctionOverride = null;   // the point: go through the REAL action, not the test hook
            try
            {
                bool before = flow.SuctionOn;
                PressButton(device, "triggerPressed", true);
                yield return WaitFor(() => flow.SuctionOn != before, 3f, hand + " hand: real triggerPressed toggles suction");
                Check(flow.SuctionOn != before, hand + " hand: pressing the REAL device's triggerPressed sends grip and toggles SuctionOn");
                PressButton(device, "triggerPressed", false);
                yield return new WaitForSecondsRealtime(2.05f);   // clear the 2 s suction debounce before the next press

                bool before2 = flow.SuctionOn;
                PressButton(device, "gripPressed", true);
                yield return WaitFor(() => flow.SuctionOn != before2, 3f, hand + " hand: real gripPressed toggles suction");
                Check(flow.SuctionOn != before2, hand + " hand: pressing the REAL device's gripPressed also sends grip and toggles SuctionOn");
                PressButton(device, "gripPressed", false);
                yield return new WaitForSecondsRealtime(2.05f);
            }
            finally
            {
                MaintenanceFlow.SuctionOverride = savedOverride;
                InputSystem.RemoveDevice(device);
            }
        }

        /// <summary>
        /// Adds a REAL fake Quest controller for this hand, holds its primaryButton (not the PrimaryOverride hook)
        /// for 1.5 s while moving the tip, and checks the follow starts AND stays on the whole time. This is the
        /// end-to-end check for the real report "holding A/X does not move the arm (one teleop, then enable:false)".
        /// </summary>
        private IEnumerator CheckRealPrimaryBinding(MaintHand hand)
        {
            var device = InputSystem.AddDevice("QuestTouchPlusController");
            InputSystem.SetDeviceUsage(device, hand == MaintHand.Left ? CommonUsages.LeftHand : CommonUsages.RightHand);
            yield return null;   // let the input system resolve the new device into the action's bindings

            var savedOverride = MaintenanceFlow.PrimaryOverride;
            MaintenanceFlow.PrimaryOverride = null;   // the point: go through the REAL action, not the test hook
            try
            {
                Vector3 before = flow.RobotPoseMm;
                PressButton(device, "primaryButton", true);
                yield return WaitFor(() => flow.Following, 3f, hand + " hand: real primaryButton starts the follow");
                Check(flow.Following, hand + " hand: pressing the REAL device's primaryButton starts the follow");
                Log("   input: " + flow.PrimaryInputDebug() + "; gate down=" + flow.PrimaryDown + "; status '" + flow.Message + "'");

                float holdUntil = Time.realtimeSinceStartup + 1.5f;
                bool droppedEarly = false;
                simTip += new Vector3(0.03f, 0f, 0f);
                while (Time.realtimeSinceStartup < holdUntil)
                {
                    if (!flow.Following) droppedEarly = true;
                    yield return null;
                }

                Check(!droppedEarly, hand + " hand: holding the REAL primaryButton keeps following for 1.5 s (did not drop after one frame)");
                Check((flow.RobotPoseMm - before).magnitude > 10f, hand + " hand: the real-primaryButton hold actually moved the target (got " + Fmt(flow.RobotPoseMm - before) + ")");

                PressButton(device, "primaryButton", false);
                yield return WaitFor(() => !flow.Following, 3f, hand + " hand: releasing the REAL primaryButton stops the follow");
                Check(!flow.Following, hand + " hand: releasing the REAL device's primaryButton stops the follow");
            }
            finally
            {
                MaintenanceFlow.PrimaryOverride = savedOverride;
                InputSystem.RemoveDevice(device);
            }
        }
    }
}
#endif
