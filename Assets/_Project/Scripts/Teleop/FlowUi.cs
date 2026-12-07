using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.UI;

namespace GemStore.Teleop
{
    /// <summary>World Space UI building blocks of the Maintenance flow: dark translucent panels, gold accent, TextMeshPro.</summary>
    public static class FlowUi
    {
        public static readonly Color PanelColor = new Color(0.05f, 0.06f, 0.09f, 0.82f);
        public static readonly Color Gold = new Color(1f, 0.78f, 0.2f, 1f);
        public static readonly Color Secondary = new Color(0.22f, 0.25f, 0.32f, 1f);
        public static readonly Color Soft = new Color(1f, 1f, 1f, 0.62f);
        public static readonly Color ErrorRed = new Color(0.9f, 0.18f, 0.15f, 1f);
        public static readonly Color Good = new Color(0.3f, 0.85f, 0.4f, 1f);
        public static readonly Color Amber = new Color(1f, 0.65f, 0.1f, 1f);

        /// <summary>Text sizes in canvas pixels; the canvas scale is 0.0005, so 36 px = 1.8 cm = readable at 0.5-1 m.</summary>
        public const float Big = 36f, Small = 26f;
        public const float CanvasScale = 0.0005f;

        private static Sprite roundedSprite, circleSprite;

        private static Sprite MakeSprite(int size, float radius, bool sliced)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float cx = Mathf.Clamp(x + 0.5f, radius, size - radius), cy = Mathf.Clamp(y + 0.5f, radius, size - radius);
                    float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), new Vector2(cx, cy));
                    px[y * size + x] = new Color32(255, 255, 255, (byte)(Mathf.Clamp01(radius - d + 0.5f) * 255f));
                }
            }

            tex.SetPixels32(px);
            tex.Apply();
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect,
                sliced ? new Vector4(radius, radius, radius, radius) : Vector4.zero);
        }

        public static Sprite Rounded() => roundedSprite != null ? roundedSprite : roundedSprite = MakeSprite(64, 22f, true);

        public static Sprite Circle() => circleSprite != null ? circleSprite : circleSprite = MakeSprite(64, 32f, false);

        public static RectTransform NewCanvas(string name, Vector2 size, bool interactive = true)
        {
            var go = new GameObject(name, typeof(RectTransform));
            var rect = go.GetComponent<RectTransform>();
            rect.sizeDelta = size;
            rect.localScale = Vector3.one * CanvasScale;
            go.AddComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            go.layer = LayerMask.NameToLayer("UI");
            if (interactive) go.AddComponent<TrackedDeviceGraphicRaycaster>();
            Image bg = NewImage("Background", rect, PanelColor, true);
            bg.raycastTarget = false;
            Stretch(bg.rectTransform);
            return rect;
        }

        public static Image NewImage(string name, Transform parent, Color color, bool rounded)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            go.layer = parent.gameObject.layer;
            var img = go.AddComponent<Image>();
            img.color = color;
            if (rounded) { img.sprite = Rounded(); img.type = Image.Type.Sliced; }
            return img;
        }

        public static TMP_Text NewText(string name, Transform parent, float size, FontStyles style, Vector2 pos, Vector2 box, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            go.layer = parent.gameObject.layer;
            Place((RectTransform)go.transform, pos, box);
            var t = go.AddComponent<TextMeshProUGUI>();
            t.fontSize = size;
            t.fontStyle = style;
            t.color = color;
            t.alignment = TextAlignmentOptions.Center;
            t.textWrappingMode = TextWrappingModes.Normal;
            t.raycastTarget = false;
            return t;
        }

        public static Button NewButton(string name, Transform parent, Vector2 pos, Vector2 size, Color fill, Color textColor, string label, float fontSize, out TMP_Text text)
        {
            Image img = NewImage(name, parent, fill, true);
            Place(img.rectTransform, pos, size);
            var button = img.gameObject.AddComponent<Button>();
            button.targetGraphic = img;
            button.navigation = new Navigation { mode = Navigation.Mode.None };
            ColorBlock cb = button.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(1.15f, 1.15f, 1.15f);
            cb.pressedColor = new Color(0.7f, 0.7f, 0.7f);
            cb.disabledColor = new Color(0.5f, 0.5f, 0.5f, 0.6f);
            button.colors = cb;
            text = NewText("Label", img.transform, fontSize, FontStyles.Bold, Vector2.zero, Vector2.zero, textColor);
            Stretch(text.rectTransform);
            text.text = label;
            return button;
        }

        public static void Place(RectTransform r, Vector2 pos, Vector2 size)
        {
            r.anchorMin = r.anchorMax = r.pivot = new Vector2(0.5f, 0.5f);
            r.anchoredPosition = pos;
            r.sizeDelta = size;
        }

        public static void Stretch(RectTransform r)
        {
            r.anchorMin = Vector2.zero;
            r.anchorMax = Vector2.one;
            r.offsetMin = r.offsetMax = Vector2.zero;
        }

        /// <summary>Single-line input field (host:port).</summary>
        public static TMP_InputField NewInput(string name, Transform parent, Vector2 pos, Vector2 size, string placeholder)
        {
            Image bg = NewImage(name, parent, new Color(0.08f, 0.08f, 0.1f, 1f), true);
            Place(bg.rectTransform, pos, size);
            var area = new GameObject("TextArea", typeof(RectTransform), typeof(RectMask2D));
            area.transform.SetParent(bg.transform, false);
            area.layer = bg.gameObject.layer;
            var areaRect = (RectTransform)area.transform;
            Stretch(areaRect);
            areaRect.offsetMin = new Vector2(14f, 4f);
            areaRect.offsetMax = new Vector2(-14f, -4f);
            TMP_Text text = NewText("Text", area.transform, Big, FontStyles.Normal, Vector2.zero, Vector2.zero, Color.white);
            Stretch(text.rectTransform);
            text.alignment = TextAlignmentOptions.Left;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            TMP_Text hint = NewText("Placeholder", area.transform, Big, FontStyles.Italic, Vector2.zero, Vector2.zero, new Color(1f, 1f, 1f, 0.35f));
            Stretch(hint.rectTransform);
            hint.alignment = TextAlignmentOptions.Left;
            hint.textWrappingMode = TextWrappingModes.NoWrap;
            hint.text = placeholder;
            var input = bg.gameObject.AddComponent<TMP_InputField>();
            bg.raycastTarget = true;
            input.targetGraphic = bg;
            input.textViewport = areaRect;
            input.textComponent = text;
            input.placeholder = hint;
            input.lineType = TMP_InputField.LineType.SingleLine;
            input.characterLimit = 21;
            return input;
        }

        public static TMP_Text NewWorldLabel(string name, float size, Vector2 box, Color color, string text)
        {
            var go = new GameObject(name);
            var t = go.AddComponent<TextMeshPro>();
            t.fontSize = size;
            t.fontStyle = FontStyles.Bold;
            t.alignment = TextAlignmentOptions.Center;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.rectTransform.sizeDelta = box;
            t.color = color;
            t.text = text;
            go.SetActive(false);
            return t;
        }

        public static void Billboard(Transform t, Vector3 position, Camera cam)
        {
            t.position = position;
            if (cam != null) t.rotation = Quaternion.LookRotation(position - cam.transform.position);
        }

        public static LineRenderer NewLine(string name, Color color, float width, int points, bool loop)
        {
            var go = new GameObject(name);
            var line = go.AddComponent<LineRenderer>();
            line.useWorldSpace = true;
            line.widthMultiplier = width;
            line.numCapVertices = 2;
            line.loop = loop;
            line.positionCount = points;
            line.sharedMaterial = FlowShaders.UnlitMaterial(color);
            line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            line.receiveShadows = false;
            line.enabled = false;
            return line;
        }

        public static GameObject NewSphere(string name, float diameter, Color color)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            go.name = name;
            go.transform.localScale = Vector3.one * diameter;
            Collider col = go.GetComponent<Collider>();
            if (col != null) Object.Destroy(col);
            var renderer = go.GetComponent<Renderer>();
            renderer.sharedMaterial = FlowShaders.UnlitMaterial(color);
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            go.SetActive(false);
            return go;
        }

        public static void SetColor(GameObject go, Color color)
        {
            var renderer = go.GetComponent<Renderer>();
            if (renderer != null && renderer.sharedMaterial != null) renderer.sharedMaterial.color = color;
        }
    }
}
