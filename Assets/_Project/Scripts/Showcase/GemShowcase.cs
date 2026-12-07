using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace GemStore.Showcase
{
    /// <summary>
    /// Fills the cabinet slots with gems on Start. Slot i receives gems[i], spawned from the prefab matching its shape.
    /// Each spawned <see cref="GemItem"/> remembers its slot so it can be returned there later.
    /// </summary>
    public class GemShowcase : MonoBehaviour
    {
        public const int SlotCount = 9;

        [SerializeField] private GemData[] gems = new GemData[SlotCount];
        [SerializeField] private Transform[] slots = new Transform[SlotCount];
        [SerializeField] private GemItem roundPrefab;
        [SerializeField] private GemItem emeraldPrefab;

        [SerializeField, Tooltip("Spin and bob the gems on their pedestals.")]
        private bool idleSpin = true;

        [SerializeField, Tooltip("Info panel prefab. One shared panel is created at Start if the scene has none.")]
        private GemInfoPanel infoPanelPrefab;

        private const float DimFactor = 0.55f;
        private const float TagCanvasWidth = 240f;
        private const float TagCanvasHeight = 100f;
        private const float TagCanvasScale = 0.00025f; // -> 6 x 2.5 cm plate

        private readonly GemItem[] spawned = new GemItem[SlotCount];
        private readonly GameObject[] soldTags = new GameObject[SlotCount];
        private readonly MeshRenderer[] pedestalRenderers = new MeshRenderer[SlotCount];
        private readonly Color[] pedestalOriginalColor = new Color[SlotCount];
        private readonly bool[] pedestalColorCached = new bool[SlotCount];

        private static readonly List<GemShowcase> Active = new List<GemShowcase>();

        private void OnEnable()
        {
            Active.Add(this);
            StockManager.Instance.OnGemSold += HandleGemSold;
            StockManager.Instance.OnReset += Populate;
        }

        private void OnDisable()
        {
            Active.Remove(this);
            if (StockManager.HasInstance)
            {
                StockManager.Instance.OnGemSold -= HandleGemSold;
                StockManager.Instance.OnReset -= Populate;
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Active.Clear();
        }

        /// <summary>
        /// The cabinet slot number (1..9) that holds <paramref name="gem"/>: Slot_0 = 1 ... Slot_8 = 9, which is the physical
        /// pick pose number of the robot. 0 when the gem is not in any cabinet.
        /// </summary>
        public static int SlotNumberOf(GemData gem)
        {
            if (gem == null)
            {
                return 0;
            }

            foreach (GemShowcase showcase in Active)
            {
                for (int i = 0; i < showcase.gems.Length; i++)
                {
                    if (showcase.gems[i] == gem)
                    {
                        return i + 1;
                    }
                }
            }

            return 0;
        }

        public GemItem GetItem(int slotIndex)
        {
            return slotIndex >= 0 && slotIndex < spawned.Length ? spawned[slotIndex] : null;
        }

        private void OnValidate()
        {
            if (gems.Length != SlotCount)
            {
                System.Array.Resize(ref gems, SlotCount);
            }

            if (slots.Length != SlotCount)
            {
                System.Array.Resize(ref slots, SlotCount);
            }
        }

        private void Start()
        {
            if (infoPanelPrefab != null && GemInfoPanel.Instance == null)
            {
                Instantiate(infoPanelPrefab); // the single shared panel: shown/hidden, never re-created
            }

            Populate();
        }

        /// <summary>Destroys any gems spawned earlier and spawns a fresh set into the slots.</summary>
        public void Populate()
        {
            Clear();

            int count = Mathf.Min(gems.Length, slots.Length);
            for (int i = 0; i < count; i++)
            {
                GemData data = gems[i];
                Transform slot = slots[i];
                if (data == null || slot == null)
                {
                    Debug.LogWarning($"GemShowcase '{name}': slot {i} is missing its gem data or slot transform.", this);
                    continue;
                }

                if (StockManager.Instance.IsSold(data))
                {
                    ShowSoldTag(i, slot); // real gem is gone: empty pedestal, no spawn
                    SetPedestalDim(i, true);
                    continue;
                }

                HideSoldTag(i);
                SetPedestalDim(i, false);

                GemItem prefab = data.Shape == GemShape.Round ? roundPrefab : emeraldPrefab;
                if (prefab == null)
                {
                    Debug.LogWarning($"GemShowcase '{name}': no prefab assigned for shape {data.Shape}.", this);
                    continue;
                }

                GemItem item = Instantiate(prefab, slot);
                item.transform.localPosition = Vector3.zero;
                item.transform.localRotation = Quaternion.identity;
                item.name = data.DisplayName;
                item.ApplyData(data);
                item.SetHomeSlot(slot);
                item.SetSlotNumber(i + 1);

                IdleSpin spin = item.GetComponent<IdleSpin>();
                if (spin != null)
                {
                    spin.SetActive(idleSpin);
                }

                spawned[i] = item;
            }
        }

        private void Clear()
        {
            for (int i = 0; i < spawned.Length; i++)
            {
                if (spawned[i] != null)
                {
                    Destroy(spawned[i].gameObject);
                    spawned[i] = null;
                }
            }
        }

        /// <summary>A gem was just marked sold: remove it from its slot at once (no full re-populate, so other held gems are untouched).</summary>
        private void HandleGemSold(GemData gem)
        {
            for (int i = 0; i < gems.Length; i++)
            {
                if (gems[i] != gem)
                {
                    continue;
                }

                if (spawned[i] != null)
                {
                    Destroy(spawned[i].gameObject);
                    spawned[i] = null;
                }

                ShowSoldTag(i, i < slots.Length ? slots[i] : null);
                SetPedestalDim(i, true);
                break;
            }
        }

        private void ShowSoldTag(int index, Transform slot)
        {
            GameObject tag = EnsureSoldTag(index, slot);
            if (tag != null)
            {
                tag.SetActive(true);
            }
        }

        private void HideSoldTag(int index)
        {
            if (soldTags[index] != null)
            {
                soldTags[index].SetActive(false);
            }
        }

        /// <summary>Small 6 x 2.5 cm World Space plate ("SOLD" in white on dark red), just in front of the empty pedestal.</summary>
        private GameObject EnsureSoldTag(int index, Transform slot)
        {
            if (soldTags[index] != null)
            {
                return soldTags[index];
            }

            if (slot == null)
            {
                return null;
            }

            var root = new GameObject("SoldTag", typeof(RectTransform));
            root.transform.SetParent(slot, false);
            root.transform.localPosition = new Vector3(0f, -0.02f, -0.045f); // slightly in front of the pedestal, facing the customer
            root.transform.localRotation = Quaternion.identity;

            var rect = root.GetComponent<RectTransform>();
            rect.sizeDelta = new Vector2(TagCanvasWidth, TagCanvasHeight);
            rect.localScale = Vector3.one * TagCanvasScale;

            var canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;

            var background = new GameObject("Background", typeof(RectTransform));
            background.transform.SetParent(root.transform, false);
            RectTransform bgRect = background.GetComponent<RectTransform>();
            bgRect.anchorMin = Vector2.zero;
            bgRect.anchorMax = Vector2.one;
            bgRect.offsetMin = Vector2.zero;
            bgRect.offsetMax = Vector2.zero;
            Image background0 = background.AddComponent<Image>();
            background0.color = new Color(0.42f, 0.05f, 0.07f);
            background0.raycastTarget = false;

            var label = new GameObject("Label", typeof(RectTransform));
            label.transform.SetParent(root.transform, false);
            RectTransform labelRect = label.GetComponent<RectTransform>();
            labelRect.anchorMin = Vector2.zero;
            labelRect.anchorMax = Vector2.one;
            labelRect.offsetMin = new Vector2(6f, 4f);
            labelRect.offsetMax = new Vector2(-6f, -4f);
            TextMeshProUGUI text = label.AddComponent<TextMeshProUGUI>();
            text.text = "SOLD";
            text.fontStyle = FontStyles.Bold;
            text.enableAutoSizing = true;
            text.fontSizeMin = 20f;
            text.fontSizeMax = 52f;
            text.alignment = TextAlignmentOptions.Center;
            text.color = Color.white;
            text.raycastTarget = false;

            soldTags[index] = root;
            return root;
        }

        private MeshRenderer GetPedestalRenderer(int index)
        {
            if (pedestalRenderers[index] != null)
            {
                return pedestalRenderers[index];
            }

            Transform pedestal = transform.Find($"Pedestals/Pedestal_{index}");
            if (pedestal == null)
            {
                return null;
            }

            pedestalRenderers[index] = pedestal.GetComponent<MeshRenderer>();
            return pedestalRenderers[index];
        }

        /// <summary>Dims (or restores) just this one pedestal via its own material instance; the shared pedestal material is never touched.</summary>
        private void SetPedestalDim(int index, bool dim)
        {
            MeshRenderer renderer = GetPedestalRenderer(index);
            if (renderer == null)
            {
                return;
            }

            if (!pedestalColorCached[index])
            {
                pedestalOriginalColor[index] = renderer.sharedMaterial.color;
                pedestalColorCached[index] = true;
            }

            Color baseColor = pedestalOriginalColor[index];
            renderer.material.color = dim ? new Color(baseColor.r * DimFactor, baseColor.g * DimFactor, baseColor.b * DimFactor, baseColor.a) : baseColor;
        }
    }
}
