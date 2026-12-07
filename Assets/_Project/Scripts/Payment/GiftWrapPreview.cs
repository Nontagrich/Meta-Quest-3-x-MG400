using TMPro;
using UnityEngine;

namespace GemStore.Payment
{
    /// <summary>
    /// Live 3D preview of the gift box: swaps materials for the chosen box style / ribbon colour and shows the
    /// message card next to the box. Box, Lid and Ribbon are separate children (kept apart so a later pack
    /// animation can move the Lid and untie the Ribbon independently).
    /// </summary>
    [DisallowMultipleComponent]
    public class GiftWrapPreview : MonoBehaviour
    {
        [SerializeField] private MeshRenderer boxRenderer;
        [SerializeField] private MeshRenderer lidRenderer;
        [SerializeField] private MeshRenderer[] ribbonRenderers = new MeshRenderer[0];

        [Tooltip("One material per GiftBoxStyle value: Classic, Velvet, Wooden.")]
        [SerializeField] private Material[] boxMaterials = new Material[3];
        [Tooltip("One material per GiftRibbonColor value: Gold, Red, White.")]
        [SerializeField] private Material[] ribbonMaterials = new Material[3];

        [SerializeField] private GameObject messageCardRoot;
        [SerializeField] private TextMeshPro messageText;

        /// <summary>The spinning part (Base, Lid and Ribbon); the message card is not under it.</summary>
        public Transform BoxRoot => boxRenderer != null ? boxRenderer.transform.parent : null;

        /// <summary>The lid, moved on its own by the pack animation.</summary>
        public Transform Lid => lidRenderer != null ? lidRenderer.transform : null;

        /// <summary>The group holding every ribbon part, scaled in by the pack animation.</summary>
        public Transform Ribbon => ribbonRenderers != null && ribbonRenderers.Length > 0 && ribbonRenderers[0] != null ? ribbonRenderers[0].transform.parent : null;

        /// <summary>Applies a gift choice to the preview at once (box style, ribbon colour, message card).</summary>
        public void Apply(GiftWrapOptions gift)
        {
            if (gift == null)
            {
                return;
            }

            ApplyBoxStyle(gift.boxStyle);
            ApplyRibbon(gift.ribbon);
            ApplyMessage(gift.message);
        }

        private void ApplyBoxStyle(GiftBoxStyle style)
        {
            int index = (int)style;
            if (boxMaterials == null || index < 0 || index >= boxMaterials.Length || boxMaterials[index] == null)
            {
                return;
            }

            if (boxRenderer != null)
            {
                boxRenderer.sharedMaterial = boxMaterials[index];
            }

            if (lidRenderer != null)
            {
                lidRenderer.sharedMaterial = boxMaterials[index];
            }
        }

        private void ApplyRibbon(GiftRibbonColor ribbon)
        {
            int index = (int)ribbon;
            if (ribbonMaterials == null || index < 0 || index >= ribbonMaterials.Length || ribbonMaterials[index] == null)
            {
                return;
            }

            foreach (MeshRenderer renderer in ribbonRenderers)
            {
                if (renderer != null)
                {
                    renderer.sharedMaterial = ribbonMaterials[index];
                }
            }
        }

        private void ApplyMessage(GiftMessage message)
        {
            bool showCard = message != GiftMessage.None;
            if (messageCardRoot != null)
            {
                messageCardRoot.SetActive(showCard);
            }

            if (showCard && messageText != null)
            {
                messageText.text = GiftWrapOptions.DisplayText(message);
            }
        }
    }
}
