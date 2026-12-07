using System.Collections;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;
using UnityEngine.XR.Interaction.Toolkit.Inputs;
using UnityEngine.XR.Interaction.Toolkit.Locomotion;
using UnityEngine.XR.Interaction.Toolkit.Locomotion.Movement;
using UnityEngine.XR.Interaction.Toolkit.Locomotion.Turning;

namespace GemStore.Showcase
{
    /// <summary>
    /// Locomotion rules per scene, applied automatically at every scene load (no scene object needed, also on the headset).
    /// A (primary button) is used by the app (calibration capture, pick), so the XRI Starter Assets Jump must never fire.
    ///   Maintenance: ALL locomotion off (moving the XR Origin breaks the AR calibration; only head / hand tracking moves the view).
    ///   Storefront : continuous move (head-relative) + Snap Turn + gravity; no jump, no teleport, no continuous turn, no climb, no grab-move.
    ///   other scenes (Mode Select): only Jump is off.
    /// The providers are only disabled, not deleted. The Samples folder is not modified.
    /// </summary>
    public static class LocomotionPolicy
    {
        public const string MaintenanceScene = "Maintenance";
        public const string StorefrontScene = "Storefront";

        public const float StorefrontMoveSpeed = 1.5f;
        public const float StorefrontSnapTurnDegrees = 45f;

        private static LocomotionPolicyRunner runner;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            runner = null;
            SceneManager.sceneLoaded -= OnSceneLoaded;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Init()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneLoaded += OnSceneLoaded;
            Begin(SceneManager.GetActiveScene());
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode) => Begin(scene);

        private static void Begin(Scene scene)
        {
            if (runner == null)
            {
                var go = new GameObject("LocomotionPolicyRunner") { hideFlags = HideFlags.HideAndDontSave };
                Object.DontDestroyOnLoad(go);
                runner = go.AddComponent<LocomotionPolicyRunner>();
            }

            runner.Restart(scene.name);
        }

        /// <summary>True when this provider type is allowed to stay enabled in the scene.</summary>
        public static bool IsAllowed(string sceneName, LocomotionProvider provider)
        {
            string type = provider.GetType().Name;
            if (type.Contains("Jump")) return false; // never: A is used by the app
            if (sceneName == MaintenanceScene) return false;
            if (sceneName == StorefrontScene)
            {
                // exact names: DynamicMoveProvider must pass, but GrabMoveProvider / TwoHandedGrabMoveProvider
                // ("...Move...") and ContinuousTurnProvider ("...Turn...") must not.
                return type == "SnapTurnProvider" || type == "GravityProvider" || type == "DynamicMoveProvider" || type == "ContinuousMoveProvider";
            }
            return true;
        }

        /// <summary>Disables the providers and the Jump input actions for the scene. Returns how many providers were switched off.</summary>
        public static int Apply(string sceneName)
        {
            int switchedOff = 0;
            foreach (LocomotionProvider provider in Object.FindObjectsByType<LocomotionProvider>(FindObjectsInactive.Include))
            {
                if (provider.enabled && !IsAllowed(sceneName, provider))
                {
                    provider.enabled = false;
                    switchedOff++;
                    continue;
                }

                if (sceneName != StorefrontScene) continue;
                switch (provider)
                {
                    case ContinuousMoveProvider move:
                        move.moveSpeed = StorefrontMoveSpeed;
                        break;
                    case SnapTurnProvider snapTurn:
                        snapTurn.turnAmount = StorefrontSnapTurnDegrees;
                        break;
                }
            }

            // the Starter Assets bind Jump to {PrimaryButton} (A): switch the action itself off too
            foreach (InputActionManager manager in Object.FindObjectsByType<InputActionManager>(FindObjectsInactive.Include))
            {
                if (manager.actionAssets == null) continue;
                foreach (InputActionAsset asset in manager.actionAssets)
                {
                    if (asset == null) continue;
                    foreach (InputActionMap map in asset.actionMaps)
                    {
                        if (!map.name.Contains("Locomotion")) continue;
                        InputAction jump = map.FindAction("Jump", false);
                        if (jump != null && jump.enabled) jump.Disable();
                    }
                }
            }

            return switchedOff;
        }
    }

    /// <summary>Re-applies the policy for a few seconds after a scene load (the XR rig and its providers can enable late).</summary>
    public class LocomotionPolicyRunner : MonoBehaviour
    {
        private Coroutine routine;
        private string currentScene;

        public void Restart(string sceneName)
        {
            currentScene = sceneName;
            if (routine != null) StopCoroutine(routine);
            routine = StartCoroutine(Run(sceneName));
        }

        private IEnumerator Run(string sceneName)
        {
            LocomotionPolicy.Apply(sceneName);
            foreach (float wait in new[] { 0.1f, 0.5f, 1.5f, 4f })
            {
                yield return new WaitForSecondsRealtime(wait);
                LocomotionPolicy.Apply(sceneName);
            }

            routine = null;
        }

#if UNITY_EDITOR
        // Debug-only, Simulator is awkward to read state from: F9 logs every provider's enabled/speed/turn,
        // F10 snaps the player back onto the standing spot (StoreRecenter) if move/turn walked it somewhere awkward.
        private void Update()
        {
            if (currentScene != LocomotionPolicy.StorefrontScene || Keyboard.current == null) return;

            if (Keyboard.current.f9Key.wasPressedThisFrame)
            {
                foreach (LocomotionProvider provider in Object.FindObjectsByType<LocomotionProvider>(FindObjectsInactive.Include))
                {
                    string extra = provider switch
                    {
                        ContinuousMoveProvider move => $" moveSpeed={move.moveSpeed}",
                        SnapTurnProvider snapTurn => $" turnAmount={snapTurn.turnAmount}",
                        _ => ""
                    };
                    Debug.Log($"[LocomotionPolicy] {provider.GetType().Name} enabled={provider.enabled}{extra}");
                }
            }

            if (Keyboard.current.f10Key.wasPressedThisFrame)
            {
                StoreRecenter.Instance?.Recenter();
            }
        }
#endif
    }
}
