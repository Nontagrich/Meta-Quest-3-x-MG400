using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using GemStore.Customize;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace GemStore.Payment
{
    /// <summary>
    /// Large, readable copy of the paper receipt shown while the receipt is held. It sits straight in front of the
    /// user (about 0.5 m away, about 10 cm below eye level, facing them) and smoothly follows the head as they turn
    /// or walk; it is raised a little when it would cover the receipt in the hand. Its content comes from the same
    /// Order the paper receipt printed; the robot status line updates live. On release it stays 3 s, then fades.
    /// There is only one panel; a new order closes it (the new receipt replaces the old one).
    /// </summary>
    [DisallowMultipleComponent]
    public class ReceiptDetailsPanel : MonoBehaviour
    {
        [SerializeField] private PaperReceipt receipt;
        [SerializeField] private CanvasGroup canvasGroup;
        [SerializeField] private Transform visual;
        [SerializeField] private TMP_Text titleText;
        [SerializeField] private TMP_Text bodyText;
        [SerializeField] private TMP_Text statusText;
        [SerializeField] private Button closeButton;

        [Header("Placement (in front of the user, follows the head)")]
        [SerializeField, Range(0.3f, 0.8f), Tooltip("Distance in front of the eyes, metres.")] private float openDistance = 0.5f;
        [SerializeField, Range(0f, 0.3f), Tooltip("How far below eye level the panel centre sits, metres.")] private float belowEye = 0.10f;
        [SerializeField, Range(0f, 0.3f), Tooltip("Most the panel is raised to stay clear of the receipt in the hand, metres.")] private float maxLift = 0.12f;
        [SerializeField, Min(0.5f), Tooltip("How quickly the panel catches up with the head (higher = tighter, lower = floatier).")] private float followSharpness = 4f;

        [Header("Timing")]
        [SerializeField, Min(0f)] private float lingerSeconds = 3f;
        [SerializeField, Min(0.05f)] private float fadeInSeconds = 0.25f;
        [SerializeField, Min(0.05f)] private float fadeOutSeconds = 0.35f;

        [Header("Colours")]
        [SerializeField] private Color statusColor = new Color(1f, 0.82f, 0.38f);
        [SerializeField] private Color doneColor = new Color(0.45f, 0.92f, 0.55f);
        [SerializeField] private Color errorColor = new Color(1f, 0.55f, 0.45f);

        private Camera head;
        private float lingerUntil = -1f;
        private bool open;
        private Coroutine fade;
        private string statusOrderId;
        private string statusLine;
        private Color statusLineColor;
        private readonly Vector3[] corners = new Vector3[8];
        private float nextLiftCheck;

        /// <summary>How far the panel was raised above its default spot to clear the held receipt, metres (for tests).</summary>
        public float Lift { get; private set; }

        /// <summary>True while the panel is showing (or fading in).</summary>
        public bool IsOpen => open;

        /// <summary>The order shown (for tests).</summary>
        public string ShownOrderId { get; private set; }

        /// <summary>The panel text (for tests).</summary>
        public string BodyText => bodyText != null ? bodyText.text : string.Empty;

        /// <summary>The robot status line (for tests).</summary>
        public string StatusLine => statusText != null ? statusText.text : string.Empty;

        private void Awake()
        {
            // Placed in world space next to the user's head, so it must not inherit the terminal's transform.
            transform.SetParent(null, true);
            transform.localScale = Vector3.one;

            if (closeButton != null)
            {
                closeButton.onClick.AddListener(Close);
            }

            if (receipt != null)
            {
                receipt.Grabbed += HandleGrabbed;
                receipt.Released += HandleReleased;
                receipt.Printed += HandlePrinted;
                receipt.Closed += HandleReceiptClosed;
            }

            OrderStatusEvents.OnStatusReceived += HandleStatus;
            HideImmediate();
        }

        private void OnDestroy()
        {
            if (closeButton != null)
            {
                closeButton.onClick.RemoveListener(Close);
            }

            if (receipt != null)
            {
                receipt.Grabbed -= HandleGrabbed;
                receipt.Released -= HandleReleased;
                receipt.Printed -= HandlePrinted;
                receipt.Closed -= HandleReceiptClosed;
            }

            OrderStatusEvents.OnStatusReceived -= HandleStatus;
        }

        // ---- Receipt events ------------------------------------------------------------------------------------

        private void HandleGrabbed(PaperReceipt source, Transform hand)
        {
            Show(hand);
        }

        private void HandleReleased(PaperReceipt source)
        {
            if (open)
            {
                lingerUntil = Time.time + lingerSeconds;
            }
        }

        private void HandlePrinted(PaperReceipt source)
        {
            // A new order replaces the receipt: the old details go away and the status starts over.
            HideImmediate();
            ResetStatus(source.OrderId);
        }

        private void HandleReceiptClosed(PaperReceipt source)
        {
            Close();
        }

        // ---- Public API ------------------------------------------------------------------------------------------

        /// <summary>Opens the panel for the current receipt, in front of the user (<paramref name="hand"/> may be null).</summary>
        public void Show(Transform hand)
        {
            if (receipt == null || receipt.Order == null)
            {
                return;
            }

            head = Camera.main;
            if (head == null)
            {
                return;
            }

            if (statusOrderId != receipt.OrderId)
            {
                ResetStatus(receipt.OrderId);
            }

            Refresh();
            lingerUntil = receipt.IsHeld || hand == null ? -1f : Time.time + lingerSeconds;

            bool wasOpen = open;
            open = true;
            gameObject.SetActive(true);
            if (!wasOpen)
            {
                PlaceInFront();
                StartFade(true);
            }
        }

        /// <summary>Fades the panel out (the X button, or 3 s after the receipt is let go).</summary>
        public void Close()
        {
            if (!open)
            {
                return;
            }

            open = false;
            lingerUntil = -1f;
            StartFade(false);
        }

        private void HideImmediate()
        {
            open = false;
            lingerUntil = -1f;
            if (fade != null)
            {
                StopCoroutine(fade);
                fade = null;
            }

            if (canvasGroup != null)
            {
                canvasGroup.alpha = 0f;
            }

            gameObject.SetActive(false);
        }

        // ---- Update ----------------------------------------------------------------------------------------------

        private void LateUpdate()
        {
            if (open && lingerUntil >= 0f && Time.time >= lingerUntil && (receipt == null || !receipt.IsHeld))
            {
                Close();
            }

            // Follow the head while visible (also during the fade-out), frame-rate independent and without jitter.
            if (head == null || !gameObject.activeInHierarchy)
            {
                return;
            }

            if (Time.time >= nextLiftCheck)
            {
                nextLiftCheck = Time.time + 0.25f; // the held-receipt check is cheap but need not run every frame
                Lift = ChooseLift(BasePosition());
            }

            float k = 1f - Mathf.Exp(-followSharpness * Time.deltaTime);
            transform.position = Vector3.Lerp(transform.position, BasePosition() + Vector3.up * Lift, k);
            FaceHead();
        }

        /// <summary>Opens the panel for the current receipt, or closes it when open (Editor F5 shortcut). Returns false when there is no receipt.</summary>
        public bool Toggle()
        {
            if (open)
            {
                Close();
                return true;
            }

            if (receipt == null || receipt.Order == null || !receipt.IsShown)
            {
                return false;
            }

            Show(null);
            return true;
        }

        /// <summary>
        /// Snaps the panel to its spot when it opens: <see cref="openDistance"/> ahead along the flat gaze direction
        /// and <see cref="belowEye"/> under the eyes, facing the user. From then on <see cref="LateUpdate"/> eases it
        /// after the head.
        /// </summary>
        private void PlaceInFront()
        {
            Vector3 basePosition = BasePosition();
            Lift = ChooseLift(basePosition);
            nextLiftCheck = Time.time + 0.25f;
            transform.position = basePosition + Vector3.up * Lift;
            FaceHead();
        }

        private Vector3 BasePosition()
        {
            Transform eyes = head.transform;
            Vector3 forward = Vector3.ProjectOnPlane(eyes.forward, Vector3.up);
            if (forward.sqrMagnitude < 0.0001f)
            {
                forward = Vector3.ProjectOnPlane(eyes.up, Vector3.up); // looking straight down/up
            }

            forward.Normalize();
            return eyes.position + forward * openDistance + Vector3.down * belowEye;
        }

        /// <summary>How far to raise the panel (0..<see cref="maxLift"/>, 3 cm steps) so it does not hide the receipt in the hand.</summary>
        private float ChooseLift(Vector3 basePosition)
        {
            Rect held = default;
            if (receipt == null || !receipt.IsHeld || !RendererViewportRect(receipt.transform, out held))
            {
                return 0f;
            }

            const float step = 0.03f;
            for (float lift = 0f; lift < maxLift + 0.001f; lift += step)
            {
                if (!PanelOverlaps(basePosition + Vector3.up * lift, held))
                {
                    return lift;
                }
            }

            return maxLift;
        }

        private bool PanelOverlaps(Vector3 position, Rect other)
        {
            var canvasRect = canvasGroup != null ? canvasGroup.transform as RectTransform : null;
            if (canvasRect == null)
            {
                return false;
            }

            Quaternion rotation = Quaternion.LookRotation(position - head.transform.position, Vector3.up);
            canvasRect.GetLocalCorners(corners);
            Vector3 scale = canvasRect.localScale;
            for (int i = 0; i < 4; i++)
            {
                corners[i] = position + rotation * Vector3.Scale(corners[i], scale);
            }

            return ViewportRect(corners, 4, out Rect panel) && panel.Overlaps(other);
        }

        private bool RendererViewportRect(Transform root, out Rect rect)
        {
            rect = default;
            bool any = false;
            Bounds bounds = default;
            foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>())
            {
                if (!renderer.enabled || renderer is ParticleSystemRenderer)
                {
                    continue;
                }

                if (!any)
                {
                    bounds = renderer.bounds;
                    any = true;
                }
                else
                {
                    bounds.Encapsulate(renderer.bounds);
                }
            }

            if (!any)
            {
                return false;
            }

            Vector3 min = bounds.min, max = bounds.max;
            int n = 0;
            for (int x = 0; x < 2; x++)
            for (int y = 0; y < 2; y++)
            for (int z = 0; z < 2; z++)
            {
                corners[n++] = new Vector3(x == 0 ? min.x : max.x, y == 0 ? min.y : max.y, z == 0 ? min.z : max.z);
            }

            return ViewportRect(corners, n, out rect);
        }

        /// <summary>Screen-space box (viewport 0..1) of the points in front of the eyes; false when none are.</summary>
        private bool ViewportRect(Vector3[] points, int count, out Rect rect)
        {
            rect = default;
            float xMin = float.MaxValue, yMin = float.MaxValue, xMax = float.MinValue, yMax = float.MinValue;
            bool any = false;
            for (int i = 0; i < count; i++)
            {
                Vector3 v = head.WorldToViewportPoint(points[i]);
                if (v.z <= 0.01f)
                {
                    continue;
                }

                any = true;
                xMin = Mathf.Min(xMin, v.x);
                yMin = Mathf.Min(yMin, v.y);
                xMax = Mathf.Max(xMax, v.x);
                yMax = Mathf.Max(yMax, v.y);
            }

            if (!any)
            {
                return false;
            }

            rect = Rect.MinMaxRect(xMin, yMin, xMax, yMax);
            return true;
        }

        private void FaceHead()
        {
            Vector3 away = transform.position - head.transform.position;
            if (away.sqrMagnitude > 0.0001f)
            {
                transform.rotation = Quaternion.LookRotation(away, Vector3.up);
            }
        }

        private void StartFade(bool fadeIn)
        {
            if (fade != null)
            {
                StopCoroutine(fade);
            }

            if (!gameObject.activeInHierarchy)
            {
                return;
            }

            fade = StartCoroutine(Fade(fadeIn));
        }

        private IEnumerator Fade(bool fadeIn)
        {
            float from = canvasGroup != null ? canvasGroup.alpha : 0f;
            float to = fadeIn ? 1f : 0f;
            float seconds = fadeIn ? fadeInSeconds : fadeOutSeconds;
            if (canvasGroup != null)
            {
                canvasGroup.interactable = fadeIn;
                canvasGroup.blocksRaycasts = fadeIn;
            }

            float time = 0f;
            while (time < seconds)
            {
                time += Time.deltaTime;
                float t = Mathf.Clamp01(time / seconds);
                float alpha = Mathf.Lerp(from, to, t);
                if (canvasGroup != null)
                {
                    canvasGroup.alpha = alpha;
                }

                if (visual != null)
                {
                    // The backing card is opaque (no alpha), so it grows in / shrinks away while the text fades.
                    float scale = fadeIn ? Mathf.LerpUnclamped(0.3f, 1f, EaseOutBack(t)) : Mathf.Lerp(1f, 0.3f, t * t);
                    visual.localScale = Vector3.one * scale;
                }

                yield return null;
            }

            if (canvasGroup != null)
            {
                canvasGroup.alpha = to;
            }

            if (visual != null)
            {
                visual.localScale = Vector3.one;
            }

            fade = null;
            if (!fadeIn)
            {
                gameObject.SetActive(false);
            }
        }

        private static float EaseOutBack(float t)
        {
            const float c1 = 1.70158f;
            const float c3 = c1 + 1f;
            float u = t - 1f;
            return 1f + c3 * u * u * u + c1 * u * u;
        }

        // ---- Robot status ----------------------------------------------------------------------------------------

        private void ResetStatus(string orderId)
        {
            statusOrderId = orderId;
            statusLine = OrderStatusEvents.IsListening ? "Waiting for the robot..." : "Order sent to the robot";
            statusLineColor = statusColor;
            RefreshStatus();
        }

        private void HandleStatus(OrderStatusMessage message, OrderStatus status)
        {
            if (message == null || message.orderId != statusOrderId)
            {
                return;
            }

            statusLine = StatusName(status) + " – " + OrderStatusTexts.For(status, statusText != null ? statusText.font : null);
            statusLineColor = status == OrderStatus.Done ? doneColor : status == OrderStatus.Error ? errorColor : statusColor;
            RefreshStatus();
        }

        private static string StatusName(OrderStatus status)
        {
            switch (status)
            {
                case OrderStatus.Picking: return "Picking";
                case OrderStatus.Packing: return "Packing";
                case OrderStatus.Done: return "Done";
                default: return "Error";
            }
        }

        private void RefreshStatus()
        {
            if (statusText != null)
            {
                statusText.text = "<b>Robot status:</b> " + statusLine;
                statusText.color = statusLineColor;
            }
        }

        // ---- Content (from the receipt's Order) ------------------------------------------------------------------

        private void Refresh()
        {
            Order order = receipt.Order;
            ShownOrderId = order.orderId;
            if (titleText != null)
            {
                titleText.text = receipt.StoreName;
            }

            if (bodyText != null)
            {
                bodyText.text = BuildText(order, receipt.Configs, bodyText.font, receipt.CardLastFour);
            }

            RefreshStatus();
        }

        /// <summary>Items, gift wrap, card message, subtotal, total and payment, all from the Order.</summary>
        public static string BuildText(Order order, IReadOnlyList<JewelryConfig> configs, TMP_FontAsset font, string cardLastFour)
        {
            const string grey = "<color=#A9B0C0>";
            const string rule = "<color=#5A6070>- - - - - - - - - - - - - - - - - - - - - - - - -</color>\n";
            var sb = new StringBuilder();

            sb.Append(grey).Append("Order #").Append(order.orderId).Append("    ")
              .Append(order.time.ToString("dd MMM yyyy  HH:mm", CultureInfo.InvariantCulture)).Append("</color>\n");
            sb.Append(rule);

            int subtotal = 0;
            for (int i = 0; i < order.items.Count; i++)
            {
                OrderItem item = order.items[i];
                JewelryConfig config = configs != null && i < configs.Count ? configs[i] : null;
                string name = config != null && config.gem != null ? config.gem.DisplayName : item.color + " " + item.shape;
                subtotal += item.price;

                sb.Append("<b>").Append(name).Append("</b><pos=70%>").Append(PriceFormatter.Format(item.price, font)).Append('\n');
                sb.Append("<size=82%>").Append(grey).Append("Shape: ").Append(item.shape).Append("   Color: ").Append(item.color);
                if (item.setting != SettingType.LooseGem)
                {
                    sb.Append("   ").Append(JewelryNames.Setting(item.setting)).Append(", ").Append(JewelryNames.Metal(item.metal));
                }

                sb.Append("</color></size>\n");
            }

            if (order.giftWrap)
            {
                GiftWrapOptions gift = order.ToGiftOptions();
                sb.Append("Gift wrap – ").Append(GiftWrapOptions.DisplayName(gift.boxStyle)).Append("<pos=70%>")
                  .Append(order.giftPrice > 0 ? PriceFormatter.Format(order.giftPrice, font) : "Free").Append('\n');
                sb.Append("<size=82%>").Append(grey).Append("Ribbon: ").Append(gift.ribbon).Append("</color></size>\n");
                if (gift.message != GiftMessage.None)
                {
                    sb.Append("Message card<pos=70%>Included\n");
                    sb.Append("<size=82%>").Append(grey).Append('"').Append(GiftWrapOptions.DisplayText(gift.message)).Append("\"</color></size>\n");
                }
            }

            sb.Append(rule);
            sb.Append("Subtotal<pos=70%>").Append(PriceFormatter.Format(subtotal, font)).Append('\n');
            if (order.giftWrap && order.giftPrice > 0)
            {
                sb.Append("Gift wrap<pos=70%>").Append(PriceFormatter.Format(order.giftPrice, font)).Append('\n');
            }

            sb.Append("<b><size=125%>Total<pos=70%>").Append(PriceFormatter.Format(order.total, font)).Append("</size></b>\n");
            sb.Append(grey).Append("Paid by card ****").Append(cardLastFour).Append("</color>");
            return sb.ToString();
        }
    }
}
