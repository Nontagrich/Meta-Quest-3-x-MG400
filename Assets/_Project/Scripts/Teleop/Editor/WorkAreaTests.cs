using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace GemStore.Teleop.EditorTools
{
    /// <summary>
    /// Self-checks for the Maintenance maths: relative hand mapping + flips, 2-point yaw fit, 4-point Kabsch (with the yaw fit as start),
    /// residual grades, collinear rejection, quad validation and the xyz clamp. Run: menu GemStore > Teleop > Run Work-Area tests.
    /// Plain asserts, like <see cref="RigidFitTests"/> (the project has no test assembly).
    /// </summary>
    public static class WorkAreaTests
    {
        private static readonly Vector3[] Robot =
        {
            new Vector3(-200f, 260f, -17.6f), new Vector3(-110f, 262f, -17.6f),
            new Vector3(-108f, 340f, -17.6f), new Vector3(-198f, 338f, -17.6f)
        };

        private static readonly Vector2[] Reach = { new Vector2(-250f, 230f), new Vector2(-70f, 230f), new Vector2(-70f, 375f), new Vector2(-250f, 375f) };

        [MenuItem("GemStore/Teleop/Run Work-Area tests")]
        public static void RunMenu()
        {
            string report = RunAll(out bool ok);
            if (ok) Debug.Log(report); else Debug.LogError(report);
        }

        public static string RunAll(out bool allPassed)
        {
            var sb = new StringBuilder();
            bool ok = true;
            ok &= Check(sb, "relative: forward/right/up, user facing north", RelativeNorth());
            ok &= Check(sb, "relative: follows the head yaw (facing east)", RelativeEast());
            ok &= Check(sb, "relative: flips", RelativeFlips());
            ok &= Check(sb, "yaw fit (2 points) reproduces a known transform", YawFit());
            ok &= Check(sb, "yaw fit rejects points closer than 30 mm", YawTooClose());
            ok &= Check(sb, "4-point Kabsch after the yaw start, noise-free", Kabsch(0f));
            ok &= Check(sb, "4-point Kabsch with 1 mm noise is under 5 mm RMS", Kabsch(1f));
            ok &= Check(sb, "residual grades 5 / 10 mm", Grades());
            ok &= Check(sb, "collinear corners rejected (fit and quad)", Collinear());
            ok &= Check(sb, "quad: any order -> convex ccw, concave/outside/short refused", Quads());
            ok &= Check(sb, "clamp: xy to the area, z to table+2 .. safe", Clamp());
            ok &= Check(sb, "inside: non-convex polygon (notch correctly excluded)", NonConvexInside());
            ok &= Check(sb, "inset_polygon: shrinks inward, keeps interior points inside", Inset());
            ok &= Check(sb, "segment_inside: straight line through a notch is rejected", Segment());
            allPassed = ok;
            return "Work-area tests " + (ok ? "PASSED" : "FAILED") + "\n" + sb;
        }

        private static bool Check(StringBuilder sb, string name, string failure)
        {
            sb.AppendLine((failure == null ? "  ok   " : "  FAIL ") + name + (failure == null ? string.Empty : ": " + failure));
            return failure == null;
        }

        private static string Near(Vector3 got, Vector3 want, float tol = 0.01f) =>
            (got - want).magnitude <= tol ? null : "got " + got + " want " + want;

        private static string RelativeNorth()
        {
            Vector3 r0 = new Vector3(-150f, 300f, 20f);
            Vector3 h0 = new Vector3(0.2f, 1.1f, 0.4f);
            // 10 cm right, 5 cm forward, 3 cm up -> +100 X, +50 Y, +30 Z
            string e = Near(HandMapping.Relative(r0, h0, h0 + new Vector3(0.1f, 0.03f, 0.05f), 0f, false, false), r0 + new Vector3(100f, 50f, 30f));
            return e;
        }

        private static string RelativeEast()
        {
            Vector3 r0 = new Vector3(-150f, 300f, 20f);
            Vector3 h0 = Vector3.zero;
            // user turned 90 deg to the east: hand moved along world +x = "forward" for the user = robot +Y
            return Near(HandMapping.Relative(r0, h0, new Vector3(0.1f, 0f, 0f), 90f, false, false), r0 + new Vector3(0f, 100f, 0f));
        }

        private static string RelativeFlips()
        {
            Vector3 r0 = new Vector3(-150f, 300f, 20f);
            Vector3 d = new Vector3(0.1f, 0.02f, 0.05f);
            string e = Near(HandMapping.Relative(r0, Vector3.zero, d, 0f, true, false), r0 + new Vector3(-100f, 50f, 20f));
            if (e != null) return "lr " + e;
            e = Near(HandMapping.Relative(r0, Vector3.zero, d, 0f, false, true), r0 + new Vector3(100f, -50f, 20f));
            return e == null ? null : "fb " + e;
        }

        // Unity point for a robot point: robot (x, y, z) mm -> (x, z, y) m, rotated about up by 37 degrees, shifted.
        private static Vector3 ToUnity(Vector3 r, float noiseMm, System.Random rng)
        {
            Vector3 p = new Vector3(r.x, r.z, r.y) * 0.001f;
            if (noiseMm > 0f) p += new Vector3(G(rng), G(rng), G(rng)) * noiseMm * 0.001f;
            return Quaternion.Euler(0f, 37f, 0f) * p + new Vector3(0.3f, 0.9f, 0.6f);
        }

        private static float G(System.Random r)
        {
            double a = 1.0 - r.NextDouble(), b = r.NextDouble();
            return (float)(System.Math.Sqrt(-2.0 * System.Math.Log(a)) * System.Math.Cos(2.0 * System.Math.PI * b));
        }

        private static string YawFit()
        {
            var rng = new System.Random(3);
            var u = new[] { ToUnity(Robot[0], 0f, rng), ToUnity(Robot[1], 0f, rng) };
            if (!HandMapping.TryFitYaw(u, new[] { Robot[0], Robot[1] }, out RobotFrame f, out string err)) return "fit failed: " + err;
            if (f.MaxErrorMm > 0.05f) return "residual " + f.MaxErrorMm + " mm";
            // a third, unused point must land where the real one is
            Vector3 probe = f.ToRobot(ToUnity(Robot[2], 0f, rng));
            string e = Near(probe, Robot[2], 0.1f);
            if (e != null) return "third point: " + e;
            // up in Unity is up (+Z) for the robot
            Vector3 up = f.ToRobot(ToUnity(Robot[0], 0f, rng) + Vector3.up * 0.05f) - f.ToRobot(ToUnity(Robot[0], 0f, rng));
            return Near(up, new Vector3(0f, 0f, 50f), 0.1f) == null ? null : "up is not +Z: " + up;
        }

        private static string YawTooClose()
        {
            var u = new[] { new Vector3(0f, 1f, 0f), new Vector3(0.01f, 1f, 0f) };
            var r = new[] { new Vector3(-150f, 300f, 0f), new Vector3(-140f, 300f, 0f) };
            return HandMapping.TryFitYaw(u, r, out _, out _) ? "accepted two points 10 mm apart" : null;
        }

        private static string Kabsch(float noiseMm)
        {
            var rng = new System.Random(5);
            var u = new Vector3[4];
            for (int i = 0; i < 4; i++) u[i] = ToUnity(Robot[i], noiseMm, rng);
            if (!RigidFit.TryFit(u, Robot, out RobotFrame f, out string err)) return "fit failed: " + err;
            float rms = RigidFit.Rms(f.ErrorsMm);
            if (noiseMm == 0f && rms > 0.05f) return "rms " + rms;
            if (noiseMm > 0f && rms > RigidFit.GoodRmsMm) return "rms " + rms;
            if (f.ErrorsMm.Length != 4) return "residual count " + f.ErrorsMm.Length;
            return null;
        }

        private static string Grades()
        {
            if (RigidFit.Grade(4.9f) != 0 || RigidFit.Grade(5f) != 0) return "green";
            if (RigidFit.Grade(5.1f) != 1 || RigidFit.Grade(10f) != 1) return "amber";
            return RigidFit.Grade(10.1f) == 2 ? null : "red";
        }

        private static string Collinear()
        {
            var rng = new System.Random(7);
            var line = new[] { new Vector3(-200f, 300f, 0f), new Vector3(-170f, 300f, 0f), new Vector3(-140f, 300f, 0f), new Vector3(-110f, 300f, 0f) };
            var u = new Vector3[4];
            for (int i = 0; i < 4; i++) u[i] = ToUnity(line[i], 0f, rng);
            if (RigidFit.TryFit(u, line, out _, out _)) return "fit accepted four collinear points";
            var xy = new[] { new Vector2(-200f, 300f), new Vector2(-170f, 300f), new Vector2(-140f, 300f), new Vector2(-110f, 300f) };
            return WorkAreaMath.TryMakeQuad(Reach, xy, out _, out string error) ? "quad accepted collinear corners" : (error.Contains("one line") ? null : "wrong reason: " + error);
        }

        private static string Quads()
        {
            var good = new List<Vector2> { new Vector2(-110f, 340f), new Vector2(-200f, 260f), new Vector2(-200f, 340f), new Vector2(-110f, 260f) };
            if (!WorkAreaMath.TryMakeQuad(Reach, good, out List<Vector2> quad, out string err)) return "good quad refused: " + err;
            float signed = 0f;
            for (int i = 0; i < 4; i++) signed += quad[i].x * quad[(i + 1) % 4].y - quad[(i + 1) % 4].x * quad[i].y;
            if (signed <= 0f) return "not counter-clockwise";
            var concave = new List<Vector2> { new Vector2(-200f, 260f), new Vector2(-110f, 260f), new Vector2(-110f, 340f), new Vector2(-150f, 290f) };
            if (WorkAreaMath.TryMakeQuad(Reach, concave, out _, out _)) return "concave accepted";
            var outside = new List<Vector2> { new Vector2(-200f, 260f), new Vector2(-110f, 260f), new Vector2(-110f, 340f), new Vector2(-200f, 600f) };
            if (WorkAreaMath.TryMakeQuad(Reach, outside, out _, out _)) return "outside the reach area accepted";
            var shortSide = new List<Vector2> { new Vector2(-200f, 260f), new Vector2(-170f, 260f), new Vector2(-170f, 340f), new Vector2(-200f, 340f) };
            return WorkAreaMath.TryMakeQuad(Reach, shortSide, out _, out _) ? "30 mm side accepted" : null;
        }

        private static string Clamp()
        {
            var quad = new List<Vector2> { new Vector2(-200f, 260f), new Vector2(-110f, 260f), new Vector2(-110f, 340f), new Vector2(-200f, 340f) };
            Vector3 p = WorkAreaMath.ClampTarget(quad, -19.6f, 160f, new Vector3(-150f, 300f, 50f), out string why);
            if (why.Length != 0 || (p - new Vector3(-150f, 300f, 50f)).magnitude > 0.01f) return "inside target changed: " + p + " " + why;
            p = WorkAreaMath.ClampTarget(quad, -19.6f, 160f, new Vector3(-150f, 300f, -100f), out why);
            if (Mathf.Abs(p.z - (-17.6f)) > 0.01f || !why.Contains("z low")) return "low z: " + p.z + " " + why;
            p = WorkAreaMath.ClampTarget(quad, -19.6f, 160f, new Vector3(-150f, 300f, 999f), out why);
            if (Mathf.Abs(p.z - 160f) > 0.01f || !why.Contains("z high")) return "high z: " + p.z + " " + why;
            p = WorkAreaMath.ClampTarget(quad, -19.6f, 160f, new Vector3(0f, 300f, 50f), out why);
            return WorkAreaMath.Inside(quad, new Vector2(p.x, p.y)) && why.Contains("xy") ? null : "xy not clamped: " + p + " " + why;
        }

        // A "C" shaped non-convex polygon: a 100x100 square with a notch cut from the middle of its right side.
        private static readonly List<Vector2> Notched = new List<Vector2>
        {
            new Vector2(0f, 0f), new Vector2(100f, 0f), new Vector2(100f, 40f), new Vector2(50f, 40f),
            new Vector2(50f, 60f), new Vector2(100f, 60f), new Vector2(100f, 100f), new Vector2(0f, 100f)
        };

        private static string NonConvexInside()
        {
            if (!WorkAreaMath.Inside(Notched, new Vector2(10f, 50f))) return "point in the body counted as outside";
            if (WorkAreaMath.Inside(Notched, new Vector2(80f, 50f))) return "point in the notch counted as inside";
            if (!WorkAreaMath.Inside(Notched, new Vector2(90f, 20f))) return "point in the lower arm counted as outside";
            return null;
        }

        private static string Inset()
        {
            var square = new List<Vector2> { new Vector2(0f, 0f), new Vector2(100f, 0f), new Vector2(100f, 100f), new Vector2(0f, 100f) };
            List<Vector2> inset = WorkAreaMath.InsetPolygon(square, 10f);
            if (!WorkAreaMath.Inside(inset, new Vector2(50f, 50f))) return "centre not inside the inset square";
            if (WorkAreaMath.Inside(inset, new Vector2(5f, 5f))) return "corner near the original edge still inside after inset";
            foreach (Vector2 p in inset)
                if (p.x < 9f || p.x > 91f || p.y < 9f || p.y > 91f) return "inset vertex not pulled in: " + p;
            return null;
        }

        private static string Segment()
        {
            // both ends inside (lower arm, upper arm) but the straight line between them crosses the notch.
            Vector2 a = new Vector2(90f, 20f), b = new Vector2(90f, 80f);
            if (!WorkAreaMath.Inside(Notched, a) || !WorkAreaMath.Inside(Notched, b)) return "test setup: endpoints not inside";
            return WorkAreaMath.SegmentInside(Notched, a, b) ? "segment through the notch wrongly accepted" : null;
        }
    }
}
