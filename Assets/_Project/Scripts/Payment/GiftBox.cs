using System;
using System.Collections;
using System.Collections.Generic;
using GemStore.Showcase;
using UnityEngine;

namespace GemStore.Payment
{
    /// <summary>
    /// The box that pops up after a payment and packs the order. A gift-wrapped order uses the shared GiftWrapBox (the
    /// same prefab as the counter preview) with the order's box style, ribbon and card; a plain order uses the plain
    /// store box. Sequence (<see cref="Pack"/>): pop up, lid lifts open, a copy of each purchased gem flies in along a
    /// small arc with a sparkle, the lid closes (thank-you sound), the ribbon appears with a small bounce. The message
    /// card stands still in front of the box the whole time. Purely visual: it never waits on or delays the order,
    /// and <see cref="SkipPack"/> jumps straight to the packed box.
    /// </summary>
    [DisallowMultipleComponent]
    public class GiftBox : MonoBehaviour
    {
        private const string ThankYouPrefix = "thank_you";

        private enum Phase
        {
            Hidden,
            Popping,
            Shown,
            Hiding
        }

        [SerializeField, Tooltip("The part that is scaled and moved by the pop / bounce animation.")]
        private Transform visual;
        [SerializeField, Tooltip("Plain store box, shown when the order was not gift wrapped.")]
        private GameObject plainBox;
        [SerializeField] private Transform plainLid;
        [SerializeField, Tooltip("Group with the plain box's ribbons and bow.")] private Transform plainRibbon;
        [SerializeField, Tooltip("Shared GiftWrapBox instance, shown for gift-wrapped orders.")]
        private GiftWrapPreview wrappedBox;

        [Header("Audio (3D, from the counter)")]
        [SerializeField] private AudioSource audioSource;
        [SerializeField, Tooltip("Placeholder pop sound.")] private AudioClip popClip;
        [SerializeField, Tooltip("Played when the lid closes: the file in Assets/_Project/Audio whose name starts with 'thank_you'.")]
        private AudioClip thankYouClip;
        [SerializeField, Range(0f, 1f)] private float thankYouVolume = 0.8f;

        [Header("Gem copies")]
        [SerializeField, Tooltip("One mesh per GemShape: Round, Emerald.")] private Mesh[] gemMeshes = new Mesh[2];
        [SerializeField, Tooltip("One material per GemColor: Red, Blue, Green, Yellow, Purple, Pink, White.")]
        private Material[] gemMaterials = new Material[7];
        [SerializeField, Min(0.005f), Tooltip("Largest dimension of a gem copy, in metres.")] private float gemSize = 0.022f;
        [SerializeField, Tooltip("Where the gems start their flight, in the Visual's local space (towards the terminal).")]
        private Vector3 flightStart = new Vector3(0.22f, 0.17f, 0.02f);
        [SerializeField, Min(0f)] private float arcHeight = 0.08f;
        [SerializeField, Min(1)] private int maxGemCopies = 9;
        [SerializeField, Tooltip("Small gold burst where each gem lands and when the lid closes.")] private ParticleSystem packSparkles;

        [Header("Pop / bounce")]
        [SerializeField, Min(0.05f)] private float popDuration = 0.6f;
        [SerializeField, Min(0.05f)] private float hideDuration = 0.25f;
        [SerializeField, Min(0f), Tooltip("Height of the idle bounce, in metres.")] private float bounceHeight = 0.008f;
        [SerializeField, Min(0f), Tooltip("Idle bounce speed, in bounces per second.")] private float bounceFrequency = 1.4f;
        [SerializeField, Min(0f), Tooltip("Squash and stretch of the idle bounce (0.03 = 3%).")] private float squash = 0.03f;

        [Header("Pack timing (seconds)")]
        [SerializeField, Min(0.05f)] private float lidOpenSeconds = 0.6f;
        [SerializeField, Min(0.05f)] private float gemFlightSeconds = 0.6f;
        [SerializeField, Min(0.05f)] private float gemIntervalSeconds = 0.45f;
        [SerializeField, Min(0.05f)] private float lidCloseSeconds = 0.45f;
        [SerializeField, Min(0.05f)] private float ribbonSeconds = 0.7f;
        [SerializeField, Min(0f)] private float lidLift = 0.07f;
        [SerializeField, Tooltip("Degrees the open lid tips back (away from the customer).")] private float lidTilt = 35f;

        private readonly List<GameObject> gemCopies = new List<GameObject>();
        private readonly Dictionary<Transform, Pose> lidRest = new Dictionary<Transform, Pose>();
        private Phase phase = Phase.Hidden;
        private float timer;
        private Vector3 restPosition;
        private bool packing;
        private Transform activeLid;
        private Transform activeRibbon;
        private IdleSpin activeSpin;
        private Order packingOrder;
#if UNITY_EDITOR
        private static AudioClip editorThankYouClip;
#endif

        public bool IsShown => phase != Phase.Hidden;
        public float HideDuration => hideDuration;

        /// <summary>True while the pack sequence is running.</summary>
        public bool IsPacking => packing;

        /// <summary>The order being (or last) packed.</summary>
        public Order PackingOrder => packingOrder;

        /// <summary>Number of gem copies currently flying or inside the open box (for tests).</summary>
        public int GemCopyCount => gemCopies.Count;

        /// <summary>Raised when the lid closes (the moment the thank-you sound plays).</summary>
        public event Action OnLidClosed;

        /// <summary>Raised when the pack sequence ends, played through or skipped.</summary>
        public event Action OnPackFinished;

        /// <summary>Current uniform-ish scale of the visual (for tests).</summary>
        public float CurrentScale => visual != null ? visual.localScale.x : 0f;

        /// <summary>The shared gift-wrap box shown for gift-wrapped orders (for tests).</summary>
        public GiftWrapPreview WrappedBox => wrappedBox;

        /// <summary>The plain store box shown for plain orders (for tests).</summary>
        public GameObject PlainBox => plainBox;

        /// <summary>The lid of the box in use (for tests).</summary>
        public Transform ActiveLid => activeLid;

        /// <summary>The ribbon group of the box in use (for tests).</summary>
        public Transform ActiveRibbon => activeRibbon;

        private void Awake()
        {
            if (visual == null && transform.childCount > 0)
            {
                visual = transform.GetChild(0);
            }

            restPosition = visual.localPosition;
            visual.localScale = Vector3.zero;
            RememberLid(plainLid);
            RememberLid(wrappedBox != null ? wrappedBox.Lid : null);
        }

        private void OnDisable()
        {
            ResetPack(); // a disabled object stops its coroutines: never leave a half-open box behind
        }

        /// <summary>Seconds the full pack sequence takes for an order with this many gems.</summary>
        public float EstimatePackSeconds(int gemCount)
        {
            int gems = Mathf.Clamp(gemCount, 0, maxGemCopies);
            float flights = gems > 0 ? (gems - 1) * gemIntervalSeconds + gemFlightSeconds + 0.1f : 0.2f;
            return popDuration + lidOpenSeconds + flights + lidCloseSeconds + ribbonSeconds;
        }

        /// <summary>Pops the box up already packed (no pack sequence). <paramref name="gift"/> null = plain store box.</summary>
        public void Show(GiftWrapOptions gift = null)
        {
            ResetPack();
            SelectBox(gift);
            StartPop();
        }

        /// <summary>
        /// Pops the box up and packs the order: the box style, ribbon and card come from the order. Calling it again
        /// (a new order, or a replay) restarts cleanly from the beginning.
        /// </summary>
        public void Pack(Order order)
        {
            ResetPack();
            packingOrder = order;
            SelectBox(order != null ? order.ToGiftOptions() : null);
            StartPop();

            if (activeLid == null || activeRibbon == null)
            {
                return; // nothing to animate: the box just pops up packed
            }

            packing = true;
            activeRibbon.localScale = Vector3.zero;
            if (activeSpin != null)
            {
                activeSpin.SetActive(false);
                activeSpin.transform.localRotation = Quaternion.identity; // lid opens away from the customer
            }

            StartCoroutine(PackRoutine(order));
        }

        /// <summary>Jumps to the end of the pack sequence: lid closed, ribbon tied, gem copies gone.</summary>
        public void SkipPack()
        {
            if (!packing)
            {
                return;
            }

            StopAllCoroutines();
            FinishPack();
        }

        public void Hide()
        {
            if (phase == Phase.Hidden || phase == Phase.Hiding)
            {
                return;
            }

            SkipPack();
            phase = Phase.Hiding;
            timer = 0f;
        }

        public void HideImmediate()
        {
            ResetPack();
            phase = Phase.Hidden;
            if (visual != null)
            {
                visual.localScale = Vector3.zero;
                visual.localPosition = restPosition;
            }

            gameObject.SetActive(false);
        }

        private void SelectBox(GiftWrapOptions gift)
        {
            bool wrapped = gift != null && gift.enabled && wrappedBox != null;
            if (plainBox != null)
            {
                plainBox.SetActive(!wrapped);
            }

            if (wrappedBox != null)
            {
                wrappedBox.gameObject.SetActive(wrapped);
                if (wrapped)
                {
                    wrappedBox.Apply(gift);
                }
            }

            activeLid = wrapped ? wrappedBox.Lid : plainLid;
            activeRibbon = wrapped ? wrappedBox.Ribbon : plainRibbon;
            activeSpin = wrapped && wrappedBox.BoxRoot != null ? wrappedBox.BoxRoot.GetComponent<IdleSpin>() : null;
        }

        private void StartPop()
        {
            gameObject.SetActive(true);
            phase = Phase.Popping;
            timer = 0f;
            visual.localScale = Vector3.zero;

            if (audioSource != null && popClip != null)
            {
                audioSource.PlayOneShot(popClip);
            }
        }

        private IEnumerator PackRoutine(Order order)
        {
            yield return new WaitForSeconds(popDuration);

            yield return Animate(lidOpenSeconds, t => SetLidOpen(EaseOutCubic(t)));

            int count = order != null ? Mathf.Min(order.items.Count, maxGemCopies) : 0;
            for (int i = 0; i < count; i++)
            {
                StartCoroutine(FlyGem(order.items[i], i, count));
                yield return new WaitForSeconds(i < count - 1 ? gemIntervalSeconds : gemFlightSeconds + 0.1f);
            }

            if (count == 0)
            {
                yield return new WaitForSeconds(0.2f);
            }

            yield return Animate(lidCloseSeconds, t => SetLidOpen(1f - EaseInCubic(t)));
            ClearGemCopies(); // they are inside the closed box now
            EmitSparkles(activeLid.position, 16);
            PlayThankYou();
            OnLidClosed?.Invoke();

            activeRibbon.gameObject.SetActive(true);
            yield return Animate(ribbonSeconds, t => activeRibbon.localScale = Vector3.one * EaseOutBack(t, 2.2f));

            FinishPack();
        }

        private IEnumerator FlyGem(OrderItem item, int index, int count)
        {
            GameObject gem = CreateGemCopy(item);
            if (gem == null)
            {
                yield break;
            }

            // Land side by side on the floor of the box (its inside is 12 x 7 cm, the floor of the base is ~4.5 cm up).
            float spread = count > 1 ? Mathf.Lerp(-0.035f, 0.035f, index / (float)(count - 1)) : 0f;
            Vector3 end = new Vector3(spread, 0.045f, (index % 2 == 0 ? -0.012f : 0.012f));
            Vector3 start = flightStart;
            Vector3 fullScale = gem.transform.localScale;
            Quaternion spinAxis = Quaternion.Euler(20f, 0f, 10f);

            float time = 0f;
            while (time < gemFlightSeconds)
            {
                time += Time.deltaTime;
                float t = Mathf.Clamp01(time / gemFlightSeconds);
                float e = EaseInOutSine(t);
                Vector3 position = Vector3.Lerp(start, end, e);
                position.y += arcHeight * 4f * e * (1f - e);
                gem.transform.localPosition = position;
                gem.transform.localRotation = spinAxis * Quaternion.Euler(0f, 540f * e, 0f);
                gem.transform.localScale = fullScale * Mathf.Lerp(0.4f, 1f, EaseOutCubic(Mathf.Min(1f, t * 2f)));
                yield return null;
            }

            EmitSparkles(gem.transform.position, 10);
        }

        private GameObject CreateGemCopy(OrderItem item)
        {
            int shape = (int)item.shape;
            int color = (int)item.color;
            Mesh mesh = gemMeshes != null && shape >= 0 && shape < gemMeshes.Length ? gemMeshes[shape] : null;
            Material material = gemMaterials != null && color >= 0 && color < gemMaterials.Length ? gemMaterials[color] : null;
            if (mesh == null || material == null)
            {
                Debug.LogWarning($"[GiftBox] No mesh/material for a {item.color} {item.shape} gem copy; it is left out of the animation.", this);
                return null;
            }

            var gem = new GameObject("GemCopy_" + item.gemId);
            gem.layer = gameObject.layer;
            gem.transform.SetParent(visual, false);
            gem.transform.localPosition = flightStart;
            gem.AddComponent<MeshFilter>().sharedMesh = mesh;
            var meshRenderer = gem.AddComponent<MeshRenderer>();
            meshRenderer.sharedMaterial = material;
            meshRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            meshRenderer.receiveShadows = false;
            Vector3 size = mesh.bounds.size;
            float largest = Mathf.Max(size.x, Mathf.Max(size.y, size.z));
            gem.transform.localScale = Vector3.one * (largest > 0f ? gemSize / largest : 1f);
            gemCopies.Add(gem);
            return gem;
        }

        private void SetLidOpen(float amount)
        {
            if (activeLid == null || !lidRest.TryGetValue(activeLid, out Pose rest))
            {
                return;
            }

            activeLid.localPosition = rest.position + new Vector3(0f, lidLift * amount, 0.035f * amount);
            activeLid.localRotation = rest.rotation * Quaternion.Euler(lidTilt * amount, 0f, 0f); // front edge up, opens away from the customer
        }

        private void FinishPack()
        {
            bool wasPacking = packing;
            ResetPack();
            if (wasPacking)
            {
                OnPackFinished?.Invoke();
            }
        }

        /// <summary>Puts the box back in its packed resting state (lid closed, ribbon tied, spin on, no gem copies).</summary>
        private void ResetPack()
        {
            packing = false;
            StopAllCoroutines();
            ClearGemCopies();
            if (activeLid != null && lidRest.TryGetValue(activeLid, out Pose rest))
            {
                activeLid.localPosition = rest.position;
                activeLid.localRotation = rest.rotation;
            }

            if (activeRibbon != null)
            {
                activeRibbon.gameObject.SetActive(true);
                activeRibbon.localScale = Vector3.one;
            }

            if (activeSpin != null)
            {
                activeSpin.SetActive(true);
            }
        }

        private void ClearGemCopies()
        {
            foreach (GameObject gem in gemCopies)
            {
                if (gem != null)
                {
                    Destroy(gem);
                }
            }

            gemCopies.Clear();
        }

        private void RememberLid(Transform lid)
        {
            if (lid != null && !lidRest.ContainsKey(lid))
            {
                lidRest[lid] = new Pose(lid.localPosition, lid.localRotation);
            }
        }

        private void EmitSparkles(Vector3 worldPosition, int count)
        {
            if (packSparkles == null)
            {
                return;
            }

            var emit = new ParticleSystem.EmitParams { position = worldPosition, applyShapeToPosition = true };
            packSparkles.Emit(emit, count);
        }

        private void PlayThankYou()
        {
            AudioClip clip = thankYouClip;
#if UNITY_EDITOR
            if (clip == null)
            {
                clip = FindThankYouClipInEditor(); // a file added after the prefab was built still plays in the Editor
            }
#endif
            if (clip == null)
            {
                Debug.LogWarning($"[GiftBox] No audio file whose name starts with '{ThankYouPrefix}' in Assets/_Project/Audio: thank-you sound skipped.", this);
                return;
            }

            if (audioSource != null)
            {
                audioSource.PlayOneShot(clip, thankYouVolume);
            }
        }

#if UNITY_EDITOR
        private static AudioClip FindThankYouClipInEditor()
        {
            if (editorThankYouClip != null)
            {
                return editorThankYouClip;
            }

            foreach (string guid in UnityEditor.AssetDatabase.FindAssets("t:AudioClip", new[] { "Assets/_Project/Audio" }))
            {
                string path = UnityEditor.AssetDatabase.GUIDToAssetPath(guid);
                if (System.IO.Path.GetFileName(path).StartsWith(ThankYouPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    editorThankYouClip = UnityEditor.AssetDatabase.LoadAssetAtPath<AudioClip>(path);
                    return editorThankYouClip;
                }
            }

            return null;
        }
#endif

        private void Update()
        {
            switch (phase)
            {
                case Phase.Popping:
                    timer += Time.deltaTime;
                    float t = Mathf.Clamp01(timer / popDuration);
                    float s = EaseOutBack(t, 1.2f);
                    visual.localScale = Vector3.one * s;
                    visual.localPosition = restPosition + Vector3.down * (1f - t) * 0.03f;
                    if (t >= 1f)
                    {
                        phase = Phase.Shown;
                        timer = 0f;
                    }

                    break;

                case Phase.Shown:
                    if (packing)
                    {
                        // Hold still while packing so the gems land in the right place.
                        visual.localPosition = restPosition;
                        visual.localScale = Vector3.one;
                        timer = 0f;
                        break;
                    }

                    timer += Time.deltaTime;
                    float wave = Mathf.Abs(Mathf.Sin(timer * Mathf.PI * bounceFrequency)); // 0..1 hop
                    visual.localPosition = restPosition + Vector3.up * wave * bounceHeight;
                    float stretch = 1f + (wave - 0.5f) * 2f * squash;
                    visual.localScale = new Vector3(1f / Mathf.Sqrt(stretch), stretch, 1f / Mathf.Sqrt(stretch));
                    break;

                case Phase.Hiding:
                    timer += Time.deltaTime;
                    float h = Mathf.Clamp01(timer / hideDuration);
                    visual.localScale = Vector3.one * (1f - h * h);
                    if (h >= 1f)
                    {
                        HideImmediate();
                    }

                    break;
            }
        }

        private static IEnumerator Animate(float seconds, Action<float> step)
        {
            float time = 0f;
            while (time < seconds)
            {
                time += Time.deltaTime;
                step(Mathf.Clamp01(time / seconds));
                yield return null;
            }

            step(1f);
        }

        private static float EaseOutBack(float t, float overshoot)
        {
            float c3 = overshoot + 1f;
            float x = t - 1f;
            return 1f + c3 * x * x * x + overshoot * x * x;
        }

        private static float EaseOutCubic(float t)
        {
            float x = 1f - t;
            return 1f - x * x * x;
        }

        private static float EaseInCubic(float t)
        {
            return t * t * t;
        }

        private static float EaseInOutSine(float t)
        {
            return -(Mathf.Cos(Mathf.PI * t) - 1f) * 0.5f;
        }
    }
}
