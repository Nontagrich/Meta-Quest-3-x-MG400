using System;
using UnityEngine;

namespace GemStore.Teleop
{
    /// <summary>
    /// Least-squares rigid fit (rotation + translation, no scale) between Unity points (metres, tracking space) and robot points (mm),
    /// by the Kabsch / Horn method (quaternion from the largest eigenvector of a 4x4 matrix, solved with Jacobi rotations).
    /// Unity is left-handed, so its points are mirrored on Z first (same as <see cref="RobotFrame"/>). Scale is fixed: 1 m = 1000 mm.
    /// Works for 3 or more points; the points must span an area (near-collinear sets are rejected).
    /// </summary>
    public static class RigidFit
    {
        /// <summary>A set whose second principal spread is below this (mm, standard deviation) counts as one line.</summary>
        public const float MinSpreadMm = 10f;

        public const float GoodRmsMm = 5f;
        public const float AmberRmsMm = 10f;

        public static bool TryFit(Vector3[] unityMetres, Vector3[] robotMm, out RobotFrame frame, out string error)
        {
            frame = null;
            error = null;
            int n = unityMetres != null ? unityMetres.Length : 0;
            if (n < 3 || robotMm == null || robotMm.Length != n)
            {
                error = "At least three point pairs are needed.";
                return false;
            }

            var a = new double[n][];
            var b = new double[n][];
            double[] cu = new double[3], cr = new double[3];
            for (int i = 0; i < n; i++)
            {
                a[i] = new double[] { unityMetres[i].x * 1000.0, unityMetres[i].y * 1000.0, -unityMetres[i].z * 1000.0 }; // mirrored, in mm
                b[i] = new double[] { robotMm[i].x, robotMm[i].y, robotMm[i].z };
                for (int k = 0; k < 3; k++) { cu[k] += a[i][k] / n; cr[k] += b[i][k] / n; }
            }

            for (int i = 0; i < n; i++)
                for (int k = 0; k < 3; k++) { a[i][k] -= cu[k]; b[i][k] -= cr[k]; }

            // collinearity: second principal standard deviation of the Unity points
            var cov = new double[3, 3];
            for (int i = 0; i < n; i++)
                for (int r = 0; r < 3; r++)
                    for (int c = 0; c < 3; c++) cov[r, c] += a[i][r] * a[i][c] / n;
            Jacobi(cov, 3, out double[] vals, out _);
            Array.Sort(vals);
            double second = Math.Sqrt(Math.Max(0.0, vals[1]));
            if (second < MinSpreadMm)
            {
                error = "The points are on (or very near) one line. Use points that spread over an area.";
                return false;
            }

            // H = sum a_i * b_i^T
            var h = new double[3, 3];
            for (int i = 0; i < n; i++)
                for (int r = 0; r < 3; r++)
                    for (int c = 0; c < 3; c++) h[r, c] += a[i][r] * b[i][c];
            double sxx = h[0, 0], sxy = h[0, 1], sxz = h[0, 2], syx = h[1, 0], syy = h[1, 1], syz = h[1, 2], szx = h[2, 0], szy = h[2, 1], szz = h[2, 2];
            var m4 = new double[4, 4]
            {
                { sxx + syy + szz, syz - szy, szx - sxz, sxy - syx },
                { syz - szy, sxx - syy - szz, sxy + syx, szx + sxz },
                { szx - sxz, sxy + syx, -sxx + syy - szz, syz + szy },
                { sxy - syx, szx + sxz, syz + szy, -sxx - syy + szz }
            };
            Jacobi(m4, 4, out double[] ev, out double[,] vec);
            int best = 0;
            for (int i = 1; i < 4; i++) if (ev[i] > ev[best]) best = i;
            double qw = vec[0, best], qx = vec[1, best], qy = vec[2, best], qz = vec[3, best];
            double norm = Math.Sqrt(qw * qw + qx * qx + qy * qy + qz * qz);
            qw /= norm; qx /= norm; qy /= norm; qz /= norm;

            double[,] rot =
            {
                { 1 - 2 * (qy * qy + qz * qz), 2 * (qx * qy - qz * qw), 2 * (qx * qz + qy * qw) },
                { 2 * (qx * qy + qz * qw), 1 - 2 * (qx * qx + qz * qz), 2 * (qy * qz - qx * qw) },
                { 2 * (qx * qz - qy * qw), 2 * (qy * qz + qx * qw), 1 - 2 * (qx * qx + qy * qy) }
            };

            // robot = R * (mirror(u) * 1000 - cu) + cr   ->   M = R * Scale(1000) * Mirror, translation = cr - R * cu
            var lin = new Matrix4x4();
            double[] t = new double[3];
            for (int r = 0; r < 3; r++)
            {
                t[r] = cr[r] - (rot[r, 0] * cu[0] + rot[r, 1] * cu[1] + rot[r, 2] * cu[2]);
                lin[r, 0] = (float)(rot[r, 0] * 1000.0);
                lin[r, 1] = (float)(rot[r, 1] * 1000.0);
                lin[r, 2] = (float)(-rot[r, 2] * 1000.0);
                lin[r, 3] = (float)t[r];
            }

            lin[3, 0] = lin[3, 1] = lin[3, 2] = 0f;
            lin[3, 3] = 1f;

            var residuals = new float[n];
            for (int i = 0; i < n; i++)
                residuals[i] = (lin.MultiplyPoint3x4(unityMetres[i]) - robotMm[i]).magnitude;
            frame = RobotFrame.FromMatrix(lin, residuals);
            return true;
        }

        public static float Rms(float[] residualsMm)
        {
            if (residualsMm == null || residualsMm.Length == 0) return 0f;
            double sum = 0;
            foreach (float r in residualsMm) sum += r * r;
            return (float)Math.Sqrt(sum / residualsMm.Length);
        }

        /// <summary>True when one residual is above 5 mm and more than twice the mean of the others: that point was probably touched wrongly.</summary>
        public static bool TryFindOutlier(float[] residualsMm, out int index)
        {
            index = -1;
            if (residualsMm == null || residualsMm.Length < 3) return false;
            int worst = 0;
            for (int i = 1; i < residualsMm.Length; i++) if (residualsMm[i] > residualsMm[worst]) worst = i;
            // a least-squares fit smears one bad point over the others, so compare with their mean (not their maximum)
            float others = 0f;
            for (int i = 0; i < residualsMm.Length; i++) if (i != worst) others += residualsMm[i] / (residualsMm.Length - 1);
            if (residualsMm[worst] > GoodRmsMm && residualsMm[worst] > 2f * others)
            {
                index = worst;
                return true;
            }

            return false;
        }

        /// <summary>Traffic-light class of a residual / RMS: 0 green (&lt;= 5 mm), 1 amber (&lt;= 10 mm), 2 red.</summary>
        public static int Grade(float mm) => mm <= GoodRmsMm ? 0 : mm <= AmberRmsMm ? 1 : 2;

        // Jacobi eigenvalue method for a small symmetric matrix. Columns of vectors are the eigenvectors.
        private static void Jacobi(double[,] input, int n, out double[] values, out double[,] vectors)
        {
            var a = (double[,])input.Clone();
            vectors = new double[n, n];
            for (int i = 0; i < n; i++) vectors[i, i] = 1.0;
            for (int sweep = 0; sweep < 60; sweep++)
            {
                double off = 0;
                for (int p = 0; p < n; p++)
                    for (int q = p + 1; q < n; q++) off += a[p, q] * a[p, q];
                if (off < 1e-18) break;
                for (int p = 0; p < n; p++)
                {
                    for (int q = p + 1; q < n; q++)
                    {
                        if (Math.Abs(a[p, q]) < 1e-300) continue;
                        double theta = (a[q, q] - a[p, p]) / (2.0 * a[p, q]);
                        double tt = Math.Sign(theta) / (Math.Abs(theta) + Math.Sqrt(theta * theta + 1.0));
                        if (theta == 0.0) tt = 1.0;
                        double c = 1.0 / Math.Sqrt(tt * tt + 1.0), s = tt * c;
                        for (int k = 0; k < n; k++)
                        {
                            double akp = a[k, p], akq = a[k, q];
                            a[k, p] = c * akp - s * akq;
                            a[k, q] = s * akp + c * akq;
                        }

                        for (int k = 0; k < n; k++)
                        {
                            double apk = a[p, k], aqk = a[q, k];
                            a[p, k] = c * apk - s * aqk;
                            a[q, k] = s * apk + c * aqk;
                        }

                        for (int k = 0; k < n; k++)
                        {
                            double vkp = vectors[k, p], vkq = vectors[k, q];
                            vectors[k, p] = c * vkp - s * vkq;
                            vectors[k, q] = s * vkp + c * vkq;
                        }
                    }
                }
            }

            values = new double[n];
            for (int i = 0; i < n; i++) values[i] = a[i, i];
        }
    }
}
