using UnityEngine;

namespace GemStore.Payment
{
    /// <summary>
    /// Holds the 3D gift-box preview on the counter top. Shows it (and keeps its box, ribbon and card in sync with
    /// the cart's gift choice) only while gift wrap is on and the cart has items.
    /// </summary>
    [DisallowMultipleComponent]
    public class GiftPreviewStand : MonoBehaviour
    {
        [SerializeField] private GiftWrapPreview preview;

        private void OnEnable()
        {
            CartManager.Instance.OnGiftChanged += Refresh;
            CartManager.Instance.OnCartChanged += Refresh;
            Refresh();
        }

        private void OnDisable()
        {
            if (CartManager.HasInstance)
            {
                CartManager.Instance.OnGiftChanged -= Refresh;
                CartManager.Instance.OnCartChanged -= Refresh;
            }
        }

        private void Refresh()
        {
            if (preview == null)
            {
                return;
            }

            CartManager cart = CartManager.Instance;
            bool show = cart.Gift.enabled && cart.Count > 0;
            preview.gameObject.SetActive(show);
            if (show)
            {
                preview.Apply(cart.Gift);
            }
        }
    }
}
