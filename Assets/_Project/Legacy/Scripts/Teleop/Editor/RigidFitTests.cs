using System.Text;
using UnityEditor;
using UnityEngine;

namespace GemStore.Teleop.EditorTools
{
    /// <summary>
    /// Self-checks for the 4-point least-squares fit. Run: menu GemStore > Teleop > Run RigidFit tests (or call <see cref="RunAll"/>).
    /// Plain asserts, because the project has no test assembly.
    /// </summary>
    public static class RigidFitTests
    {
        private static readonly Vector3[] Robot =
        {
            new Vector3(-183.4f, 273.2f, 0.4f), new Vector3(-124.8f, 273.8f, 0.4f),
            new Vector3(-123.5f, 328.3f, 0.4f), new Vector3(-184.5f, 330.9f, 0.4f)
        };

        [MenuItem("GemStore/Teleop/Run RigidFit tests")]
        public static void RunMenu()
        {
            string report = RunAll(out bool ok);
            if (ok) Debug.Log(report); else Debug.LogError(report);
        }

        public static string RunAll(out bool allPassed)
        {
            var sb = new StringBuilder();
            bool ok = true;
            ok &= Check(sb, "known transform, no noise", KnownTransform());
            ok &= Check(sb, "known transform + 1 mm noise", Noise());
            ok &= Check(sb, "one bad point detected", BadPoint());
            ok &= Check(sb, "collinear rejected", Collinear());
            ok &= Check(sb, "grades and rms", Grades());
            allPassed = ok;
            return "RigidFit tests " + (ok ? "PASSED" : "FAILED") + "\n" + sb;
        }

        private static bool Check(StringBuilder sb, string name, string failure)
        {
            sb.AppendLine((failure == null ? "  ok   " : "  FAIL ") + name + (failure == null ? string.Empty : ": " + failure));
            return failure == null;
        }

        // robot (x,y,z) mm -> unity: (x, z, y) mm * 0.001 rotated about up by 37 deg, shifted. Right-handed robot to left-handed unity.
        private static Vector3[] MakeUnity(float noiseMm, int seed)
        {
            var rng = new System.Random(seed);
            Quaternion yaw = Quaternion.Euler(0f, 37f, 0f);
            var u = new Vector3[Robot.Length];
            for (int i = 0; i < u.Length; i++)
            {
                Vector3 p = new Vector3(Robot[i].x, Robot[i].z, Robot[i].y) * 0.001f;
                p += new Vector3(Gauss(rng), Gauss(rng), Gauss(rng)) * noiseMm * 0.001f;
                u[i] = yaw * p + new Vector3(0.3f, 0.9f, 0.6f);
            }

            return u;
        }

        private static float Gauss(System.Random r)
        {
            double a = 1.0 - r.NextDouble(), b = r.NextDouble();
            return (float)(System.Math.Sqrt(-2.0 * System.Math.Log(a)) * System.Math.Cos(2.0 * System.Math.PI * b));
        }

        private static string KnownTransform()
        {
            Vector3[] u = MakeUnity(0f, 1);
            if (!RigidFit.TryFit(u, Robot, out RobotFrame f, out string err)) return "fit failed: " + err;
            float max = f.MaxErrorMm;
            if (max > 0.05f) return "max residual " + max + " mm";
            Vector3 probe = f.ToRobot(Vector3.Lerp(u[0], u[2], 0.5f));
            Vector3 want = (Robot[0] + Robot[2]) * 0.5f;
            return (probe - want).magnitude < 0.05f ? null : "midpoint off by " + (probe - want).magnitude + " mm";
        }

        private static string Noise()
        {
            for (int seed = 10; seed < 30; seed++)
            {
                Vector3[] u = MakeUnity(1f, seed);
                if (!RigidFit.TryFit(u, Robot, out RobotFrame f, out string err)) return "fit failed: " + err;
                float rms = RigidFit.Rms(f.ErrorsMm);
                if (rms > 3f) return "seed " + seed + " rms " + rms + " mm (1 mm noise)";
            }

            return null;
        }

        private static string BadPoint()
        {
            Vector3[] u = MakeUnity(0.3f, 5);
            u[2] += new Vector3(0.02f, 0f, 0.015f); // one point touched 25 mm off
            if (!RigidFit.TryFit(u, Robot, out RobotFrame f, out string err)) return "fit failed: " + err;
            if (!RigidFit.TryFindOutlier(f.ErrorsMm, out int idx)) return "outlier not found, residuals " + string.Join(",", f.ErrorsMm);
            if (idx != 2) return "wrong outlier " + idx + ", residuals " + string.Join(",", f.ErrorsMm);
            Vector3[] good = MakeUnity(0.3f, 5);
            RigidFit.TryFit(good, Robot, out RobotFrame g, out _);
            return RigidFit.TryFindOutlier(g.ErrorsMm, out _) ? "false outlier on a good set" : null;
        }

        private static string Collinear()
        {
            var line = new[]
            {
                new Vector3(-180f, 270f, 0f), new Vector3(-150f, 300f, 0f), new Vector3(-120f, 330f, 0f), new Vector3(-100f, 350f, 0f)
            };
            var u = new Vector3[4];
            for (int i = 0; i < 4; i++) u[i] = new Vector3(line[i].x, line[i].z, line[i].y) * 0.001f;
            if (RigidFit.TryFit(u, line, out _, out string err)) return "collinear set accepted";
            if (string.IsNullOrEmpty(err)) return "no error message";
            // nearly collinear: 3 mm off the line
            u[1] += new Vector3(0f, 0f, 0.003f);
            return RigidFit.TryFit(u, line, out _, out _) ? "near-collinear (3 mm) accepted" : null;
        }

        private static string Grades()
        {
            if (RigidFit.Grade(4.9f) != 0 || RigidFit.Grade(5f) != 0) return "green";
            if (RigidFit.Grade(7f) != 1 || RigidFit.Grade(10f) != 1) return "amber";
            if (RigidFit.Grade(10.1f) != 2) return "red";
            return Mathf.Abs(RigidFit.Rms(new[] { 3f, 4f }) - Mathf.Sqrt(12.5f)) < 1e-4f ? null : "rms";
        }
    }
}
