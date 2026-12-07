using System.Text;
using Unity.XR.CompositionLayers.Services;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

namespace GemStore.Teleop
{
    /// <summary>
    /// Mixed reality (passthrough) for a scene on the Meta Quest. Maintenance: on. Storefront: optional (tick "Passthrough On").
    /// Needs the Unity OpenXR: Meta package with the "Meta Quest: Camera (Passthrough)" feature enabled (Android OpenXR settings).
    /// What it guarantees at run time (so a scene saved without them still works on the headset):
    ///   - an AR Session exists in the scene
    ///   - the main camera has an AR Camera Manager, clears to Solid Color (0,0,0,0) and has post-processing off
    ///   - no skybox is rendered (flat black ambient)
    /// With Passthrough On = false nothing is touched (the normal opaque scene).
    /// </summary>
    [DefaultExecutionOrder(-100)]
    public class PassthroughMode : MonoBehaviour
    {
        [Tooltip("Render the real room behind the app (passthrough). Off = normal opaque scene.")]
        public bool passthroughOn = true;

        private ARSession session;
        private ARCameraManager cameraManager;
        private Camera cam;
        private float nextFind;

        public static PassthroughMode Instance { get; private set; }

        private void Awake()
        {
            Instance = this;
            if (passthroughOn) Apply();
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        private void Update()
        {
            if (!passthroughOn) return;
            // the XR rig can appear a bit late: keep the camera setup right for the first seconds, then check twice a second
            if (Time.unscaledTime < nextFind) return;
            nextFind = Time.unscaledTime + (Time.unscaledTime < 5f ? 0.2f : 2f);
            Apply();

            // log every change, so adb logcat shows when the session / camera subsystem / passthrough layer come up (or never do)
            string diag = DiagLine();
            if (diag != lastDiag)
            {
                lastDiag = diag;
                Debug.Log("[Passthrough] " + diag + " | running=" + IsRunning(out string why) + (string.IsNullOrEmpty(why) ? "" : " (" + why + ")"));
            }
        }

        private string lastDiag;
        private bool loggedCamera;

        /// <summary>Idempotent: safe to call every frame.</summary>
        public void Apply()
        {
            if (session == null)
            {
                session = FindAnyObjectByType<ARSession>(FindObjectsInactive.Include);
                if (session == null)
                {
                    var go = new GameObject("AR Session");
                    session = go.AddComponent<ARSession>();
                }
            }

            if (!session.enabled) session.enabled = true; // a scene can ship it disabled while the option is off

            if (cam == null) cam = Camera.main;
            if (cam == null) return;

            if (cameraManager == null)
            {
                cameraManager = cam.GetComponent<ARCameraManager>();
                if (cameraManager == null) cameraManager = cam.gameObject.AddComponent<ARCameraManager>();
            }

            if (!cameraManager.enabled) cameraManager.enabled = true; // enabled = passthrough on (Meta docs); never leave it off
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0f, 0f, 0f, 0f);
            var data = cam.GetUniversalAdditionalCameraData();
            if (data != null && data.renderPostProcessing) data.renderPostProcessing = false;
            cam.allowHDR = false; // an HDR target without alpha would turn the passthrough black
            if (!loggedCamera)
            {
                loggedCamera = true; // once at startup; the diagnostics line below logs again only when something changes
                Debug.Log("[Passthrough] camera clear=" + cam.clearFlags + " alpha=" + cam.backgroundColor.a.ToString("F2") + " hdr=" + cam.allowHDR
                          + " post=" + (data != null && data.renderPostProcessing) + " SSAO=" + (SsaoEnabled() ? "yes" : "no") + " skybox=" + (RenderSettings.skybox != null ? "yes" : "none"));
            }

            // nothing opaque behind the scene
            if (RenderSettings.skybox != null) RenderSettings.skybox = null;
            if (RenderSettings.ambientMode == AmbientMode.Skybox)
            {
                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientLight = new Color(0.5f, 0.5f, 0.5f, 1f);
            }
        }

        /// <summary>True when the passthrough camera is really running. why = the reason when it is not.</summary>
        public static bool IsRunning(out string why)
        {
            var mode = Instance;
            if (mode == null) { why = "PassthroughMode is missing in this scene."; return false; }
            if (!mode.passthroughOn) { why = "Passthrough is switched off in this scene."; return false; }
            if (ARSession.state < ARSessionState.Ready) { why = "AR session is " + ARSession.state + " (needs the OpenXR Meta + AR Foundation features)."; return false; }
            ARCameraManager camMgr = mode.cameraManager;
            if (camMgr == null) { why = "The main camera has no AR Camera Manager."; return false; }
            XRCameraSubsystem subsystem = camMgr.subsystem;
            if (subsystem == null) { why = "No camera subsystem: enable \"Meta Quest: Camera (Passthrough)\" in the OpenXR Android settings."; return false; }
            if (!subsystem.running) { why = "The camera subsystem is not running yet."; return false; }
            if (!camMgr.enabled) { why = "The AR Camera Manager is disabled."; return false; }
            if (!HasPassthroughLayer()) { why = "No passthrough layer: enable \"Composition Layers Support\" in the OpenXR Android settings."; return false; }
            why = string.Empty;
            return true;
        }

        /// <summary>True when the XR Composition Layers manager has the OpenXR layer provider and a Meta passthrough layer (what the runtime logs as numLayers).</summary>
        public static bool HasPassthroughLayer()
        {
            var manager = CompositionLayerManager.Instance;
            if (manager == null || manager.LayerProvider == null) return false;
            foreach (var layer in manager.CompositionLayers)
                if (layer != null && layer.LayerData != null && layer.LayerData.GetType().Name.Contains("Passthrough")) return true;
            return false;
        }

        private static string LayerProviderText()
        {
            var manager = CompositionLayerManager.Instance;
            return manager == null ? "no manager" : manager.LayerProvider == null ? "no provider" : manager.LayerProvider.GetType().Name;
        }

        /// <summary>Everything that decides if the passthrough layer exists, in one line (status label and log).</summary>
        public static string DiagLine()
        {
            var mode = Instance;
            var session = FindAnyObjectByType<ARSession>(FindObjectsInactive.Include);
            ARCameraManager camMgr = mode != null ? mode.cameraManager : null;
            XRCameraSubsystem camSub = camMgr != null ? camMgr.subsystem : null;
            var sb = new StringBuilder();
            sb.Append("session ").Append(ARSession.state).Append('/').Append(ARSession.notTrackingReason);
            sb.Append(" sessionSub ").Append(session == null ? "no ARSession" : !session.enabled ? "ARSession disabled" : session.subsystem == null ? "none" : session.subsystem.running ? "running" : "stopped");
            sb.Append(" | camMgr ").Append(camMgr == null ? "none" : camMgr.enabled ? "on" : "OFF");
            sb.Append(" camSub ").Append(camSub == null ? "none" : camSub.running ? "running" : "stopped");
            sb.Append(" | blend ").Append(BlendModeText());
            sb.Append(" | layer provider ").Append(LayerProviderText());
            sb.Append(" ptLayer ").Append(HasPassthroughLayer() ? "yes" : "NO");
            return sb.ToString();
        }

        /// <summary>OpenXR environment blend mode as the runtime has it now (Opaque / Additive / AlphaBlend). AlphaBlend or Additive = passthrough can show.</summary>
        public static string BlendModeText()
        {
#if UNITY_EDITOR
            // the native call crashes the Editor when no OpenXR runtime is running (Play Mode without a headset): never call it there
            return "n/a (editor)";
#else
            try
            {
                var loader = UnityEngine.XR.Management.XRGeneralSettings.Instance != null && UnityEngine.XR.Management.XRGeneralSettings.Instance.Manager != null
                    ? UnityEngine.XR.Management.XRGeneralSettings.Instance.Manager.activeLoader : null;
                if (!(loader is UnityEngine.XR.OpenXR.OpenXRLoaderBase) || ARSession.state < ARSessionState.Ready) return "n/a (no OpenXR session)";
                var method = typeof(UnityEngine.XR.OpenXR.Features.OpenXRFeature).GetMethod("GetEnvironmentBlendMode",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                if (method == null) return "n/a";
                return method.Invoke(null, null).ToString();
            }
            catch (System.Exception) { return "n/a"; }
#endif
        }

        /// <summary>"created" when the Meta camera subsystem (= the passthrough layer) is running, else why not.</summary>
        public static string LayerText()
        {
            var mode = Instance;
            ARCameraManager camMgr = mode != null ? mode.cameraManager : null;
            if (camMgr == null) return "no (no AR Camera Manager)";
            if (!camMgr.enabled) return "no (manager disabled)";
            XRCameraSubsystem subsystem = camMgr.subsystem;
            if (subsystem == null) return "no (no subsystem)";
            return subsystem.running ? "created" : "no (subsystem stopped)";
        }

        /// <summary>Camera clear alpha, "0.00" when the passthrough can show through.</summary>
        public static string ClearAlphaText()
        {
            var mode = Instance;
            Camera c = mode != null && mode.cam != null ? mode.cam : Camera.main;
            return c == null ? "?" : c.backgroundColor.a.ToString("F2");
        }

        /// <summary>True when any active Screen Space Ambient Occlusion feature is in the renderers of the current URP asset.</summary>
        public static bool SsaoEnabled()
        {
            var asset = UniversalRenderPipeline.asset;
            if (asset == null) return false;
            var field = typeof(UniversalRenderPipelineAsset).GetField("m_RendererDataList", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var list = field != null ? field.GetValue(asset) as ScriptableRendererData[] : null;
            if (list == null) return false;
            foreach (var data in list)
            {
                var ur = data as UniversalRendererData;
                if (ur == null) continue;
                foreach (var f in ur.rendererFeatures)
                    if (f != null && f.isActive && f.GetType().Name.Contains("AmbientOcclusion")) return true;
            }
            return false;
        }

        /// <summary>One line for the corner debug label (works in device builds).</summary>
        public static string StatusLine()
        {
            var sb = new StringBuilder();
            var mode = Instance;
            if (mode == null) return "MR: PassthroughMode missing in scene";
            if (!mode.passthroughOn) return "MR: passthrough off";

            sb.Append("AR ").Append(ARSession.state);
            var camMgr = mode.cameraManager;
            XRCameraSubsystem subsystem = camMgr != null ? camMgr.subsystem : null;
            sb.Append(" | cam ").Append(camMgr == null ? "no manager" : subsystem == null ? "no subsystem" : subsystem.running ? "running" : "stopped");
            Camera c = mode.cam != null ? mode.cam : Camera.main;
            sb.Append(" | clear alpha ").Append(ClearAlphaText());
            sb.Append(" | SSAO ").Append(SsaoEnabled() ? "yes" : "no");
            sb.Append(" | ").Append(DiagLine());
            return sb.ToString();
        }
    }
}
