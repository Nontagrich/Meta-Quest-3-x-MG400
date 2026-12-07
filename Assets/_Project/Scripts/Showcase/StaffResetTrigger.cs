using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.Interactables;

namespace GemStore.Showcase
{
    /// <summary>
    /// Hidden staff gesture: hold select (grab/poke/ray trigger) on the store logo for <see cref="holdSeconds"/>
    /// to bring up a confirm panel that resets every sold gem back to Available (demo reset).
    /// Needs an <see cref="XRSimpleInteractable"/> + collider on this object (added once in the Editor).
    /// </summary>
    [RequireComponent(typeof(XRSimpleInteractable))]
    public class StaffResetTrigger : MonoBehaviour
    {
        private const float CanvasScale = 0.0012f;
        private const float CanvasWidth = 560f;
        private const float CanvasHeight = 280f;

        [SerializeField, Min(0.5f)] private float holdSeconds = 3f;
        [SerializeField] private XRSimpleInteractable interactable;

        private float heldTime;
        private bool held;
        private bool confirmShown;
        private GameObject confirmPanel;

        private void Reset()
        {
            interactable = GetComponent<XRSimpleInteractable>();
        }

        private void OnEnable()
        {
            if (interactable == null)
            {
                interactable = GetComponent<XRSimpleInteractable>();
            }

            if (interactable != null)
            {
                interactable.selectEntered.AddListener(OnSelectEntered);
                interactable.selectExited.AddListener(OnSelectExited);
            }
        }

        private void OnDisable()
        {
            if (interactable != null)
            {
                interactable.selectEntered.RemoveListener(OnSelectEntered);
                interactable.selectExited.RemoveListener(OnSelectExited);
            }

            held = false;
            heldTime = 0f;
        }

        private void OnSelectEntered(UnityEngine.XR.Interaction.Toolkit.SelectEnterEventArgs args)
        {
            held = true;
            heldTime = 0f;
        }

        private void OnSelectExited(UnityEngine.XR.Interaction.Toolkit.SelectExitEventArgs args)
        {
            held = false;
            heldTime = 0f;
        }

        private void Update()
        {
#if UNITY_EDITOR
            if (UnityEngine.InputSystem.Keyboard.current != null && UnityEngine.InputSystem.Keyboard.current.f12Key.wasPressedThisFrame)
            {
                ShowConfirm();
            }
#endif

            if (!held || confirmShown)
            {
                return;
            }

            heldTime += Time.deltaTime;
            if (heldTime >= holdSeconds)
            {
                held = false;
                heldTime = 0f;
                ShowConfirm();
            }
        }

        private void ShowConfirm()
        {
            if (confirmShown)
            {
                return;
            }

            confirmShown = true;
            if (confirmPanel == null)
            {
                BuildConfirmPanel();
            }

            PlacePanel();
            confirmPanel.SetActive(true);
        }

        private void HideConfirm()
        {
            confirmShown = false;
            if (confirmPanel != null)
            {
                confirmPanel.SetActive(false);
            }
        }

        private void OnConfirmClicked()
        {
            StockManager.Instance.ResetAll();
            HideConfirm();
        }

        private void OnCancelClicked()
        {
            HideConfirm();
        }

        private void PlacePanel()
        {
            Vector3 offset = transform.forward * 0.5f;
            confirmPanel.transform.position = transform.position + offset;
            confirmPanel.transform.rotation = Quaternion.LookRotation(offset.normalized, Vector3.up);
        }

        private void BuildConfirmPanel()
        {
            confirmPanel = new GameObject("StaffResetConfirmPanel");
            confirmPanel.transform.SetParent(null, false);

            var canvas = confirmPanel.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            confirmPanel.AddComponent<CanvasScaler>();
            confirmPanel.AddComponent<GraphicRaycaster>();

            var rootRect = confirmPanel.GetComponent<RectTransform>();
            rootRect.sizeDelta = new Vector2(CanvasWidth, CanvasHeight);
            rootRect.localScale = Vector3.one * CanvasScale;

            var background = confirmPanel.AddComponent<Image>();
            background.color = new Color(0.08f, 0.08f, 0.1f, 0.95f);

            TextMeshProUGUI label = CreateLabel("Message", confirmPanel.transform, "Reset all gems to Available?", 40f,
                new Vector2(0f, CanvasHeight * 0.5f - 70f), new Vector2(CanvasWidth - 60f, 110f));
            label.color = Color.white;

            CreateButton("ConfirmButton", confirmPanel.transform, "Confirm", new Color(0.30f, 0.78f, 0.45f),
                new Vector2(-CanvasWidth * 0.25f, -CanvasHeight * 0.5f + 60f), OnConfirmClicked);
            CreateButton("CancelButton", confirmPanel.transform, "Cancel", new Color(0.35f, 0.37f, 0.42f),
                new Vector2(CanvasWidth * 0.25f, -CanvasHeight * 0.5f + 60f), OnCancelClicked);

            confirmPanel.SetActive(false);
        }

        private static TextMeshProUGUI CreateLabel(string goName, Transform parent, string text, float fontSize, Vector2 position, Vector2 size)
        {
            var go = new GameObject(goName);
            go.transform.SetParent(parent, false);
            var rect = go.AddComponent<RectTransform>();
            rect.anchoredPosition = position;
            rect.sizeDelta = size;

            var label = go.AddComponent<TextMeshProUGUI>();
            label.text = text;
            label.fontSize = fontSize;
            label.alignment = TextAlignmentOptions.Center;
            label.textWrappingMode = TextWrappingModes.Normal;
            return label;
        }

        private static void CreateButton(string goName, Transform parent, string text, Color color, Vector2 position, UnityEngine.Events.UnityAction onClick)
        {
            var go = new GameObject(goName);
            go.transform.SetParent(parent, false);
            var rect = go.AddComponent<RectTransform>();
            rect.anchoredPosition = position;
            rect.sizeDelta = new Vector2(CanvasWidth * 0.42f, 90f);

            var image = go.AddComponent<Image>();
            image.color = color;

            var button = go.AddComponent<Button>();
            button.targetGraphic = image;
            button.onClick.AddListener(onClick);

            TextMeshProUGUI label = CreateLabel("Label", go.transform, text, 36f, Vector2.zero, rect.sizeDelta);
            label.color = new Color(0.08f, 0.08f, 0.1f);
        }
    }
}
