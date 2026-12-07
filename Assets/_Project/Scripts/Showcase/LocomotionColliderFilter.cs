using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Interactables;

namespace GemStore.Showcase
{
    /// <summary>
    /// Keeps the locomotion CharacterController from bumping into things that are not walls: every XRI interactable
    /// (gems, receipt, card, buttons, previews), anything on the UI layer, and any layer listed in
    /// <see cref="extraIgnoredLayers"/>. Held objects otherwise act as an invisible wall in front of the player.
    /// Sits on the XR Origin next to the CharacterController.
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(CharacterController))]
    public class LocomotionColliderFilter : MonoBehaviour
    {
        [SerializeField, Tooltip("Layers the CharacterController never collides with (UI panels by default).")]
        private LayerMask extraIgnoredLayers = 1 << 5;

        private CharacterController body;
        private XRInteractionManager manager;

        private void Awake()
        {
            body = GetComponent<CharacterController>();
            body.excludeLayers |= extraIgnoredLayers;
        }

        private void OnEnable()
        {
            manager = FindAnyObjectByType<XRInteractionManager>();
            if (manager != null)
            {
                manager.interactableRegistered += OnInteractableRegistered;
            }

            foreach (var interactable in FindObjectsByType<XRBaseInteractable>(FindObjectsInactive.Include))
            {
                Ignore(interactable);
            }
        }

        private void OnDisable()
        {
            if (manager != null)
            {
                manager.interactableRegistered -= OnInteractableRegistered;
            }
        }

        private void OnInteractableRegistered(InteractableRegisteredEventArgs args)
        {
            Ignore(args.interactableObject as XRBaseInteractable);
        }

        private void Ignore(XRBaseInteractable interactable)
        {
            if (interactable == null || body == null)
            {
                return;
            }

            foreach (var collider in interactable.colliders)
            {
                if (collider != null)
                {
                    Physics.IgnoreCollision(body, collider, true);
                }
            }
        }
    }
}
