#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using GemStore.Teleop;
using UnityEngine;

namespace GemStore.Network
{
    /// <summary>
    /// EDITOR ONLY. In-Unity fallback when Python is not available: a local imitation of robot_server.py (prefer
    /// `python robot_server.py --sim`, which runs the REAL server code against a simulated MG400). It answers ping,
    /// get_config, get_pose, teleop (3D), grip, move_to_start, estop and estop_reset with the same message formats
    /// and the same rules (start check on the taught boundary with 1 mm tolerance, clamp into the 15 mm inset,
    /// z clamped never rejected, 0.5 s watchdog, 2 s grip cooldown, E-STOP latch), and streams robot_pose at 10 Hz.
    /// It never opens a socket and never touches a robot. The whole class is compiled out of device builds.
    /// </summary>
    public sealed class FakeRobot
    {
        [Serializable]
        private class Cmd
        {
            public string type;
            public bool enable;
            public bool on;
            public float x, y, z;
            public string mode;
            public string requestId;
        }

        private struct Step
        {
            public Vector3 Target;
            public string Status;
            public string Message;
            public float Wait;
            public float Speed;
        }

        // Same numbers as RobotControl/robot_config.json.
        public const float TableZ = -19.6f, HoverZ = 20.4f, SafeZ = 160f;
        private const float SetupSpeed = 90f;     // mm/s, teleop at 10 %
        private const float LiveSpeed = 360f;     // mm/s, teleop at 40 % (live default)
        private const float TravelSpeed = 160f;   // mm/s, pick sequence
        private const float SlowSpeed = 45f;      // mm/s, last 10 mm of the descent (5 %)
        private const float TeleopTimeout = 0.5f;
        private const float MinMove = 2f;
        private const float GripCooldown = 2f;
        private const float BoundaryMarginMm = 15f;
        private static readonly Vector3 Drop = new Vector3(5.36f, 32.36f, 90.58f);
        // Same taught points as RobotControl/robot_config.json's maintenance_boundary (the farthest XY reached on
        // the real MG400 before its own alarm), inset the same way the server does.
        private static readonly Vector2[] TaughtBoundary =
        {
            new Vector2(-468.9f, 413.13f), new Vector2(-117.5f, 372.55f), new Vector2(25.925f, 230.63f),
            new Vector2(47.794f, 41.185f), new Vector2(-5.067f, -272.0f), new Vector2(-197.3f, -350.5f),
            new Vector2(-435.8f, -347.1f)
        };
        private static readonly List<Vector2> Boundary = WorkAreaMath.InsetPolygon(TaughtBoundary, BoundaryMarginMm);

        /// <summary>Kept for the legacy (moved) flow only.</summary>
        public static readonly Vector3[] CalibPoints =
        {
            new Vector3(-183.43f, 273.22f, 0.40f), new Vector3(-124.80f, 273.81f, 0.40f),
            new Vector3(-123.50f, 328.33f, 0.40f), new Vector3(-184.50f, 330.85f, 0.40f)
        };

        private readonly Action<string> send;
        private Vector3 pos = new Vector3(-160f, 302f, HoverZ);
        private Vector3 goal;
        private bool hasGoal;
        private float speed = TravelSpeed;
        private bool following, estopped, grip, clampedSent;
        private float lastTeleop, poseTimer, clock, stepWaitUntil;
        private float lastGrip = -99f;
        private readonly List<Step> steps = new List<Step>();
        private int stepIndex = -1;
        private string requestId;
        private string mode = "setup";
        private string activeKind = "pick";   // "pick" or "move_to_start": which steps/side-effects/final reply apply

        public FakeRobot(Action<string> sendToUnity)
        {
            send = sendToUnity;
        }

        /// <summary>Current nozzle position in robot mm (for Editor tests that simulate a user touching the nozzle).</summary>
        public Vector3 Position => pos;

        public bool Moving => hasGoal;

        // ------------------------------------------------------------------------------------------------------
        // Unity -> fake robot
        // ------------------------------------------------------------------------------------------------------

        public void Handle(string json)
        {
            Cmd c;
            try { c = JsonUtility.FromJson<Cmd>(json); }
            catch (ArgumentException) { return; }
            if (c == null || string.IsNullOrEmpty(c.type)) return;
            switch (c.type)
            {
                case "ping": Send("{\"type\":\"pong\"}"); break;
                case "get_config": SendConfig(c.requestId); break;
                case "get_pose": SendPose(c.requestId); break;
                case "estop": EStop(); break;
                case "estop_reset":
                    estopped = false;
                    Send("{\"type\":\"estop_state\",\"active\":false,\"source\":\"Unity\"}");
                    break;
                case "teleop": OnTeleop(c); break;
                case "grip": OnGrip(c); break;
                case "move_to_start": OnMoveToStart(c); break;
            }
        }

        private bool InsideActive(Vector3 p) => WorkAreaMath.Inside(Boundary, new Vector2(p.x, p.y));

        /// <summary>Same start check as robot_server.py: refuse only if the arm is truly outside the TAUGHT polygon
        /// (more than 1 mm) or its z is outside [table_z + 2, safe_z] by more than 1 mm.</summary>
        private string StartProblem()
        {
            var xy = new Vector2(pos.x, pos.y);
            if (!WorkAreaMath.Inside(TaughtBoundary, xy, 1f))
                return "arm xy (" + F(pos.x) + ", " + F(pos.y) + ") is outside the taught maintenance_boundary - press Move to start";
            if (pos.z < TableZ + 2f - 1f) return "arm z " + F(pos.z) + " is below table_z+2 = " + F(TableZ + 2f) + " - press Move to start";
            if (pos.z > SafeZ + 1f) return "arm z " + F(pos.z) + " is above safe_z = " + F(SafeZ) + " - press Move to start";
            return string.Empty;
        }

        private Vector3 ClampActive(Vector3 target, out string reason) =>
            WorkAreaMath.ClampTarget(Boundary, TableZ, SafeZ, target, out reason);

        private Vector2 CentreActive() => WorkAreaMath.Centre(Boundary);

        private void SendConfig(string id)
        {
            var sb = new System.Text.StringBuilder("{\"type\":\"config\",\"version\":\"fake (Unity Editor)\",\"mode\":\"fake\"");
            sb.Append(",\"table_z\":").Append(F(TableZ)).Append(",\"safe_z\":").Append(F(SafeZ)).Append(",\"hover_z\":").Append(F(HoverZ)).Append(",\"r\":-5.97");
            sb.Append(",\"drop\":[").Append(F(Drop.x)).Append(',').Append(F(Drop.y)).Append(',').Append(F(Drop.z)).Append(",-53.26]");
            sb.Append(",\"z_low\":").Append(F(TableZ + 2f));
            sb.Append(",\"boundary\":{\"shape\":\"polygon\",\"points\":").Append(MiniJson.FromPairs(Boundary)).Append('}');
            sb.Append(",\"boundary_raw\":{\"shape\":\"polygon\",\"points\":").Append(MiniJson.FromPairs(TaughtBoundary)).Append('}');
            sb.Append(",\"margin_mm\":15.0,\"speed\":{\"setup\":10,\"live\":40,\"orders\":30,\"setup_cap\":20,\"live_cap\":50}");
            sb.Append(",\"min_move_mm\":2.0,\"timeout_s\":0.5,\"step_mm\":20.0,\"grip_cooldown_s\":2.0");
            if (!string.IsNullOrEmpty(id)) sb.Append(",\"requestId\":\"").Append(id).Append('"');
            Send(sb.Append('}').ToString());
        }

        private void SendPose(string id)
        {
            Send("{\"type\":\"robot_pose\",\"x\":" + F(pos.x) + ",\"y\":" + F(pos.y) + ",\"z\":" + F(pos.z) + ",\"r\":-5.97,\"mode\":" + (hasGoal ? 7 : 5)
                 + ",\"moving\":" + (hasGoal ? "true" : "false") + ",\"grip\":" + (grip ? "true" : "false")
                 + ",\"following\":" + (following ? "true" : "false") + ",\"age_ms\":10"
                 + (string.IsNullOrEmpty(id) ? string.Empty : ",\"requestId\":\"" + id + "\"") + "}");
        }

        private void EStop()
        {
            estopped = true;
            hasGoal = false;
            Send("{\"type\":\"estop_state\",\"active\":true,\"source\":\"Unity\"}");
            steps.Clear();
            stepIndex = -1;
            if (following) { following = false; SendTeleopState("estop"); }
            if (requestId != null)
            {
                if (activeKind == "move_to_start") Error("move_to_start", "stopped by E-STOP");
                else Status(requestId, "error", "stopped by E-STOP");
                requestId = null;
            }
        }

        private bool Busy => stepIndex >= 0;

        private void Error(string cmd, string reason) =>
            Send("{\"type\":\"cmd_error\",\"cmd\":\"" + cmd + "\",\"reason\":\"" + reason + "\"}");

        private void OnTeleop(Cmd c)
        {
            if (!c.enable)
            {
                if (following) StopFollow("enable=false");
                return;
            }

            if (estopped) { Error("teleop", "E-STOP active (latched): send estop_reset first"); return; }
            if (Busy) { Error("teleop", "robot busy: another maintenance command is running"); return; }
            if (!following)
            {
                string problem = StartProblem();
                if (problem.Length > 0)
                {
                    // matches robot_server.py: never silently ignore teleop - a clear reason, every time
                    Error("teleop", problem);
                    return;
                }

                following = true;
                clampedSent = false;
                mode = c.mode == "live" ? "live" : "setup";
                speed = mode == "live" ? LiveSpeed : SetupSpeed;
                SendTeleopState(null);
            }

            lastTeleop = clock;
            Vector3 target = ClampActive(new Vector3(c.x, c.y, c.z), out string reason);
            bool clamped = reason.Length > 0;
            if (clamped) { clampedSent = true; SendTeleopState("Limit reached: " + reason, target); }
            else clampedSent = false;
            if (!hasGoal || (goal - target).magnitude >= MinMove)
            {
                if ((pos - target).magnitude >= MinMove)
                {
                    goal = target;
                    hasGoal = true;
                }
            }
        }

        private void StopFollow(string why)
        {
            following = false;
            hasGoal = false;
            SendTeleopState(why);
        }

        /// <summary>Suction valve: DO9 pulse = vacuum, DO10 pulse = release. It latches, so only the state matters here.</summary>
        private void OnGrip(Cmd c)
        {
            string idPart = string.IsNullOrEmpty(c.requestId) ? string.Empty : ",\"requestId\":\"" + c.requestId + "\"";
            if (estopped) { Error("grip", "E-STOP active (latched): send estop_reset first"); return; }
            if (clock - lastGrip < GripCooldown)
            {
                Send("{\"type\":\"cmd_error\",\"cmd\":\"grip\",\"reason\":\"Wait " + F(GripCooldown - (clock - lastGrip))
                     + " s: at least 2 s between suction toggles (the valve heats up)\"" + idPart + "}");
                return;
            }

            lastGrip = clock;
            grip = c.on;
            Send("{\"type\":\"grip_state\",\"on\":" + (grip ? "true" : "false") + idPart + "}");
        }

        /// <summary>Mirrors robot_server.py's move_to_start: lift straight up to safe z at the CURRENT xy (no
        /// sideways drag along the table). Only if that xy is outside the maintenance boundary, then move across
        /// at safe z to the nearest point inside it. Never descends toward hover z / the gem tray on its own.</summary>
        private void OnMoveToStart(Cmd c)
        {
            string id = c.requestId ?? "move";
            if (estopped) { Error("move_to_start", "E-STOP active (latched): send estop_reset first"); return; }
            if (Busy) { Error("move_to_start", "robot busy: another maintenance command is running"); return; }
            if (following) StopFollow("new command");
            activeKind = "move_to_start";
            requestId = id;
            steps.Clear();
            steps.Add(new Step { Target = new Vector3(pos.x, pos.y, SafeZ), Wait = 0f, Speed = TravelSpeed });
            if (!InsideActive(pos))
            {
                Vector2 nearest = WorkAreaMath.Clamp(Boundary, new Vector2(pos.x, pos.y), out _);
                steps.Add(new Step { Target = new Vector3(nearest.x, nearest.y, SafeZ), Wait = 0f, Speed = TravelSpeed });
            }

            BeginStep(0);
        }

        private void BeginStep(int index)
        {
            stepIndex = index;
            Step s = steps[index];
            if (!string.IsNullOrEmpty(s.Status)) Status(requestId, s.Status, s.Message);
            goal = s.Target;
            speed = s.Speed;
            hasGoal = true;
            stepWaitUntil = 0f;
        }

        public void Tick(float dt)
        {
            clock += dt;
            if (hasGoal && !estopped)
            {
                pos = Vector3.MoveTowards(pos, goal, speed * dt);
                if ((pos - goal).sqrMagnitude < 0.0001f)
                {
                    hasGoal = false;
                    if (stepIndex >= 0) stepWaitUntil = clock + steps[stepIndex].Wait + 0.0001f;
                }
            }

            if (stepIndex >= 0 && !hasGoal && !estopped && stepWaitUntil > 0f && clock >= stepWaitUntil)
            {
                stepWaitUntil = 0f;
                if (activeKind == "pick")
                {
                    if (stepIndex == 1) grip = true;
                    if (stepIndex == 3) grip = false;
                }

                if (stepIndex + 1 < steps.Count) BeginStep(stepIndex + 1);
                else
                {
                    stepIndex = -1;
                    string id = requestId;
                    requestId = null;
                    if (activeKind == "move_to_start")
                        Send("{\"type\":\"move_to_start_done\",\"x\":" + F(pos.x) + ",\"y\":" + F(pos.y) + ",\"z\":" + F(pos.z)
                             + (string.IsNullOrEmpty(id) ? string.Empty : ",\"requestId\":\"" + id + "\"") + "}");
                    else
                        Status(id, "done", "gem delivered");
                }
            }

            if (following && clock - lastTeleop > TeleopTimeout) StopFollow("watchdog: no teleop message received for 0.5 s");

            poseTimer += dt;
            if (poseTimer >= 0.1f)
            {
                poseTimer = 0f;
                SendPose(null);
            }
        }

        // ------------------------------------------------------------------------------------------------------

        private void Send(string json) => send?.Invoke(json);

        private void Status(string id, string status, string message) =>
            Send("{\"type\":\"status\",\"orderId\":\"" + id + "\",\"requestId\":\"" + id + "\",\"status\":\"" + status + "\",\"message\":\"" + message + "\"}");

        private void SendTeleopState(string reason, Vector3? at = null)
        {
            Vector3 p = at ?? pos;
            Send("{\"type\":\"teleop_state\",\"following\":" + (following ? "true" : "false") + ",\"clamped\":" + (clampedSent ? "true" : "false")
                 + ",\"x\":" + F(p.x) + ",\"y\":" + F(p.y) + ",\"z\":" + F(p.z) + (string.IsNullOrEmpty(reason) ? string.Empty : ",\"reason\":\"" + reason + "\"") + "}");
        }

        private static string F(float v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
#endif
