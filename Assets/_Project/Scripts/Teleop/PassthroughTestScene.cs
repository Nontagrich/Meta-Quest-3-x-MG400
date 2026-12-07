using TMPro;
using UnityEngine;

namespace GemStore.Teleop
{
    /// <summary>
    /// Test_Passthrough scene only: a head-locked status text (world space canvas + TextMeshPro) with the same passthrough status line as
    /// Maintenance (AR state, clear alpha, SSAO, blend mode, passthrough layer). The scene has one cube 1 m in front of the start position.
    /// If the room is black here too, the cause is the project/OpenXR/URP settings, not the Maintenance scene.
    /// </summary>
    public class PassthroughTestScene : MonoBehaviour
    {
        private Transform root;
        private TextMeshProUGUI text;
        private float nextText;

        private void Start()
        {
            var go = new GameObject("StatusCanvas", typeof(Canvas));
            root = go.transform;
            var canvas = go.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            var rect = (RectTransform)go.transform;
            rect.sizeDelta = new Vector2(1000f, 220f);
            rect.localScale = Vector3.one * 0.001f; // 1000 px = 1 m

            var tgo = new GameObject("Text", typeof(RectTransform));
            tgo.transform.SetParent(go.transform, false);
            text = tgo.AddComponent<TextMeshProUGUI>();
            text.fontSize = 34f;
            text.alignment = TextAlignmentOptions.Center;
            text.textWrappingMode = TextWrappingModes.Normal;
            text.color = Color.white;
            var trect = (RectTransform)tgo.transform;
            trect.anchorMin = Vector2.zero;
            trect.anchorMax = Vector2.one;
            trect.offsetMin = trect.offsetMax = Vector2.zero;
        }

        private void LateUpdate()
        {
            var cam = Camera.main;
            if (cam == null || root == null) return;
            Transform ct = cam.transform;
            Vector3 flat = Vector3.ProjectOnPlane(ct.forward, Vector3.up);
            if (flat.sqrMagnitude < 0.01f) flat = Vector3.forward;
            flat.Normalize();
            root.SetPositionAndRotation(ct.position + flat * 0.7f + Vector3.down * 0.3f, Quaternion.LookRotation(flat, Vector3.up));
            if (Time.unscaledTime < nextText) return;
            nextText = Time.unscaledTime + 0.5f;
            text.text = "Test_Passthrough | " + PassthroughMode.StatusLine() + " | " + BuildStamp.Text;
        }
    }
}
