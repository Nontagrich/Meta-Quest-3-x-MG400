using System;
using System.Collections.Generic;
using UnityEngine;

namespace GemStore.Showcase
{
    public enum GemStockState
    {
        Available,
        InCart,
        Sold
    }

    /// <summary>
    /// Each gem is a unique real item (the robot physically picks it from its slot), so a sold gem can never be
    /// sold again during this session. This is the single source of truth for which gems are sold. The sold state
    /// lives only in memory: every app start begins with all gems Available (the staff restock the table).
    /// </summary>
    [DisallowMultipleComponent]
    public class StockManager : MonoBehaviour
    {
        // Key used by older builds that persisted the sold state; deleted on start so it can never come back.
        private const string LegacyPrefsKey = "GemStore.SoldGemIds";

        private static StockManager instance;
        private static bool quitting;

        private readonly HashSet<string> soldIds = new HashSet<string>();

        /// <summary>Raised with the gem that was just marked sold (lets the showcase remove it from its slot at once).</summary>
        public event Action<GemData> OnGemSold;

        /// <summary>Raised after every sold gem is reset back to Available.</summary>
        public event Action OnReset;

        /// <summary>The stock manager. Finds one in the scene, or creates one if there is none.</summary>
        public static StockManager Instance
        {
            get
            {
                if (instance == null && !quitting)
                {
                    instance = FindAnyObjectByType<StockManager>();
                    if (instance == null)
                    {
                        instance = new GameObject("StockManager").AddComponent<StockManager>();
                    }
                }

                return instance;
            }
        }

        /// <summary>True when a stock manager exists. Use in OnDisable/OnDestroy so shutting down does not create one.</summary>
        public static bool HasInstance => instance != null;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            instance = null;
            quitting = false;
        }

        private void Awake()
        {
            if (instance != null && instance != this)
            {
                Destroy(this);
                return;
            }

            instance = this;
            soldIds.Clear();
            if (PlayerPrefs.HasKey(LegacyPrefsKey))
            {
                PlayerPrefs.DeleteKey(LegacyPrefsKey);
                PlayerPrefs.Save();
            }
        }

        private void OnDestroy()
        {
            if (instance == this)
            {
                instance = null;
            }
        }

        private void OnApplicationQuit()
        {
            quitting = true;
        }

#if UNITY_EDITOR
        private void Update()
        {
            if (UnityEngine.InputSystem.Keyboard.current != null && UnityEngine.InputSystem.Keyboard.current.f11Key.wasPressedThisFrame)
            {
                ResetAll();
                Debug.Log("[Stock] F11: all gems reset to Available.");
            }
        }

        /// <summary>Editor-only shortcut: clears the sold state even without entering Play mode.</summary>
        [UnityEditor.MenuItem("GemStore/Debug/Reset All Gems To Available")]
        private static void EditorResetAll()
        {
            if (HasInstance)
            {
                Instance.ResetAll();
            }
            else
            {
                Debug.Log("[Stock] Not in Play mode: the sold state is session-only, nothing to reset.");
            }
        }
#endif

        public bool IsSold(GemData gem)
        {
            return gem != null && !string.IsNullOrEmpty(gem.Id) && soldIds.Contains(gem.Id);
        }

        /// <summary>Available / InCart / Sold for this gem. InCart follows the current cart contents, Sold lasts until the app restarts.</summary>
        public GemStockState GetState(GemData gem)
        {
            if (IsSold(gem))
            {
                return GemStockState.Sold;
            }

            if (GemStore.Payment.CartManager.HasInstance && GemStore.Payment.CartManager.Instance.Contains(gem))
            {
                return GemStockState.InCart;
            }

            return GemStockState.Available;
        }

        /// <summary>Marks a gem sold for the rest of this session. Returns false if it has no id or was already sold.</summary>
        public bool MarkSold(GemData gem)
        {
            if (gem == null || string.IsNullOrEmpty(gem.Id))
            {
                return false;
            }

            if (!soldIds.Add(gem.Id))
            {
                return false; // already sold: never sell the same real gem twice
            }

            OnGemSold?.Invoke(gem);
            return true;
        }

        /// <summary>Demo reset: every sold gem goes back to Available.</summary>
        public void ResetAll()
        {
            if (soldIds.Count == 0)
            {
                return;
            }

            soldIds.Clear();
            OnReset?.Invoke();
        }
    }
}
