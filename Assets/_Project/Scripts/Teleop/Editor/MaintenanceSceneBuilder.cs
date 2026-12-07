using System.Collections.Generic;
using System.IO;
using GemStore.Network;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.UI;

namespace GemStore.Teleop.EditorTools
{
    /// <summary>
    /// Builds the Maintenance scene from scratch: XR Origin (Starter Assets rig) + AR Session / Camera Manager (passthrough), nothing else.
    /// No environment, no skybox, no floor, no light. Menu: GemStore/Maintenance/Build Maintenance Scene.
    /// </summary>
    public static class MaintenanceSceneBuilder
    {
        public const string ScenePath = "Assets/_Project/Scenes/Maintenance.unity";
        private const string RigGuid = "f6336ac4ac8b4d34bc5072418cdc62a0";
        private const string LinkConfigPath = "Assets/_Project/Data/RobotLinkConfig.asset";

        [MenuItem("GemStore/Maintenance/Build Maintenance Scene")]
        public static void BuildMenu() => Debug.Log(Build());

        public static string Build()
        {
            string rigPath = AssetDatabase.GUIDToAssetPath(RigGuid);
            var rigPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(rigPath);
            if (rigPrefab == null) return "XR Origin (XR Rig) prefab not found (guid " + RigGuid + ").";

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            var rig = (GameObject)PrefabUtility.InstantiatePrefab(rigPrefab);
            rig.name = "XR Origin (XR Rig)";
            DisableLocomotion(rig);

            if (Object.FindAnyObjectByType<XRInteractionManager>() == null)
                new GameObject("XR Interaction Manager").AddComponent<XRInteractionManager>();

            var eventSystem = new GameObject("EventSystem", typeof(EventSystem), typeof(XRUIInputModule));
            eventSystem.transform.SetAsLastSibling();

            var linkGo = new GameObject("RobotLink");
            var link = linkGo.AddComponent<RobotLink>();
            var config = AssetDatabase.LoadAssetAtPath<RobotLinkConfig>(LinkConfigPath);
            if (config != null)
            {
                var so = new SerializedObject(link);
                so.FindProperty("config").objectReferenceValue = config;
                so.ApplyModifiedPropertiesWithoutUndo();
            }

            new GameObject("MaintenanceFlow").AddComponent<MaintenanceFlow>();

            Directory.CreateDirectory(Path.GetDirectoryName(ScenePath));
            EditorSceneManager.SaveScene(scene, ScenePath);

            string passthrough = PassthroughSetup.SetUpScene(ScenePath, true);
            string list = SetBuildScenes();
            return "Maintenance scene built: " + ScenePath + "\n" + passthrough + "\n" + list;
        }

        public const string TestScenePath = "Assets/_Project/Scenes/Tests/Test_Passthrough.unity";

        [MenuItem("GemStore/Passthrough/Build Test_Passthrough scene (first in build list)")]
        public static void BuildTestMenu() => Debug.Log(BuildTestPassthrough());

        [MenuItem("GemStore/Passthrough/Remove Test_Passthrough from build list")]
        public static void RemoveTestMenu() => Debug.Log(SetBuildScenes());

        /// <summary>Minimal passthrough test: XR Origin, AR Session + AR Camera Manager, transparent background, one cube, the status line.</summary>
        public static string BuildTestPassthrough()
        {
            var rigPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(RigGuid));
            if (rigPrefab == null) return "XR Origin (XR Rig) prefab not found (guid " + RigGuid + ").";

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var rig = (GameObject)PrefabUtility.InstantiatePrefab(rigPrefab);
            rig.name = "XR Origin (XR Rig)";
            if (Object.FindAnyObjectByType<XRInteractionManager>() == null)
                new GameObject("XR Interaction Manager").AddComponent<XRInteractionManager>();

            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = "Test Cube";
            cube.transform.position = new Vector3(0f, 1.2f, 1.2f);
            cube.transform.localScale = Vector3.one * 0.25f;
            Object.DestroyImmediate(cube.GetComponent<Collider>());

            new GameObject("PassthroughTestScene").AddComponent<PassthroughTestScene>();

            Directory.CreateDirectory(Path.GetDirectoryName(TestScenePath));
            EditorSceneManager.SaveScene(scene, TestScenePath);
            string passthrough = PassthroughSetup.SetUpScene(TestScenePath, true);

            var list = new List<EditorBuildSettingsScene> { new EditorBuildSettingsScene(TestScenePath, true) };
            foreach (var s in EditorBuildSettings.scenes)
                if (s.path != TestScenePath) list.Add(s);
            EditorBuildSettings.scenes = list.ToArray();
            return "Test scene built: " + TestScenePath + "\n" + passthrough + "\nBuild list (Test first): " + string.Join(", ", System.Array.ConvertAll(EditorBuildSettings.scenes, x => x.path));
        }

        /// <summary>
        /// Maintenance is a standing-still mode: no move, turn, teleport, jump or climb. The Starter Assets rig ships
        /// a "Locomotion" child with all of that; it is switched off so a stick push can never walk the user away
        /// from the robot while the arm follows their hand.
        /// </summary>
        private static void DisableLocomotion(GameObject rig)
        {
            foreach (Transform child in rig.GetComponentsInChildren<Transform>(true))
            {
                if (child.name != "Locomotion") continue;
                child.gameObject.SetActive(false);
                Debug.Log("[Maintenance] locomotion switched off in this scene.");
            }

            foreach (var provider in rig.GetComponentsInChildren<UnityEngine.XR.Interaction.Toolkit.Locomotion.LocomotionProvider>(true))
                provider.enabled = false;
        }

        /// <summary>Build list: Mode Select, Storefront, Maintenance (the old scene lives in Legacy and is not in the build).</summary>
        public static string SetBuildScenes()
        {
            var wanted = new[] { "Assets/_Project/Scenes/ModeSelect.unity", "Assets/_Project/Scenes/Storefront.unity", ScenePath };
            var scenes = new List<EditorBuildSettingsScene>();
            foreach (string path in wanted)
            {
                if (!File.Exists(path)) return "Missing scene " + path;
                scenes.Add(new EditorBuildSettingsScene(path, true));
            }

            EditorBuildSettings.scenes = scenes.ToArray();
            return "Build scenes: " + string.Join(", ", wanted);
        }
    }
}
