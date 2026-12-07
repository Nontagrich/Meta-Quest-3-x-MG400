using System.Globalization;
using GemStore.Network;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace GemStore.Teleop
{
    /// <summary>
    /// Read-only "Maintenance Controls" help panel: lists what each controller button does in Maintenance mode (taken
    /// from <see cref="MaintenanceFlow"/>'s real bindings) plus a live status line (connection, mode, speed, suction).
    /// Floats to the LEFT of the main Maintenance panel (~0.8 m, below eye level, facing the user). A small on-screen
    /// "Controls" button (ray click or poke - no controller binding) shows/hides it; the choice is kept for the app run.
    /// It only reads MaintenanceFlow's public state and sends nothing. Attached automatically to the MaintenanceFlow
    /// of the Maintenance scene, so it exists only there and goes away with that scene.
    /// </summary>
    [DefaultExecutionOrder(60)]
    public class MaintenanceControlsPanel : MonoBehaviour
    {
        /// <summary>Shown/hidden choice for this app run (survives leaving and re-entering Maintenance).</summary>
        private static bool hidden;
        private static bool hooked;

        // placement: left of the main panel (which sits 0.7 m straight ahead, 0.35 m wide)
        private const float Distance = 0.8f, YawOffset = -38f, Drop = 0.13f;
        private const float Width = 640f, Height = 960f;

        private static readonly Color ChipAX = new Color(0.25f, 0.5f, 0.95f, 1f);
        private static readonly Color ChipBY = new Color(0.9f, 0.18f, 0.15f, 1f);
        private static readonly Color ChipTrigger = new Color(1f, 0.65f, 0.1f, 1f);
        private static readonly Color ChipStick = new Color(0.2f, 0.72f, 0.85f, 1f);
        private static readonly Color ChipPanel = new Color(0.35f, 0.38f, 0.46f, 1f);

        private MaintenanceFlow flow;
        private RectTransform content, toggleRoot;
        private TMP_Text statusText, handText, toggleText;
        private float yaw;
        private bool yawInit;
        private string lastStatus;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            hidden = false;
            hooked = false;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Hook()
        {
            if (hooked) return;
            hooked = true;
            SceneManager.sceneLoaded += (_, _) => AttachIfMaintenance();
        }

        /// <summary>The first scene of a Play session may not raise sceneLoaded (Enter Play Mode without scene reload).</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AttachIfMaintenance()
        {
            MaintenanceFlow f = MaintenanceFlow.Instance != null ? MaintenanceFlow.Instance : FindFirstObjectByType<MaintenanceFlow>();
            if (f != null && f.GetComponent<MaintenanceControlsPanel>() == null) f.gameObject.AddComponent<MaintenanceControlsPanel>();
        }

        private void Start()
        {
            flow = GetComponent<MaintenanceFlow>();
            BuildContent();
            BuildToggle();
            ApplyVisibility();
        }

        // =========================================================================================================
        // UI
        // =========================================================================================================

        private void BuildContent()
        {
            content = FlowUi.NewCanvas("Maint_ControlsHelp", new Vector2(Width, Height), false);
            float top = Height * 0.5f;
            float y = top - 34f;
            FlowUi.NewText("Title", content, 36f, FontStyles.Bold, new Vector2(0f, y), new Vector2(Width - 40f, 44f), FlowUi.Gold).text = "Maintenance Controls";
            y -= 34f;
            handText = FlowUi.NewText("Hand", content, 22f, FontStyles.Normal, new Vector2(0f, y), new Vector2(Width - 40f, 28f), FlowUi.Soft);
            y -= 26f;

            y = Header("MOVE ARM", y, FlowUi.Gold);
            y = Row("A / X", ChipAX, "Hold - arm follows your hand", y);
            y = Row("A / X", ChipAX, "Release - arm stops", y);
            y = Note("Point away from panels. On a panel A / X = click.", y);

            y = Header("UP / DOWN / ROTATE", y, FlowUi.Gold);
            y = Row("Stick", ChipStick, "Up/down (A/X released) - nozzle up/down", y);
            y = Row("Stick", ChipStick, "Left/right, either hand - rotate nozzle (r)", y);
            y = Note("Left = +r, right = -r. Further push = faster. Hand tracking: no stick.", y);

            y = Header("SUCTION", y, FlowUi.Gold);
            y = Row("Trigger", ChipTrigger, "Press - suction ON / OFF (toggle)", y);
            y = Row("Grip", ChipTrigger, "Same as trigger. 2 s between toggles", y);

            y = Header("SAFETY", y, FlowUi.ErrorRed);
            y = Row("B / Y", ChipBY, "<color=#FF5A4A><b>EMERGENCY STOP</b></color> (either hand)", y);
            y = Row("E-STOP", ChipBY, "Panel button - same stop", y);
            y = Row("Reset", ChipPanel, "Red banner Reset, then Move to start", y);

            y = Header("OTHER", y, FlowUi.Gold);
            y = Row("Panel", ChipPanel, "Move to start - arm to start pose", y);
            y = Row("Panel", ChipPanel, "Flip / Rotate 90 - fix arm directions", y);
            y = Row("Panel", ChipPanel, "Change hand, or Exit Maintenance", y);
            y = Row("Speed", ChipPanel, "No +/- button yet (see status)", y);

            Image bar = FlowUi.NewImage("StatusBar", content, new Color(0f, 0f, 0f, 0.45f), true);
            FlowUi.Place(bar.rectTransform, new Vector2(0f, -top + 46f), new Vector2(Width - 30f, 72f));
            bar.raycastTarget = false;
            statusText = FlowUi.NewText("Status", content, 24f, FontStyles.Normal, new Vector2(0f, -top + 46f), new Vector2(Width - 50f, 68f), Color.white);
        }

        private float Header(string label, float y, Color color)
        {
            y -= 8f;
            TMP_Text t = FlowUi.NewText("H_" + label, content, 24f, FontStyles.Bold, new Vector2(0f, y), new Vector2(Width - 40f, 30f), color);
            t.alignment = TextAlignmentOptions.Left;
            t.characterSpacing = 4f;
            t.text = label;
            return y - 32f;
        }

        private float Row(string chip, Color chipColor, string text, float y)
        {
            const float chipW = 110f, left = -Width * 0.5f + 20f;
            Image c = FlowUi.NewImage("Chip_" + chip, content, chipColor, true);
            FlowUi.Place(c.rectTransform, new Vector2(left + chipW * 0.5f, y), new Vector2(chipW, 32f));
            c.raycastTarget = false;
            TMP_Text ct = FlowUi.NewText("Label", c.transform, 21f, FontStyles.Bold, Vector2.zero, Vector2.zero, Color.white);
            FlowUi.Stretch(ct.rectTransform);
            ct.text = chip;
            float textW = Width - 40f - chipW - 12f;
            TMP_Text t = FlowUi.NewText("Text", content, 21f, FontStyles.Normal, new Vector2(left + chipW + 12f + textW * 0.5f, y), new Vector2(textW, 36f), Color.white);
            t.alignment = TextAlignmentOptions.Left;
            t.enableAutoSizing = true;
            t.fontSizeMin = 20f;
            t.fontSizeMax = 24f;
            t.text = text;
            return y - 38f;
        }

        private float Note(string text, float y)
        {
            TMP_Text t = FlowUi.NewText("Note", content, 20f, FontStyles.Italic, new Vector2(0f, y + 2f), new Vector2(Width - 40f, 26f), FlowUi.Soft);
            t.alignment = TextAlignmentOptions.Left;
            t.text = text;
            return y - 28f;
        }

        private void BuildToggle()
        {
            toggleRoot = FlowUi.NewCanvas("Maint_ControlsToggle", new Vector2(220f, 64f));
            toggleRoot.GetComponentInChildren<Image>().color = new Color(0f, 0f, 0f, 0f);
            Button b = FlowUi.NewButton("ControlsButton", toggleRoot, Vector2.zero, new Vector2(220f, 64f), FlowUi.Secondary, Color.white, "Controls", 26f, out toggleText);
            b.onClick.AddListener(Toggle);
        }

        public void Toggle()
        {
            hidden = !hidden;
            ApplyVisibility();
        }

        private void ApplyVisibility()
        {
            if (content != null) content.gameObject.SetActive(!hidden);
            if (toggleText != null) toggleText.text = hidden ? "Controls  ▼" : "Controls  ▲";
        }

        public static bool Hidden => hidden;

        // =========================================================================================================
        // Update: placement + read-only status
        // =========================================================================================================

        private void LateUpdate()
        {
            if (flow == null || content == null) return;
            Place();
            UpdateStatus();
        }

        /// <summary>Same lazy gaze-follow as the main panel, but offset to the left and a bit lower.</summary>
        private void Place()
        {
            Camera cam = Camera.main;
            if (cam == null) return;
            Transform ct = cam.transform;
            float camYaw = ct.eulerAngles.y;
            if (!yawInit) { yaw = camYaw; yawInit = true; }
            float speed = Mathf.Abs(Mathf.DeltaAngle(yaw, camYaw)) > 18f ? 70f : 6f;
            yaw = Mathf.MoveTowardsAngle(yaw, camYaw, speed * Time.unscaledDeltaTime);
            Vector3 dir = Quaternion.Euler(0f, yaw + YawOffset, 0f) * Vector3.forward;
            Quaternion rot = Quaternion.LookRotation(dir, Vector3.up);   // faces the user
            Vector3 pos = ct.position + dir * Distance + Vector3.down * Drop;
            content.SetPositionAndRotation(pos, rot);
            float halfH = Height * 0.5f * FlowUi.CanvasScale;
            toggleRoot.SetPositionAndRotation(pos + Vector3.up * (halfH + 0.022f), rot);
        }

        private void UpdateStatus()
        {
            if (hidden) return;
            RobotLink link = RobotLink.Instance;
            bool connected = link != null && link.IsConnected;
            string mode = flow.EStopActive ? "<color=#FF5A4A><b>E-STOP</b></color>"
                : flow.MovingToStart || flow.StartState == StartPhase.Moving ? "<color=#FFC733>Moving to start</color>"
                : flow.Step != MaintStep.Control ? "Idle"
                : flow.Following ? "<color=#FFC733>Following</color>"
                : flow.Zjogging ? (flow.JogVr != 0f ? "<color=#5BC8FF>R jog</color>" : "<color=#5BC8FF>Z jog</color>")
                : "Idle";
            string s = (connected ? "<color=#5BD16E>● Connected</color>" : "<color=#FF5A4A>● Not connected</color>")
                       + "    Mode: " + mode
                       + "\nSpeed " + flow.LiveSpeedPercent.ToString(CultureInfo.InvariantCulture) + " %"
                       + "    Suction " + (flow.SuctionOn ? "<color=#FFC733>ON</color>" : "OFF")
                       + "    r " + flow.RobotR.ToString("F1", CultureInfo.InvariantCulture) + "°";
            if (s != lastStatus) { lastStatus = s; statusText.text = s; }

            string hand = flow.Hand == MaintHand.Left ? "Your hand: LEFT  (X = move, Y = E-STOP)"
                : flow.Hand == MaintHand.Right ? "Your hand: RIGHT  (A = move, B = E-STOP)"
                : "Hand not chosen yet";
            if (handText.text != hand) handText.text = hand;
        }
    }
}
