#if UNITY_EDITOR
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using GemStore.Network;
using UnityEngine;
using UnityEngine.InputSystem;

namespace GemStore.Teleop
{
    /// <summary>
    /// EDITOR ONLY (compiled out of device builds; added by MaintenanceFlow in Play Mode in the Editor).
    ///  * Robot ghost: the taught boundary (red) and the 15 mm inset the server clamps into (gold) drawn on a virtual
    ///    table at table_z, the simulated nozzle from robot_pose (green), the commanded teleop target (yellow), the
    ///    clutch anchor (cyan) and a drop line from the nozzle to the table. The real app does not know where the robot
    ///    stands in the room (there is no nozzle touch any more), so the ghost is simply placed 0.6 m ahead of the
    ///    Editor camera the first time a pose arrives, with robot +X pointing away from the camera (F3 re-places it).
    ///    In MOVE TO START the yellow ball shows the fixed start pose.
    ///  * Help (F1 toggles): XR Interaction Simulator keys for this flow.
    ///  * Debug panel (F2 toggles): last 10 messages sent / received with timestamps, teleop / pose counters.
    /// </summary>
    public class MaintenanceEditorOverlay : MonoBehaviour
    {
        private MaintenanceFlow flow;
        private LineRenderer rawLine, insetLine, keepoutRawLine, keepoutInsetLine, dropLine;
        private GameObject nozzle, target, anchor;
        private bool showHelp = true, showLog = true;
        private bool havePlacement;
        private Vector3 placeHand, placeRobot;
        private float placeYaw;
        private GUIStyle box, small;
        private int lastTeleopCount, lastPoseCount;
        private float rateClock;
        private float teleopRate, poseRate;

        private void Start()
        {
            flow = GetComponent<MaintenanceFlow>();
            rawLine = FlowUi.NewLine("Ghost_BoundaryRaw", new Color(0.9f, 0.25f, 0.2f, 1f), 0.003f, 0, true);
            insetLine = FlowUi.NewLine("Ghost_BoundaryInset", FlowUi.Gold, 0.004f, 0, true);
            keepoutRawLine = FlowUi.NewLine("Ghost_KeepoutRaw", new Color(0.9f, 0.1f, 0.6f, 1f), 0.003f, 0, true);
            keepoutInsetLine = FlowUi.NewLine("Ghost_KeepoutInset", new Color(1f, 0.5f, 0.8f, 1f), 0.004f, 0, true);
            dropLine = FlowUi.NewLine("Ghost_Drop", new Color(0.3f, 0.85f, 0.4f, 0.8f), 0.0015f, 2, false);
            nozzle = FlowUi.NewSphere("Ghost_Nozzle", 0.02f, FlowUi.Good);
            target = FlowUi.NewSphere("Ghost_Target", 0.014f, new Color(1f, 0.92f, 0.2f, 1f));
            anchor = FlowUi.NewSphere("Ghost_ClutchAnchor", 0.012f, new Color(0.2f, 0.85f, 1f, 1f));
        }

        private void OnDestroy()
        {
            foreach (Component c in new Component[] { rawLine, insetLine, keepoutRawLine, keepoutInsetLine, dropLine })
                if (c != null) Destroy(c.gameObject);
            foreach (GameObject go in new[] { nozzle, target, anchor })
                if (go != null) Destroy(go);
        }

        /// <summary>Robot mm -> world: a fixed placement chosen once, 0.6 m ahead of the camera (F3 re-places it).</summary>
        private bool ToWorld(Vector3 robotMm, out Vector3 world)
        {
            world = Vector3.zero;
            if (!havePlacement)
            {
                Camera cam = Camera.main;
                if (cam == null || flow.RobotPoseMm == Vector3.zero) return false;
                Transform space = flow.TrackingSpace;
                Vector3 fwd = cam.transform.forward;
                fwd.y = 0f;
                if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
                fwd.Normalize();
                Vector3 spot = cam.transform.position + fwd * 0.6f + Vector3.down * 0.3f;
                placeHand = space != null ? space.InverseTransformPoint(spot) : spot;
                Vector3 f = space != null ? space.InverseTransformDirection(fwd) : fwd;
                placeYaw = Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
                placeRobot = flow.RobotPoseMm;
                havePlacement = true;
            }

            Vector3 local = Clutch.HandFor(placeRobot, placeHand, robotMm, placeYaw, flow.Map);
            Transform t = flow.TrackingSpace;
            world = t != null ? t.TransformPoint(local) : local;
            return true;
        }

        private void DrawPolygon(LineRenderer line, List<Vector2> poly, float z)
        {
            if (poly == null || poly.Count < 3) { line.enabled = false; return; }
            line.positionCount = poly.Count;
            for (int i = 0; i < poly.Count; i++)
            {
                if (!ToWorld(new Vector3(poly[i].x, poly[i].y, z), out Vector3 w)) { line.enabled = false; return; }
                line.SetPosition(i, w);
            }

            line.enabled = true;
        }

        private void Update()
        {
            if (flow == null) return;
            Keyboard kb = Keyboard.current;
            if (kb != null && kb.f1Key.wasPressedThisFrame) showHelp = !showHelp;
            if (kb != null && kb.f2Key.wasPressedThisFrame) showLog = !showLog;
            if (kb != null && kb.f3Key.wasPressedThisFrame) havePlacement = false;

            bool connected = RobotLink.Instance != null && RobotLink.Instance.IsConnected;
            DrawPolygon(rawLine, connected ? flow.BoundaryRaw : null, flow.TableZ);
            DrawPolygon(insetLine, connected ? flow.BoundaryInset : null, flow.TableZ);
            DrawPolygon(keepoutRawLine, connected ? flow.KeepoutRaw : null, flow.TableZ);
            DrawPolygon(keepoutInsetLine, connected ? flow.KeepoutInset : null, flow.TableZ);

            bool nozzleOn = connected && ToWorld(flow.RobotPoseMm, out Vector3 n);
            nozzle.SetActive(nozzleOn);
            dropLine.enabled = nozzleOn;
            if (nozzleOn)
            {
                ToWorld(flow.RobotPoseMm, out n);
                nozzle.transform.position = n;
                ToWorld(new Vector3(flow.RobotPoseMm.x, flow.RobotPoseMm.y, flow.TableZ), out Vector3 foot);
                dropLine.SetPosition(0, n);
                dropLine.SetPosition(1, foot);
            }

            // yellow: the commanded teleop target while following; in MOVE TO START the fixed start pose
            Vector3 targetMm = flow.TargetMm;
            bool showTarget = flow.Following;
            if (flow.Step == MaintStep.MoveToStart && connected && flow.HaveStartPose)
            {
                targetMm = flow.StartPoseMm;
                showTarget = true;
            }

            bool targetOn = showTarget && ToWorld(targetMm, out Vector3 tw);
            target.SetActive(targetOn);
            if (targetOn)
            {
                ToWorld(targetMm, out tw);
                target.transform.position = tw;
            }

            bool anchorOn = flow.ClutchActive;
            anchor.SetActive(anchorOn);
            if (anchorOn)
            {
                Transform t = flow.TrackingSpace;
                anchor.transform.position = t != null ? t.TransformPoint(flow.ClutchHandStartTracking) : flow.ClutchHandStartTracking;
            }

            if (Time.realtimeSinceStartup - rateClock >= 1f && RobotLink.Instance != null)
            {
                float dt = Time.realtimeSinceStartup - rateClock;
                rateClock = Time.realtimeSinceStartup;
                teleopRate = (RobotLink.Instance.SentTeleop - lastTeleopCount) / dt;
                poseRate = (RobotLink.Instance.ReceivedPoses - lastPoseCount) / dt;
                lastTeleopCount = RobotLink.Instance.SentTeleop;
                lastPoseCount = RobotLink.Instance.ReceivedPoses;
            }
        }

        private const string Help =
            "<b>Maintenance - Editor keys</b>  (F1 hides this, F2 the message log)\n" +
            "Order: Connect -> Hand -> Move to start -> Control   (F3 re-places the robot ghost ahead of the camera)\n" +
            "XR Interaction Simulator (loads by itself in Play Mode):\n" +
            "  Tab  cycle head / right / left controller     ] / [  manipulate right / left\n" +
            "  W A S D Q E  move the selected device     right mouse + drag  rotate it\n" +
            "  1  primary button (A right / X left)       2  secondary (B / Y)\n" +
            "  T  trigger      G  grip      Shift held  = act on the LEFT controller\n" +
            "This flow also reads (Editor fallback, either hand):\n" +
            "  N  hold = A/X (clutch)   G  suction toggle   B  E-STOP\n" +
            "  Up/Down arrow  = thumbstick Y (Z jog, when N is not held)\n" +
            "Ghost: red taught outer boundary, gold inset (server clamps here); pink taught keep-out ring, light pink\n" +
            "grown keep-out (server clamps outside here); green nozzle (robot_pose),\n" +
            "yellow commanded target (in Move to start: the start pose), cyan clutch anchor.";

        private void OnGUI()
        {
            if (flow == null) return;
            if (box == null)
            {
                box = new GUIStyle(GUI.skin.box) { alignment = TextAnchor.UpperLeft, richText = true, fontSize = 12, wordWrap = false };
                box.normal.textColor = Color.white;
                small = new GUIStyle(box) { fontSize = 11 };
            }

            float y = 8f;
            if (showHelp)
            {
                var size = box.CalcSize(new GUIContent(Help));
                GUI.Box(new Rect(8f, y, size.x + 8f, size.y + 6f), Help, box);
                y += size.y + 14f;
            }

            if (!showLog) return;
            var sb = new StringBuilder();
            RobotLink link = RobotLink.Instance;
            sb.Append("<b>Robot link</b>  ");
            if (link == null) sb.Append("no RobotLink");
            else
            {
                sb.Append(link.IsConnected ? "connected " : "NOT connected ").Append(link.Host).Append(':').Append(link.Port)
                  .Append("   server mode ").Append(flow.ServerMode)
                  .Append("   teleop sent ").Append(teleopRate.ToString("F1", CultureInfo.InvariantCulture)).Append(" /s")
                  .Append("   robot_pose ").Append(poseRate.ToString("F1", CultureInfo.InvariantCulture)).Append(" /s")
                  .Append("   step ").Append(flow.Step).Append(flow.Step == MaintStep.MoveToStart ? " (" + flow.StartState + ")" : string.Empty).Append(flow.Step == MaintStep.Control ? "   " + flow.Mode : string.Empty)
                  .Append(flow.PrimaryDown ? "   A/X down" : string.Empty).Append('\n');
                sb.Append("pose ").Append(flow.RobotPoseMm.ToString("F1")).Append("   target ").Append(flow.TargetMm.ToString("F1")).Append('\n');
                sb.Append("A/X input: ").Append(flow.PrimaryInputDebug()).Append('\n');
                sb.Append("last reply: ").Append(flow.LastReply).Append('\n');
                sb.Append("<b>last ").Append(RobotLink.LogSize).Append(" messages (robot_pose / ping not listed)</b>\n");
                foreach (RobotLink.LoggedMessage m in link.RecentMessages())
                {
                    string json = m.Json.Length > 150 ? m.Json.Substring(0, 150) + "..." : m.Json;
                    sb.Append(m.Time.ToString("F2", CultureInfo.InvariantCulture)).Append("  ").Append(m.Direction).Append(' ').Append(json).Append('\n');
                }
            }

            string text = sb.ToString();
            var s2 = small.CalcSize(new GUIContent(text));
            GUI.Box(new Rect(8f, y, Mathf.Min(s2.x + 8f, Screen.width - 16f), s2.y + 6f), text, small);
        }
    }
}
#endif
