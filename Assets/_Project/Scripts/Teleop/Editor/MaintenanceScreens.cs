using System.IO;
using UnityEditor;
using UnityEngine;

namespace GemStore.Teleop.EditorTools
{
    /// <summary>
    /// Takes one PNG of every panel of the Maintenance flow: it runs <see cref="MaintenanceSelfTest"/> with its gates
    /// on, renders the user's view at each gate into Docs/Maintenance_Screens/ and lets the test continue.
    /// Menu: GemStore/Maintenance/Capture panel screenshots. Editor only, nothing of this ships.
    /// </summary>
    [InitializeOnLoad]
    public static class MaintenanceScreens
    {
        private const string Flag = "GemStore.Screens";
        private const string Folder = "Docs/Maintenance_Screens";
        private static string lastGate = string.Empty;

        static MaintenanceScreens()
        {
            EditorApplication.update += Tick;
        }

        [MenuItem("GemStore/Maintenance/Capture panel screenshots")]
        public static void Capture()
        {
            if (Directory.Exists(Folder)) foreach (string old in Directory.GetFiles(Folder, "*.png")) File.Delete(old);
            Directory.CreateDirectory(Folder);
            UnityEditor.SceneManagement.EditorSceneManager.OpenScene(MaintenanceSceneBuilder.ScenePath,
                UnityEditor.SceneManagement.OpenSceneMode.Single);
            SessionState.SetBool(Flag, true);
            SessionState.SetBool("GemStore.SelfTest", true);
            EditorApplication.isPlaying = true;
        }

        private static void Tick()
        {
            if (!SessionState.GetBool(Flag, false)) return;
            if (!EditorApplication.isPlaying)
            {
                lastGate = string.Empty;
                return;
            }

            MaintenanceSelfTest.UseGates = true;
            string gate = MaintenanceSelfTest.WaitingAt;
            if (!string.IsNullOrEmpty(gate) && gate != lastGate)
            {
                lastGate = gate;
                if (!gate.EndsWith("-Right")) Shoot(gate);
                MaintenanceSelfTest.GoOn = true;
            }

            if (MaintenanceSelfTest.Finished)
            {
                SessionState.SetBool(Flag, false);
                EditorApplication.isPlaying = false;
                Debug.Log("[Screens] " + Directory.GetFiles(Folder, "*.png").Length + " screenshots in " + Folder);
            }
        }

        /// <summary>Renders what the technician sees (the XR camera's pose) to a PNG. The passthrough is black here:
        /// in the Editor there is no camera feed, so the background is filled with a dark colour instead.</summary>
        private static void Shoot(string name)
        {
            Camera main = Camera.main;
            if (main == null) return;
            var go = new GameObject("ScreenshotCamera");
            var shot = go.AddComponent<Camera>();
            shot.CopyFrom(main);
            go.transform.SetPositionAndRotation(main.transform.position, main.transform.rotation);
            shot.clearFlags = CameraClearFlags.SolidColor;
            shot.backgroundColor = new Color(0.07f, 0.08f, 0.11f, 1f);
            shot.fieldOfView = 62f;
            shot.nearClipPlane = 0.05f;
            shot.targetDisplay = 0;

            var texture = new RenderTexture(1280, 720, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
            shot.targetTexture = texture;
            shot.Render();
            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = texture;
            var image = new Texture2D(1280, 720, TextureFormat.RGB24, false);
            image.ReadPixels(new Rect(0, 0, 1280, 720), 0, 0);
            image.Apply();
            RenderTexture.active = previous;

            Directory.CreateDirectory(Folder);
            File.WriteAllBytes(Path.Combine(Folder, name + ".png"), image.EncodeToPNG());
            shot.targetTexture = null;
            Object.DestroyImmediate(texture);
            Object.DestroyImmediate(image);
            Object.DestroyImmediate(go);
            Debug.Log("[Screens] " + name + ".png");
        }
    }
}
