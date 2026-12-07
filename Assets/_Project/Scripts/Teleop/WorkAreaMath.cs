using System;
using System.Collections.Generic;
using UnityEngine;

namespace GemStore.Teleop
{
    /// <summary>
    /// Pure maths of the Maintenance boundary (robot frame, mm). Mirrors RobotControl/maintenance.py, so Unity (ghost colour) and
    /// the server (real clamp) agree: a general, possibly non-convex taught polygon, inset by a margin, and the xyz clamp.
    /// </summary>
    public static class WorkAreaMath
    {
        public const float MinSideMm = 50f;
        public const float TableMarginMm = 2f;

        /// <summary>Convex hull, counter-clockwise, no repeated first point (Andrew's monotone chain).</summary>
        public static List<Vector2> ConvexHull(IEnumerable<Vector2> points)
        {
            var pts = new List<Vector2>(points);
            pts.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y));
            // drop exact duplicates
            for (int i = pts.Count - 1; i > 0; i--)
                if (pts[i] == pts[i - 1]) pts.RemoveAt(i);
            if (pts.Count <= 2) return pts;

            var lower = new List<Vector2>();
            foreach (Vector2 p in pts)
            {
                while (lower.Count >= 2 && Cross(lower[lower.Count - 2], lower[lower.Count - 1], p) <= 0f) lower.RemoveAt(lower.Count - 1);
                lower.Add(p);
            }

            var upper = new List<Vector2>();
            for (int i = pts.Count - 1; i >= 0; i--)
            {
                Vector2 p = pts[i];
                while (upper.Count >= 2 && Cross(upper[upper.Count - 2], upper[upper.Count - 1], p) <= 0f) upper.RemoveAt(upper.Count - 1);
                upper.Add(p);
            }

            lower.RemoveAt(lower.Count - 1);
            upper.RemoveAt(upper.Count - 1);
            lower.AddRange(upper);
            return lower;
        }

        private static float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.x - o.x) * (b.y - o.y) - (a.y - o.y) * (b.x - o.x);

        public static float Area(IList<Vector2> poly)
        {
            float sum = 0f;
            for (int i = 0; i < poly.Count; i++)
            {
                Vector2 a = poly[i], b = poly[(i + 1) % poly.Count];
                sum += a.x * b.y - b.x * a.y;
            }

            return Mathf.Abs(sum) * 0.5f;
        }

        private static Vector2 ClosestOnSegment(Vector2 a, Vector2 b, Vector2 p)
        {
            Vector2 ab = b - a;
            float t = ab.sqrMagnitude < 1e-9f ? 0f : Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
            return a + ab * t;
        }

        private static bool PointOnSegment(Vector2 a, Vector2 b, Vector2 p, float tol) =>
            (ClosestOnSegment(a, b, p) - p).sqrMagnitude <= tol * tol;

        /// <summary>Point in a simple polygon, convex or not (on the edge counts as inside). Even-odd ray casting,
        /// with an explicit boundary check first so a point exactly (or almost) on an edge is never lost to float
        /// rounding. Mirrors maintenance.py's inside().</summary>
        public static bool Inside(IList<Vector2> poly, Vector2 p, float tol = 1e-4f)
        {
            if (poly == null || poly.Count < 3) return false;
            int n = poly.Count;
            for (int i = 0; i < n; i++)
                if (PointOnSegment(poly[i], poly[(i + 1) % n], p, tol)) return true;

            bool hit = false;
            int j = n - 1;
            for (int i = 0; i < n; i++)
            {
                Vector2 pi = poly[i], pj = poly[j];
                if ((pi.y > p.y) != (pj.y > p.y))
                {
                    float xAtY = pi.x + (pj.x - pi.x) * (p.y - pi.y) / (pj.y - pi.y);
                    if (p.x < xAtY) hit = !hit;
                }

                j = i;
            }

            return hit;
        }

        /// <summary>True if the whole straight line a -&gt; b stays inside poly, not just its two ends - poly may
        /// be non-convex, so a straight line between two interior points can still dip outside and back in.
        /// Mirrors maintenance.py's segment_inside().</summary>
        public static bool SegmentInside(IList<Vector2> poly, Vector2 a, Vector2 b, float stepMm = 2f)
        {
            float length = Vector2.Distance(a, b);
            if (length < 1e-9f) return Inside(poly, a);
            int n = Mathf.Max(1, Mathf.FloorToInt(length / stepMm));
            for (int i = 0; i <= n; i++)
            {
                float t = (float)i / n;
                if (!Inside(poly, Vector2.Lerp(a, b, t))) return false;
            }

            return true;
        }

        /// <summary>The point itself when inside, else the nearest point on the polygon edge.</summary>
        public static Vector2 Clamp(IList<Vector2> poly, Vector2 p, out bool clamped)
        {
            clamped = false;
            if (poly == null || poly.Count < 3 || Inside(poly, p)) return p;
            clamped = true;
            Vector2 best = poly[0];
            float bestD = float.MaxValue;
            for (int i = 0; i < poly.Count; i++)
            {
                Vector2 a = poly[i], b = poly[(i + 1) % poly.Count];
                Vector2 ab = b - a;
                float t = ab.sqrMagnitude < 1e-9f ? 0f : Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
                Vector2 q = a + ab * t;
                float d = (q - p).sqrMagnitude;
                if (d < bestD) { bestD = d; best = q; }
            }

            return best;
        }

        public static Vector2 Centre(IList<Vector2> poly)
        {
            Vector2 sum = Vector2.zero;
            foreach (Vector2 p in poly) sum += p;
            return poly.Count > 0 ? sum / poly.Count : Vector2.zero;
        }

        private static float SignedArea(IList<Vector2> poly)
        {
            float area = 0f;
            int n = poly.Count;
            for (int i = 0; i < n; i++)
            {
                Vector2 a = poly[i], b = poly[(i + 1) % n];
                area += a.x * b.y - b.x * a.y;
            }

            return area * 0.5f;
        }

        private static bool LineIntersect(Vector2 p1, Vector2 p2, Vector2 p3, Vector2 p4, out Vector2 point)
        {
            float denom = (p2.x - p1.x) * (p4.y - p3.y) - (p2.y - p1.y) * (p4.x - p3.x);
            if (Mathf.Abs(denom) < 1e-9f) { point = Vector2.zero; return false; }
            float t = ((p3.x - p1.x) * (p4.y - p3.y) - (p3.y - p1.y) * (p4.x - p3.x)) / denom;
            point = new Vector2(p1.x + t * (p2.x - p1.x), p1.y + t * (p2.y - p1.y));
            return true;
        }

        /// <summary>Shrinks a simple polygon (convex or not) inward by marginMm, perpendicular to each edge.
        /// Mirrors maintenance.py's inset_polygon() - holds up for a gentle, human-taught boundary like ours.</summary>
        public static List<Vector2> InsetPolygon(IList<Vector2> poly, float marginMm)
        {
            int n = poly.Count;
            if (n < 3 || Mathf.Approximately(marginMm, 0f)) return new List<Vector2>(poly);
            float sign = SignedArea(poly) > 0f ? 1f : -1f;
            var edges = new (Vector2 a, Vector2 b)[n];
            for (int i = 0; i < n; i++)
            {
                Vector2 a = poly[i], b = poly[(i + 1) % n];
                Vector2 d = b - a;
                float length = d.magnitude < 1e-9f ? 1f : d.magnitude;
                Vector2 normal = new Vector2(-d.y / length, d.x / length) * sign;   // inward normal of this edge
                edges[i] = (a + normal * marginMm, b + normal * marginMm);
            }

            var result = new List<Vector2>(n);
            for (int i = 0; i < n; i++)
            {
                (Vector2 pa, Vector2 pb) = edges[(i - 1 + n) % n];
                (Vector2 ca, Vector2 cb) = edges[i];
                result.Add(LineIntersect(pa, pb, ca, cb, out Vector2 pt) ? pt : poly[i]);
            }

            return result;
        }

        /// <summary>
        /// xy limited to the area (the maintenance boundary), z to [tableZ + 2, safeZ].
        /// reason is "" when nothing was clamped, else e.g. "xy", "z low", "xy, z high".
        /// </summary>
        public static Vector3 ClampTarget(IList<Vector2> area, float tableZ, float safeZ, Vector3 target, out string reason)
        {
            Vector2 xy = Clamp(area, new Vector2(target.x, target.y), out bool moved);
            float lo = tableZ + TableMarginMm;
            float z = Mathf.Clamp(target.z, lo, safeZ);
            var parts = new List<string>();
            if (moved) parts.Add("xy");
            if (target.z < lo) parts.Add("z low");
            else if (target.z > safeZ) parts.Add("z high");
            reason = string.Join(", ", parts);
            return new Vector3(xy.x, xy.y, z);
        }

        /// <summary>
        /// Four corners (any order) to the convex quad, counter-clockwise; same rules as the server's set_work_area:
        /// exactly four, convex (no corner inside), not collinear, inside the reach area, every side at least 50 mm.
        /// </summary>
        public static bool TryMakeQuad(IList<Vector2> reach, IList<Vector2> corners, out List<Vector2> quad, out string error)
        {
            quad = null;
            error = null;
            if (corners == null || corners.Count != 4) { error = "Exactly 4 corners are needed."; return false; }
            List<Vector2> hull = ConvexHull(corners);
            if (hull.Count < 3 || Area(hull) < 100f) { error = "The corners are (nearly) on one line."; return false; }
            if (hull.Count != 4) { error = "The corners do not form a convex four-sided area (one corner lies inside or on an edge)."; return false; }
            for (int i = 0; i < 4; i++)
            {
                if (reach != null && reach.Count >= 3 && !Inside(reach, hull[i]))
                {
                    error = string.Format(System.Globalization.CultureInfo.InvariantCulture, "Corner ({0:F0}, {1:F0}) is outside the reach area.", hull[i].x, hull[i].y);
                    return false;
                }

                if (Vector2.Distance(hull[i], hull[(i + 1) % 4]) < MinSideMm)
                {
                    error = "A side is shorter than " + MinSideMm.ToString("F0") + " mm.";
                    return false;
                }
            }

            quad = hull;
            return true;
        }
    }

    /// <summary>
    /// The two hand-to-robot mappings of the work-area set-up.
    ///   Relative (first two corners, the frames are not known yet): target = R0 + M * (hand - H0), M maps the user's head-yaw frame
    ///   (right, forward, up) to the robot (+X, +Y, +Z) with optional left/right and forward/back flips.
    ///   Yaw fit (after corner 2): yaw + translation from two point pairs (both frames have Z up) -> an absolute <see cref="RobotFrame"/>.
    /// Unity points are metres (tracking space, left-handed, Y up), robot points are mm (right-handed, Z up).
    /// </summary>
    public static class HandMapping
    {
        public const float MinSeparationMm = 30f;

        /// <summary>Robot target for the current hand position. headYawDeg = the user's heading (Unity yaw, deg) when the grip was pressed.</summary>
        public static Vector3 Relative(Vector3 robotStartMm, Vector3 handStart, Vector3 hand, float headYawDeg, bool flipLeftRight, bool flipForwardBack)
        {
            Vector3 d = hand - handStart;
            float yaw = headYawDeg * Mathf.Deg2Rad;
            var forward = new Vector3(Mathf.Sin(yaw), 0f, Mathf.Cos(yaw));
            var right = new Vector3(Mathf.Cos(yaw), 0f, -Mathf.Sin(yaw));
            float x = Vector3.Dot(d, right) * 1000f * (flipLeftRight ? -1f : 1f);
            float y = Vector3.Dot(d, forward) * 1000f * (flipForwardBack ? -1f : 1f);
            float z = d.y * 1000f;
            return robotStartMm + new Vector3(x, y, z);
        }

        /// <summary>
        /// Yaw + translation (no tilt, no scale) from two pairs. The robot side is right-handed Z up; Unity (x right, y up, z forward)
        /// is read as (x, z, y), which is right-handed Z up as well. The pairs must be at least 30 mm apart in the horizontal plane.
        /// </summary>
        public static bool TryFitYaw(Vector3[] unityMetres, Vector3[] robotMm, out RobotFrame frame, out string error)
        {
            frame = null;
            error = null;
            if (unityMetres == null || robotMm == null || unityMetres.Length != 2 || robotMm.Length != 2)
            {
                error = "Two point pairs are needed.";
                return false;
            }

            Vector2 u0 = new Vector2(unityMetres[0].x, unityMetres[0].z) * 1000f, u1 = new Vector2(unityMetres[1].x, unityMetres[1].z) * 1000f;
            Vector2 r0 = new Vector2(robotMm[0].x, robotMm[0].y), r1 = new Vector2(robotMm[1].x, robotMm[1].y);
            Vector2 du = u1 - u0, dr = r1 - r0;
            if (du.magnitude < MinSeparationMm || dr.magnitude < MinSeparationMm)
            {
                error = "arm moved " + dr.magnitude.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + " mm, hand " + du.magnitude.ToString("F0", System.Globalization.CultureInfo.InvariantCulture)
                        + " mm since corner 1 (need " + MinSeparationMm.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + " each). Move the arm with GRIP, touch the nozzle at its new place, press A.";
                return false;
            }

            float theta = Mathf.Atan2(dr.y, dr.x) - Mathf.Atan2(du.y, du.x);
            float c = Mathf.Cos(theta), s = Mathf.Sin(theta);

            // robot.xy = R(theta) * (1000 * (x, z)) + t ; robot.z = 1000 * y + tz
            Vector2 centreU = (u0 + u1) * 0.5f, centreR = (r0 + r1) * 0.5f;
            Vector2 rotated = new Vector2(c * centreU.x - s * centreU.y, s * centreU.x + c * centreU.y);
            Vector2 t = centreR - rotated;
            float tz = ((robotMm[0].z - unityMetres[0].y * 1000f) + (robotMm[1].z - unityMetres[1].y * 1000f)) * 0.5f;

            var m = Matrix4x4.identity;
            m.m00 = c * 1000f; m.m01 = 0f;        m.m02 = -s * 1000f; m.m03 = t.x;
            m.m10 = s * 1000f; m.m11 = 0f;        m.m12 = c * 1000f;  m.m13 = t.y;
            m.m20 = 0f;        m.m21 = 1000f;     m.m22 = 0f;         m.m23 = tz;
            m.m30 = m.m31 = m.m32 = 0f; m.m33 = 1f;

            var residuals = new float[2];
            for (int i = 0; i < 2; i++) residuals[i] = (m.MultiplyPoint3x4(unityMetres[i]) - robotMm[i]).magnitude;
            frame = RobotFrame.FromMatrix(m, residuals);
            return true;
        }
    }
}
