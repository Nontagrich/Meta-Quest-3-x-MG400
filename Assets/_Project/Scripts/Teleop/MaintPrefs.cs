using UnityEngine;

namespace GemStore.Teleop
{
    /// <summary>Which hand the technician steers with. None = not chosen yet.</summary>
    public enum MaintHand
    {
        None = 0,
        Left = 1,
        Right = 2
    }

    /// <summary>
    /// What the Maintenance mode remembers between sessions (PlayerPrefs): the chosen hand, the axis map
    /// (flips / rotation of the hand-to-robot mapping) and the controller tip offset in mm.
    /// </summary>
    public static class MaintPrefs
    {
        private const string HandKey = "GemStore.Maint.Hand";
        private const string FlipLrKey = "GemStore.Maint.FlipLR";
        private const string FlipFbKey = "GemStore.Maint.FlipFB";
        private const string TurnsKey = "GemStore.Maint.Turns";
        private const string TipKey = "GemStore.Maint.TipMm";

        public static MaintHand Hand
        {
            get
            {
                int v = PlayerPrefs.GetInt(HandKey, 0);
                return v == 1 ? MaintHand.Left : v == 2 ? MaintHand.Right : MaintHand.None;
            }
            set
            {
                PlayerPrefs.SetInt(HandKey, (int)value);
                PlayerPrefs.Save();
            }
        }

        public static AxisMap Map
        {
            get => new AxisMap
            {
                flipLeftRight = PlayerPrefs.GetInt(FlipLrKey, 0) != 0,
                flipForwardBack = PlayerPrefs.GetInt(FlipFbKey, 0) != 0,
                quarterTurns = PlayerPrefs.GetInt(TurnsKey, 0)
            };
            set
            {
                PlayerPrefs.SetInt(FlipLrKey, value.flipLeftRight ? 1 : 0);
                PlayerPrefs.SetInt(FlipFbKey, value.flipForwardBack ? 1 : 0);
                PlayerPrefs.SetInt(TurnsKey, value.Turns);
                PlayerPrefs.Save();
            }
        }

        /// <summary>Extra length along the controller's forward axis to reach the real tip, in mm.</summary>
        public static float TipForwardMm
        {
            get => PlayerPrefs.GetFloat(TipKey, 0f);
            set
            {
                PlayerPrefs.SetFloat(TipKey, Mathf.Clamp(value, -60f, 60f));
                PlayerPrefs.Save();
            }
        }

        /// <summary>Editor tests: start from a known state.</summary>
        public static void Clear()
        {
            foreach (string key in new[] { HandKey, FlipLrKey, FlipFbKey, TurnsKey, TipKey }) PlayerPrefs.DeleteKey(key);
            PlayerPrefs.Save();
        }
    }
}
