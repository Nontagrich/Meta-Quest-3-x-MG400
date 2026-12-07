using TMPro;
using UnityEngine;

namespace GemStore.Staff
{
    /// <summary>
    /// Read-only second face on the back of the staff screen, so the monitor never shows a bare black slab from the
    /// other side of the store. It mirrors the front: the idle / status message while no video plays, and a short
    /// "call in progress" line while the staff video is shown on the front.
    /// </summary>
    [DisallowMultipleComponent]
    public class StaffPanelBackFace : MonoBehaviour
    {
        [SerializeField, Tooltip("Front placeholder (logo + message). Active while no video is shown.")] private GameObject frontPlaceholder;
        [SerializeField] private TMP_Text frontMessage;
        [SerializeField] private TMP_Text backMessage;
        [SerializeField] private string inCallText = "Call in progress";

        private string lastText;

        private void LateUpdate()
        {
            if (backMessage == null)
            {
                return;
            }

            bool idle = frontPlaceholder == null || frontPlaceholder.activeInHierarchy;
            string text = idle && frontMessage != null ? frontMessage.text : inCallText;
            if (text != lastText)
            {
                lastText = text;
                backMessage.text = text;
            }
        }
    }
}
