using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using GemStore.Customize;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Interactables;

namespace GemStore.Payment
{
    /// <summary>
    /// Paper receipt that slides out of the front of the payment terminal after a payment. It can be grabbed and read
    /// up close (XRGrabInteractable); once let go it falls under gravity. There is only ever one: a new order reprints
    /// it and slides it out again; it stays where it was left until then.
    /// </summary>
    [DisallowMultipleComponent]
    public class PaperReceipt : MonoBehaviour
    {
        [SerializeField] private XRGrabInteractable grabInteractable;
        [SerializeField] private Rigidbody body;
        [SerializeField] private TMP_Text bodyText;
        [SerializeField] private Button closeButton;

        [Header("Printing")]
        [SerializeField] private string storeName = "Bangmod Gems";
        [SerializeField, Tooltip("Last four digits printed as 'Paid by card ****1234' (demo card).")] private string cardLastFour = "1234";

        [Header("Slide out (local to the terminal)")]
        [SerializeField] private Vector3 hiddenLocalPosition = new Vector3(0f, 0.004f, -0.02f);
        [SerializeField] private Vector3 shownLocalPosition = new Vector3(0f, 0.004f, -0.165f);
        [SerializeField, Min(0.1f)] private float slideSeconds = 1.2f;

        private Quaternion restLocalRotation;
        private bool initialised;

        /// <summary>Store name printed at the top.</summary>
        public string StoreName => storeName;

        /// <summary>Last four card digits printed on the receipt.</summary>
        public string CardLastFour => cardLastFour;

        /// <summary>True while the receipt is out (not closed).</summary>
        public bool IsShown => gameObject.activeSelf;

        /// <summary>True while the slide-out animation runs.</summary>
        public bool IsSliding { get; private set; }

        /// <summary>The printed text (for tests).</summary>
        public string PrintedText => bodyText != null ? bodyText.text : string.Empty;

        /// <summary>The order the receipt was printed for.</summary>
        public string OrderId { get; private set; }

        /// <summary>The order printed on the receipt (the one data source for the details panel).</summary>
        public Order Order { get; private set; }

        /// <summary>The cart entries of that order (names / settings), may be empty.</summary>
        public IReadOnlyList<JewelryConfig> Configs { get; private set; } = new List<JewelryConfig>();

        /// <summary>True while a hand or controller holds the receipt.</summary>
        public bool IsHeld => grabInteractable != null && grabInteractable.isSelected;

        /// <summary>Raised when a new order is printed (the receipt is replaced).</summary>
        public event System.Action<PaperReceipt> Printed;

        /// <summary>Raised when the receipt is put away.</summary>
        public event System.Action<PaperReceipt> Closed;

        /// <summary>Raised when the receipt is picked up, with the interactor that holds it.</summary>
        public event System.Action<PaperReceipt, Transform> Grabbed;

        /// <summary>Raised when the receipt is let go.</summary>
        public event System.Action<PaperReceipt> Released;

        private void Awake()
        {
            Initialise();
        }

        private void Initialise()
        {
            if (initialised)
            {
                return;
            }

            initialised = true;
            restLocalRotation = transform.localRotation;
            if (closeButton != null)
            {
                closeButton.onClick.AddListener(Close);
            }

            if (grabInteractable != null)
            {
                grabInteractable.selectEntered.AddListener(HandleGrabbed);
                grabInteractable.selectExited.AddListener(HandleReleased);
            }

            IgnoreInvisibleLightColliders();
        }

        /// <summary>
        /// Some store light objects carry solid colliders with no visible mesh (e.g. the counter spots). A dropped
        /// receipt would come to rest on them in mid-air, so the paper ignores them and falls onto the counter.
        /// </summary>
        private void IgnoreInvisibleLightColliders()
        {
            Collider[] own = GetComponentsInChildren<Collider>(true);
            if (own.Length == 0)
            {
                return;
            }

            foreach (Collider other in FindObjectsByType<Collider>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (other.isTrigger || other.GetComponent<Light>() == null || other.GetComponent<Renderer>() != null)
                {
                    continue;
                }

                foreach (Collider mine in own)
                {
                    Physics.IgnoreCollision(mine, other, true);
                }
            }
        }

        private void OnDestroy()
        {
            if (closeButton != null)
            {
                closeButton.onClick.RemoveListener(Close);
            }

            if (grabInteractable != null)
            {
                grabInteractable.selectEntered.RemoveListener(HandleGrabbed);
                grabInteractable.selectExited.RemoveListener(HandleReleased);
            }
        }

        /// <summary>Prints the receipt for this order and slides it out after <paramref name="delay"/> seconds. Replaces any receipt already out.</summary>
        public void Print(Order order, IReadOnlyList<JewelryConfig> configs, float delay)
        {
            if (order == null)
            {
                return;
            }

            gameObject.SetActive(true);
            Initialise();
            ReleaseIfHeld();
            StopAllCoroutines();

            OrderId = order.orderId;
            Order = order;
            Configs = configs != null ? new List<JewelryConfig>(configs) : new List<JewelryConfig>();
            bodyText.text = BuildText(order, configs, bodyText.font);

            SetResting(true);
            transform.localPosition = hiddenLocalPosition;
            transform.localRotation = restLocalRotation;
            StartCoroutine(SlideOut(delay));
            Printed?.Invoke(this);
        }

        /// <summary>Puts the receipt away.</summary>
        public void Close()
        {
            ReleaseIfHeld();
            StopAllCoroutines();
            IsSliding = false;
            gameObject.SetActive(false);
            Closed?.Invoke(this);
        }

        private IEnumerator SlideOut(float delay)
        {
            IsSliding = true;
            if (delay > 0f)
            {
                yield return new WaitForSeconds(delay);
            }

            float time = 0f;
            while (time < slideSeconds)
            {
                time += Time.deltaTime;
                float t = Mathf.Clamp01(time / slideSeconds);
                float e = 1f - (1f - t) * (1f - t) * (1f - t); // ease out: printed quickly, then settles
                transform.localPosition = Vector3.Lerp(hiddenLocalPosition, shownLocalPosition, e);
                yield return null;
            }

            transform.localPosition = shownLocalPosition;
            IsSliding = false;
        }

        private void Update()
        {
            // Safety net: a receipt dropped out of the room is put away.
            if (body != null && !body.isKinematic && transform.position.y < -2f)
            {
                Close();
            }
        }

        private void HandleGrabbed(SelectEnterEventArgs args)
        {
            StopAllCoroutines(); // grabbed while still sliding out: the hand takes over
            IsSliding = false;
            Grabbed?.Invoke(this, args.interactorObject != null ? args.interactorObject.transform : null);
        }

        private void HandleReleased(SelectExitEventArgs args)
        {
            // Let go: the paper falls onto the counter (or wherever it was dropped) instead of hanging in the air.
            SetResting(false);
            Released?.Invoke(this);
        }

        private void SetResting(bool resting)
        {
            if (body == null)
            {
                return;
            }

            if (!body.isKinematic)
            {
                body.linearVelocity = Vector3.zero;
                body.angularVelocity = Vector3.zero;
            }

            body.isKinematic = resting;
            body.useGravity = !resting;
        }

        private void ReleaseIfHeld()
        {
            if (grabInteractable != null && grabInteractable.isSelected && grabInteractable.interactionManager != null)
            {
                grabInteractable.interactionManager.CancelInteractableSelection((UnityEngine.XR.Interaction.Toolkit.Interactables.IXRSelectInteractable)grabInteractable);
            }
        }

        /// <summary>The receipt text: store, order, date, items, gift wrap, card message, subtotal, total, payment, thanks.</summary>
        public string BuildText(Order order, IReadOnlyList<JewelryConfig> configs, TMP_FontAsset font)
        {
            const string grey = "<color=#6B6B6B>";
            const string rule = "<color=#9A9A9A>- - - - - - - - - - - - - - - - - - - -</color>\n";
            var sb = new StringBuilder();

            sb.Append("<align=center><b><size=150%>").Append(storeName).Append("</size></b>\n");
            sb.Append(grey).Append("Order #").Append(order.orderId).Append("\n");
            sb.Append(order.time.ToString("dd MMM yyyy  HH:mm:ss", CultureInfo.InvariantCulture)).Append("</color></align>\n");
            sb.Append(rule);

            int subtotal = 0;
            int count = configs != null ? configs.Count : 0;
            for (int i = 0; i < count; i++)
            {
                JewelryConfig config = configs[i];
                subtotal += config.TotalPrice;
                sb.Append(config.gem.DisplayName).Append("<pos=66%>").Append(PriceFormatter.Format(config.TotalPrice, font)).Append('\n');
                sb.Append("<size=80%>").Append(grey).Append("  ").Append(config.IsLoose ? "Loose gem" : config.Description).Append("</color></size>\n");
            }

            if (count == 0)
            {
                foreach (OrderItem item in order.items)
                {
                    subtotal += item.price;
                    sb.Append(item.color).Append(' ').Append(item.shape).Append("<pos=66%>").Append(PriceFormatter.Format(item.price, font)).Append('\n');
                }
            }

            if (order.giftWrap)
            {
                GiftWrapOptions gift = order.ToGiftOptions();
                sb.Append("Gift wrap – ").Append(GiftWrapOptions.DisplayName(gift.boxStyle)).Append("<pos=66%>")
                  .Append(order.giftPrice > 0 ? PriceFormatter.Format(order.giftPrice, font) : "Free").Append('\n');
                sb.Append("<size=80%>").Append(grey).Append("  ").Append(gift.ribbon).Append(" ribbon</color></size>\n");
                if (gift.message != GiftMessage.None)
                {
                    sb.Append("Message card<pos=66%>Included\n");
                    sb.Append("<size=80%>").Append(grey).Append("  \"").Append(GiftWrapOptions.DisplayText(gift.message)).Append("\"</color></size>\n");
                }
            }

            sb.Append(rule);
            sb.Append("Subtotal<pos=66%>").Append(PriceFormatter.Format(subtotal, font)).Append('\n');
            if (order.giftWrap && order.giftPrice > 0)
            {
                sb.Append("Gift wrap<pos=66%>").Append(PriceFormatter.Format(order.giftPrice, font)).Append('\n');
            }

            sb.Append("<b><size=120%>Total<pos=66%>").Append(PriceFormatter.Format(order.total, font)).Append("</size></b>\n");
            sb.Append(rule);
            sb.Append("Paid by card ****").Append(cardLastFour).Append('\n');
            sb.Append("<align=center><b>Thank you for shopping with us</b></align>");
            return sb.ToString();
        }
    }
}
