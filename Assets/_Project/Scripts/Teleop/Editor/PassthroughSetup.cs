using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features.Meta;

namespace GemStore.Teleop
{
    /// <summary>
    /// One-click Mixed Reality (passthrough) setup. Menu: GemStore/Passthrough/Set Up Project + Maintenance.
    ///   - Android OpenXR: "Meta Quest: Camera (Passthrough)" + "Meta Quest: Session" features on (camera image capture stays off: no camera permission)
    ///   - open scene: AR Session, PassthroughMode, AR Camera Manager on the main camera, solid (0,0,0,0) background, post-processing off, no skybox
    /// Run it in Maintenance (passthrough on). In Storefront run "Add Passthrough Option To Storefront" (off by default, tick it to try MR).
    /// </summary>
    public static class PassthroughSetup
    {
        [MenuItem("GemStore/Passthrough/Set Up Project + Maintenance")]
        public static void SetUpMaintenance()
        {
            Debug.Log(EnableFeatures());
            Debug.Log(SetUpScene("Assets/_Project/Scenes/Maintenance.unity", true));
        }

        [MenuItem("GemStore/Passthrough/Add Passthrough Option To Storefront")]
        public static void SetUpStorefront()
        {
            Debug.Log(SetUpScene("Assets/_Project/Scenes/Storefront.unity", false));
        }

        /// <summary>Same list as Project Settings > XR Plug-in Management > Project Validation (Android).</summary>
        [MenuItem("GemStore/Passthrough/Validate Android")]
        public static void ValidateAndroid() => Debug.Log(ValidationReport());

        public static string ValidationReport()
        {
            var sb = new StringBuilder();
            var property = typeof(Unity.XR.CoreUtils.Editor.BuildValidator).GetProperty("PlatformRules",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var rules = property?.GetValue(null) as System.Collections.Generic.Dictionary<BuildTargetGroup, System.Collections.Generic.List<Unity.XR.CoreUtils.Editor.BuildValidationRule>>;
            if (rules == null || !rules.TryGetValue(BuildTargetGroup.Android, out var list)) return "No Android validation rules registered.";
            int failed = 0;
            foreach (var rule in list)
            {
                if (!rule.IsRuleEnabled.Invoke()) continue;
                if (rule.CheckPredicate != null && rule.CheckPredicate.Invoke()) continue;
                failed++;
                sb.AppendLine((rule.Error ? "ERROR " : "warn  ") + rule.Category + ": " + rule.Message);
            }

            return "Android project validation: " + failed + " issue(s), " + list.Count + " rules.\n" + sb;
        }

        public static string EnableFeatures()
        {
            var sb = new StringBuilder();
            OpenXRSettings settings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Android);
            if (settings == null) return "OpenXR Android settings not found.";
            Enable<ARCameraFeature>(settings, sb);
            Enable<ARSessionFeature>(settings, sb);
            Enable<UnityEngine.XR.OpenXR.Features.CompositionLayers.OpenXRCompositionLayersFeature>(settings, sb); // creates the OpenXR layer provider: without it no passthrough layer is submitted
            AssetDatabase.SaveAssets();
            return sb.ToString();
        }

        private static void Enable<T>(OpenXRSettings settings, StringBuilder sb) where T : UnityEngine.XR.OpenXR.Features.OpenXRFeature
        {
            var feature = settings.GetFeature<T>();
            if (feature == null) { sb.AppendLine(typeof(T).Name + ": not found"); return; }
            if (!feature.enabled) { feature.enabled = true; EditorUtility.SetDirty(feature); sb.AppendLine(typeof(T).Name + ": enabled"); }
            else sb.AppendLine(typeof(T).Name + ": already on");
        }

        /// <summary>Sets up the scene at the path (opens it, saves it). passthroughOn = the PassthroughMode default.</summary>
        public static string SetUpScene(string path, bool passthroughOn)
        {
            Scene scene = SceneManager.GetActiveScene();
            if (scene.path != path) scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
            var sb = new StringBuilder(scene.name + ": ");

            var session = Object.FindAnyObjectByType<ARSession>(FindObjectsInactive.Include);
            if (session == null)
            {
                var go = new GameObject("AR Session");
                session = go.AddComponent<ARSession>();
                sb.Append("AR Session added; ");
            }
            else sb.Append("AR Session exists; ");

            if (!passthroughOn && session.enabled) { session.enabled = false; sb.Append("AR Session disabled (option off); "); }
            var mode = Object.FindAnyObjectByType<PassthroughMode>(FindObjectsInactive.Include);
            if (mode == null)
            {
                mode = session.gameObject.AddComponent<PassthroughMode>();
                mode.passthroughOn = passthroughOn;
                sb.Append("PassthroughMode added (on=" + passthroughOn + "); ");
            }
            else sb.Append("PassthroughMode exists (on=" + mode.passthroughOn + "); ");

            Camera cam = Camera.main;
            if (cam != null && passthroughOn)
            {
                if (cam.GetComponent<ARCameraManager>() == null) { cam.gameObject.AddComponent<ARCameraManager>(); sb.Append("ARCameraManager added; "); }
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0f, 0f, 0f, 0f);
                var data = cam.GetComponent<UnityEngine.Rendering.Universal.UniversalAdditionalCameraData>();
                if (data != null) data.renderPostProcessing = false;
                EditorUtility.SetDirty(cam);
                sb.Append("camera solid (0,0,0,0), post off; ");
            }

            if (passthroughOn)
            {
                RenderSettings.skybox = null;
                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientLight = new Color(0.5f, 0.5f, 0.5f, 1f);
                sb.Append("skybox removed (flat ambient); ");
            }

            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            sb.Append("saved.");
            return sb.ToString();
        }
    }
}
