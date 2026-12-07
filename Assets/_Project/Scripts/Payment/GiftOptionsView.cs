using UnityEngine;
using UnityEngine.UI;

namespace GemStore.Payment
{
    /// <summary>
    /// Right-hand column of the cart panel, shown while "Gift wrap this order" is on: box style, ribbon colour and
    /// message card buttons. Each tap goes straight to <see cref="CartManager"/>; the selected button of each group
    /// shows its gold ring.
    /// </summary>
    [DisallowMultipleComponent]
    public class GiftOptionsView : MonoBehaviour
    {
        private static readonly GiftBoxStyle[] Styles = { GiftBoxStyle.Classic, GiftBoxStyle.Velvet, GiftBoxStyle.Wooden };
        private static readonly GiftRibbonColor[] Ribbons = { GiftRibbonColor.Gold, GiftRibbonColor.Red, GiftRibbonColor.White };
        private static readonly GiftMessage[] Messages =
        {
            GiftMessage.HappyBirthday, GiftMessage.HappyAnniversary, GiftMessage.Congratulations, GiftMessage.ThankYou, GiftMessage.None
        };

        [SerializeField] private Button[] styleButtons = new Button[0];
        [SerializeField, Tooltip("Selection ring of each button, same order as the buttons. Only the picked one is active.")]
        private GameObject[] styleRings = new GameObject[0];
        [SerializeField] private Button[] ribbonButtons = new Button[0];
        [SerializeField] private GameObject[] ribbonRings = new GameObject[0];
        [SerializeField] private Button[] messageButtons = new Button[0];
        [SerializeField] private GameObject[] messageRings = new GameObject[0];

        private void Awake()
        {
            for (int i = 0; i < styleButtons.Length; i++)
            {
                GiftBoxStyle style = Styles[i];
                styleButtons[i].onClick.AddListener(() => CartManager.Instance.SetGiftBoxStyle(style));
            }

            for (int i = 0; i < ribbonButtons.Length; i++)
            {
                GiftRibbonColor ribbon = Ribbons[i];
                ribbonButtons[i].onClick.AddListener(() => CartManager.Instance.SetGiftRibbon(ribbon));
            }

            for (int i = 0; i < messageButtons.Length; i++)
            {
                GiftMessage message = Messages[i];
                messageButtons[i].onClick.AddListener(() => CartManager.Instance.SetGiftMessage(message));
            }
        }

        private void OnEnable()
        {
            CartManager.Instance.OnGiftChanged += Refresh;
            CartManager.Instance.OnLockChanged += Refresh;
            Refresh();
        }

        private void OnDisable()
        {
            if (CartManager.HasInstance)
            {
                CartManager.Instance.OnGiftChanged -= Refresh;
                CartManager.Instance.OnLockChanged -= Refresh;
            }
        }

        private void Refresh()
        {
            CartManager cart = CartManager.Instance;
            GiftWrapOptions gift = cart.Gift;
            Highlight(styleRings, System.Array.IndexOf(Styles, gift.boxStyle));
            Highlight(ribbonRings, System.Array.IndexOf(Ribbons, gift.ribbon));
            Highlight(messageRings, System.Array.IndexOf(Messages, gift.message));

            bool interactable = !cart.IsLocked;
            SetInteractable(styleButtons, interactable);
            SetInteractable(ribbonButtons, interactable);
            SetInteractable(messageButtons, interactable);
        }

        private static void Highlight(GameObject[] rings, int selectedIndex)
        {
            for (int i = 0; i < rings.Length; i++)
            {
                if (rings[i] != null)
                {
                    rings[i].SetActive(i == selectedIndex);
                }
            }
        }

        private static void SetInteractable(Button[] buttons, bool interactable)
        {
            foreach (Button button in buttons)
            {
                if (button != null)
                {
                    button.interactable = interactable;
                }
            }
        }
    }
}
