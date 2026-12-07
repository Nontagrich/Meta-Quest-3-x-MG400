using UnityEngine;

namespace GemStore.Teleop
{
    /// <summary>
    /// Shader lookup that cannot return null on the headset. Shader.Find only finds shaders that are in the build: the URP Unlit shader is not
    /// referenced by any material in this project, so on device it was stripped and "new Material(Shader.Find(...))" threw, which stopped the
    /// Maintenance flow in Start (old panels stayed visible). The shader is now also in Graphics Settings -> Always Included Shaders; this is the second net.
    /// </summary>
    public static class FlowShaders
    {
        private static Shader unlit;
        private static bool warned;

        public static Shader Unlit()
        {
            if (unlit != null) return unlit;
            unlit = Shader.Find("Universal Render Pipeline/Unlit");
            if (unlit == null)
            {
                if (!warned) { warned = true; Debug.LogWarning("[Flow] URP Unlit shader missing in this build, using Sprites/Default."); }
                unlit = Shader.Find("Sprites/Default");
            }

            if (unlit == null) unlit = Shader.Find("UI/Default");
            return unlit;
        }

        public static Material UnlitMaterial(Color color)
        {
            var material = new Material(Unlit());
            material.color = color;
            return material;
        }
    }

    /// <summary>
    /// Build stamp shown on the Maintenance panels so a headset build can be recognised: UI version + build time.
    /// The time comes from Resources/BuildStamp.txt, written by the Editor build preprocessor (BuildStampWriter). In the Editor it says EDITOR.
    /// </summary>
    public static class BuildStamp
    {
        /// <summary>Bump when the Maintenance UI changes in a way you want to recognise on the headset.</summary>
        public const string UiVersion = "mt-5";

        private static string text;

        public static string Text
        {
            get
            {
                if (text != null) return text;
#if UNITY_EDITOR
                text = "Maintenance " + UiVersion + " | EDITOR";
#else
                var asset = Resources.Load<TextAsset>("BuildStamp");
                text = "Maintenance " + UiVersion + " | build " + (asset != null ? asset.text.Trim() : "unknown time");
#endif
                return text;
            }
        }
    }
}
