using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace GemStore.Teleop
{
    /// <summary>
    /// The accepted set-up of Maintenance: the transform Unity tracking space (metres) to robot frame (mm) and the 4 work-area corners.
    /// Stored on the headset (persistentDataPath) relative to the tracking space, so it survives restarts of the app.
    /// </summary>
    public static class WorkCalibration
    {
        [Serializable]
        private class Saved
        {
            public float[] matrix;        // 16 floats, column-major (Matrix4x4 indexer order m[i])
            public float[] corners;       // x0,y0,x1,y1,... (robot mm)
            public float rms;
        }

        public const string FileName = "work_calibration.json";

        public static string Path0 => Path.Combine(Application.persistentDataPath, FileName);

        public static bool Exists => File.Exists(Path0);

        public static void Save(RobotFrame frame, IList<Vector2> corners, float rms)
        {
            var saved = new Saved { matrix = new float[16], corners = new float[corners.Count * 2], rms = rms };
            for (int i = 0; i < 16; i++) saved.matrix[i] = frame.UnityToRobot[i];
            for (int i = 0; i < corners.Count; i++) { saved.corners[2 * i] = corners[i].x; saved.corners[2 * i + 1] = corners[i].y; }
            File.WriteAllText(Path0, JsonUtility.ToJson(saved));
        }

        public static bool TryLoad(out RobotFrame frame, out List<Vector2> corners, out float rms)
        {
            frame = null;
            corners = null;
            rms = 0f;
            try
            {
                if (!File.Exists(Path0)) return false;
                Saved saved = JsonUtility.FromJson<Saved>(File.ReadAllText(Path0));
                if (saved == null || saved.matrix == null || saved.matrix.Length != 16 || saved.corners == null || saved.corners.Length < 6) return false;
                var m = new Matrix4x4();
                for (int i = 0; i < 16; i++) m[i] = saved.matrix[i];
                frame = RobotFrame.FromMatrix(m, new float[0]);
                corners = new List<Vector2>();
                for (int i = 0; i + 1 < saved.corners.Length; i += 2) corners.Add(new Vector2(saved.corners[i], saved.corners[i + 1]));
                rms = saved.rms;
                return true;
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[Maintenance] Saved calibration unreadable: " + exception.Message);
                return false;
            }
        }

        public static void Delete()
        {
            try { if (File.Exists(Path0)) File.Delete(Path0); }
            catch (Exception) { /* nothing to do */ }
        }
    }
}
