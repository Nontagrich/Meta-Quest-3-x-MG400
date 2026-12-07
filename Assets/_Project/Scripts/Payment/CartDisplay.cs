using System;
using GemStore.Customize;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace GemStore.Payment
{
    /// <summary>
    /// World Space cart screen: lists the gems in the cart (name, price, remove button), the total, or
    /// "Your cart is empty". The panel is anchored by its centre, so the collapsed cart and the wider cart + gift
    /// options panel are both centred on the same point and grow equally left and right. A cart taller than the
    /// expanded panel grows upwards only, so its bottom edge never drops below the expanded panel's bottom edge.
    /// The cart column is laid out top-down (title, items, gift toggle, gift line, total) with no gap under the items.
    /// </summary>
    [DisallowMultipleComponent]
    public class CartDisplay : MonoBehaviour
    {
        [Serializable]
        public class RowView
        {
            public GameObject root;
            public TMP_Text nameLabel;
            public TMP_Text priceLabel;
            public CartRemoveButton removeButton;
        }

        // Layout in canvas units (the prefab canvas is scaled 0.0004, so 1 unit = 0.4 mm).
        public const float Width = 750f;
        public const float GiftColumnWidth = 1125f;
        public const float GiftColumnHeight = 610f;
        /// <summary>The panel reaches at most this far below its centre point (half the expanded panel's height).</summary>
        public const float MaxBelowCentre = GiftColumnHeight * 0.5f;
        private const float TopMargin = 30f;
        private const float BottomMargin = 30f;
        private const float TitleHeight = 90f;
        private const float RowHeight = 80f;
        private const float TotalHeight = 100f;
        private const float Gap = 10f;
        private const float EmptyHeight = 90f;
        private const float ToggleRowHeight = 70f;
        private const float GiftLineHeight = 64f;

        [SerializeField] private Canvas canvas;
        [SerializeField] private RectTransform background;
        [SerializeField] private TMP_Text titleLabel;
        [SerializeField] private TMP_Text emptyLabel;
        [SerializeField] private TMP_Text totalLabel;
        [SerializeField] private RowView[] rows = new RowView[0];

        [Header("Gift wrap")]
        [SerializeField] private RectTransform giftToggleRow;
        [SerializeField] private Toggle giftToggle;
        [SerializeField] private RectTransform giftLineRow;
        [SerializeField] private TMP_Text giftLineName;
        [SerializeField] private TMP_Text giftLinePrice;
        [SerializeField, Tooltip("Right-hand column with the gift options, shown while gift wrap is on.")]
        private GameObject giftColumn;

        private void OnEnable()
        {
            CartManager cart = CartManager.Instance;
            cart.OnCartChanged += Refresh;
            cart.OnGiftChanged += Refresh;
            cart.OnLockChanged += Refresh;
            if (giftToggle != null)
            {
                giftToggle.onValueChanged.AddListener(OnGiftToggleChanged);
            }

            Refresh();
        }

        private void OnDisable()
        {
            if (CartManager.HasInstance)
            {
                CartManager.Instance.OnCartChanged -= Refresh;
                CartManager.Instance.OnGiftChanged -= Refresh;
                CartManager.Instance.OnLockChanged -= Refresh;
            }

            if (giftToggle != null)
            {
                giftToggle.onValueChanged.RemoveListener(OnGiftToggleChanged);
            }
        }

        private void OnGiftToggleChanged(bool isOn)
        {
            CartManager.Instance.SetGiftEnabled(isOn);
        }

        private void Start()
        {
            if (canvas != null && canvas.worldCamera == null)
            {
                canvas.worldCamera = Camera.main;
            }
        }

        /// <summary>Number of rows currently shown (for tests).</summary>
        public int VisibleRows { get; private set; }

        private void Refresh()
        {
            CartManager cart = CartManager.Instance;
            int count = Mathf.Min(cart.Count, rows.Length);
            VisibleRows = count;
            bool empty = cart.Count == 0;
            bool expanded = !empty && cart.Gift.enabled;
            float giftLineBlock = expanded ? GiftLineHeight + Gap : 0f;
            float toggleBlock = empty ? 0f : ToggleRowHeight + Gap;

            float cartHeight = empty
                ? TopMargin + TitleHeight + Gap + EmptyHeight + BottomMargin
                : TopMargin + TitleHeight + Gap + count * RowHeight + Gap + toggleBlock + giftLineBlock + TotalHeight + BottomMargin;
            // Fits the taller column; the cart column stays top-aligned, so any spare height is below the total.
            float height = expanded ? Mathf.Max(cartHeight, GiftColumnHeight) : cartHeight;
            float width = expanded ? Width + GiftColumnWidth : Width;

            var rootRect = (RectTransform)transform;
            // Centred on the transform's position; a very tall cart keeps its bottom edge and grows upwards instead.
            rootRect.pivot = new Vector2(0.5f, Mathf.Min(0.5f, MaxBelowCentre / height));
            rootRect.sizeDelta = new Vector2(width, height);
            background.sizeDelta = new Vector2(width, height);

            if (giftColumn != null)
            {
                giftColumn.SetActive(expanded);
            }

            // Cart column, top-down: title, item rows, gift toggle, gift line, total.
            float top = height - TopMargin;
            SetY(titleLabel.rectTransform, top - TitleHeight * 0.5f);
            float itemsTop = top - TitleHeight - Gap;
            float afterItems = itemsTop - count * RowHeight - Gap; // top edge of the block under the items

            emptyLabel.gameObject.SetActive(empty);
            if (empty)
            {
                SetY(emptyLabel.rectTransform, itemsTop - EmptyHeight * 0.5f);
            }

            if (giftToggleRow != null)
            {
                giftToggleRow.gameObject.SetActive(!empty);
                if (!empty)
                {
                    SetY(giftToggleRow, afterItems - ToggleRowHeight * 0.5f);
                }
            }

            totalLabel.gameObject.SetActive(!empty);
            if (!empty)
            {
                totalLabel.text = $"Total  {PriceFormatter.Format(cart.TotalPrice, totalLabel.font)}";
                SetY(totalLabel.rectTransform, afterItems - toggleBlock - giftLineBlock - TotalHeight * 0.5f);
            }

            if (giftToggle != null)
            {
                giftToggle.interactable = !empty && !cart.IsLocked;
                giftToggle.SetIsOnWithoutNotify(cart.Gift.enabled);
            }

            if (giftLineRow != null)
            {
                giftLineRow.gameObject.SetActive(expanded);
                if (expanded)
                {
                    giftLineName.text = $"Gift wrap – {GiftWrapOptions.DisplayName(cart.Gift.boxStyle)}";
                    giftLinePrice.text = cart.Gift.BoxPrice > 0 ? PriceFormatter.Format(cart.Gift.BoxPrice, giftLinePrice.font) : "Free";
                    SetY(giftLineRow, afterItems - toggleBlock - GiftLineHeight * 0.5f);
                }
            }

            for (int i = 0; i < rows.Length; i++)
            {
                RowView row = rows[i];
                bool active = i < count;
                row.root.SetActive(active);
                if (!active)
                {
                    row.removeButton.SetGem(null);
                    continue;
                }

                JewelryConfig config = cart.Configs[i];
                var gem = config.gem;
                // "Ruby Round - Ring, Gold": long names shrink to fit the row
                row.nameLabel.enableAutoSizing = true;
                row.nameLabel.fontSizeMin = 24f;
                row.nameLabel.fontSizeMax = 40f;
                row.nameLabel.text = config.IsLoose ? gem.DisplayName : gem.DisplayName + " – " + config.Description;
                row.priceLabel.text = PriceFormatter.Format(config.TotalPrice, row.priceLabel.font);
                row.removeButton.SetGem(gem);
                SetY((RectTransform)row.root.transform, itemsTop - RowHeight * (i + 0.5f));
            }
        }

        private static void SetY(RectTransform rect, float y)
        {
            Vector2 position = rect.anchoredPosition;
            position.y = y;
            rect.anchoredPosition = position;
        }
    }
}
