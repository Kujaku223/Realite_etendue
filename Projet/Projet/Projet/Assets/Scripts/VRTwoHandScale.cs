using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.Interaction.Toolkit.Inputs;
using UnityEngine.XR.Interaction.Toolkit.Interactables;
using UnityEngine.XR.Interaction.Toolkit.Interactors;

/// <summary>Hold both triggers over an object to resize it around its fixed pivot.</summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(VRGrabObject))]
public sealed class VRTwoHandScale : MonoBehaviour
{
    const float k_MinimumHandSeparation = 0.01f;

    [SerializeField, Range(0.01f, 1f)]
    [Tooltip("Smallest size relative to the object's initial world scale.")]
    float m_MinimumScaleMultiplier = 0.25f;

    [SerializeField, Min(1f)]
    [Tooltip("Largest size relative to the object's initial world scale.")]
    float m_MaximumScaleMultiplier = 4f;

    // A latched pair must not resize another object when its rays drift away.
    static VRTwoHandScale s_ActiveScale;

    VRGrabObject m_Grab;
    XRGrabInteractable m_Interactable;
    Rigidbody m_Body;
    XRBaseInputInteractor m_Left;
    XRBaseInputInteractor m_Right;
    Vector3 m_InitialWorldScale;
    Vector3 m_StartScale;
    Vector3 m_LockedPosition;
    Quaternion m_LockedRotation;
    float m_StartMultiplier;
    float m_StartSeparation;
    bool m_WasKinematic;
    bool m_UsedGravity;
    CapsuleCollider m_PlayerCapsule;

    public bool isScaling { get; private set; }

    /// <summary>
    /// Size given by the player, relative to the object's starting size (1 = unchanged, 0 = not started yet).
    /// Resizing the house with the object inside does not change it (see ApplyInheritedScaleFactor).
    /// </summary>
    public float scaleMultiplier => CurrentMultiplier();

    /// <summary>Raised once when a resize reaches the maximum size; re-armed after shrinking a little.</summary>
    public event System.Action reachedMaximumScale;
    const float k_MaximumReachedRatio = 0.999f;
    const float k_MaximumRearmRatio = 0.97f;
    bool m_AtMaximumScale;

    /// <summary>The current size becomes the starting size again (multiplier 1), e.g. after a respawn.</summary>
    internal void ResetStartingSize()
    {
        m_InitialWorldScale = transform.lossyScale;
        m_AtMaximumScale = false;
    }

    internal void ApplyInheritedScaleFactor(float factor)
    {
        if (factor > 0f && !float.IsInfinity(factor) && !float.IsNaN(factor))
            m_InitialWorldScale *= factor;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetLock()
    {
        s_ActiveScale = null;
    }

    void Awake()
    {
        m_Grab = GetComponent<VRGrabObject>();
        m_Interactable = GetComponent<XRGrabInteractable>();
        m_Body = GetComponent<Rigidbody>();
    }

    // Spawners finish assigning parent/world size immediately after Instantiate.
    void Start() => m_InitialWorldScale = transform.lossyScale;

    void OnDisable() => EndScale();

    void OnValidate()
    {
        m_MinimumScaleMultiplier = Mathf.Clamp(m_MinimumScaleMultiplier, 0.01f, 1f);
        m_MaximumScaleMultiplier = Mathf.Max(1f, m_MaximumScaleMultiplier);
    }

    void LateUpdate()
    {
        if (isScaling)
        {
            if (!CanContinue())
            {
                EndScale();
                return;
            }

            float separation = Vector3.Distance(m_Left.transform.position, m_Right.transform.position);
            float multiplier = Mathf.Clamp(m_StartMultiplier * separation / m_StartSeparation,
                m_MinimumScaleMultiplier, m_MaximumScaleMultiplier);
            ApplyScaleWithPlayerContact(multiplier, separation);
            UpdateMaximumScaleCue();
            ApplyLockedPose();
            return;
        }

        if (s_ActiveScale != null || !m_Grab.isActiveAndEnabled || m_Grab.interactionBlocked ||
            !m_Interactable.isActiveAndEnabled || m_Interactable.isSelected)
            return;

        XRBaseInputInteractor left = null;
        XRBaseInputInteractor right = null;
        foreach (var hovering in m_Interactable.interactorsHovering)
        {
            if (!(hovering is XRBaseInputInteractor controller) ||
                !IsTriggerHeld(controller))
                continue;

            if (controller.handedness == InteractorHandedness.Left)
                left = controller;
            else if (controller.handedness == InteractorHandedness.Right)
                right = controller;
        }

        if (left != null && right != null)
            BeginScale(left, right);
    }

    void BeginScale(XRBaseInputInteractor left, XRBaseInputInteractor right)
    {
        float separation = Vector3.Distance(left.transform.position, right.transform.position);
        if (separation < k_MinimumHandSeparation)
            return;

        m_Left = left;
        m_Right = right;
        var origin = left.GetComponentInParent<XROrigin>();
        var playerCapsuleObject = origin != null ? origin.transform.Find("Player Scale Capsule") : null;
        m_PlayerCapsule = playerCapsuleObject != null ? playerCapsuleObject.GetComponent<CapsuleCollider>() : null;
        m_StartSeparation = separation;
        m_StartScale = transform.localScale;

        // Rebase each lock from the actual scale, so regrabbing never resets the size.
        float initialLength = m_InitialWorldScale.magnitude;
        if (initialLength < Mathf.Epsilon)
            return;
        m_StartMultiplier = transform.lossyScale.magnitude / initialLength;
        if (m_StartMultiplier < Mathf.Epsilon)
            return;

        VRHouseInteractionLock.PrepareForInteraction(m_Interactable);
        // Preparing an item can detach it while preserving its world size.
        m_StartScale = transform.localScale;
        m_LockedPosition = transform.position;
        m_LockedRotation = transform.rotation;
        m_WasKinematic = m_Body.isKinematic;
        m_UsedGravity = m_Body.useGravity;
        ClearVelocity();
        m_Body.isKinematic = true;
        m_Body.useGravity = false;
        isScaling = true;
        s_ActiveScale = this;
        // Already at the maximum when grabbed: no cue until the object has been shrunk a little.
        m_AtMaximumScale = CurrentMultiplier() >= m_MaximumScaleMultiplier * k_MaximumReachedRatio;
        ApplyLockedPose();
    }

    float CurrentMultiplier()
    {
        float initialLength = m_InitialWorldScale.magnitude;
        return initialLength < Mathf.Epsilon ? 0f : transform.lossyScale.magnitude / initialLength;
    }

    // Uses the size actually applied, so growth blocked by the player's body does not count as the limit.
    void UpdateMaximumScaleCue()
    {
        float current = CurrentMultiplier();
        if (!m_AtMaximumScale && current >= m_MaximumScaleMultiplier * k_MaximumReachedRatio)
        {
            m_AtMaximumScale = true;
            reachedMaximumScale?.Invoke();
        }
        else if (m_AtMaximumScale && current < m_MaximumScaleMultiplier * k_MaximumRearmRatio)
        {
            m_AtMaximumScale = false;
        }
    }

    void ApplyScaleWithPlayerContact(float multiplier, float separation)
    {
        Vector3 currentScale = transform.localScale;
        Vector3 desiredScale = m_StartScale * (multiplier / m_StartMultiplier);
        if (m_PlayerCapsule == null || !m_PlayerCapsule.enabled ||
            !m_PlayerCapsule.gameObject.activeInHierarchy ||
            desiredScale.sqrMagnitude <= currentScale.sqrMagnitude)
        {
            // Shrinking is always available, including while already overlapping.
            transform.localScale = desiredScale;
            return;
        }

        if (OverlapsPlayer())
        {
            RebaseScale(separation);
            return;
        }

        // Query the actual collider shapes before accepting a larger scale.
        // ComputePenetration does not require waiting for a physics/trigger event.
        transform.localScale = desiredScale;
        if (!OverlapsPlayer())
            return;

        // Approach contact without allowing a large one-frame step into the player.
        float allowed = 0f;
        float blocked = 1f;
        for (int i = 0; i < 8; ++i)
        {
            float fraction = (allowed + blocked) * 0.5f;
            transform.localScale = Vector3.Lerp(currentScale, desiredScale, fraction);
            if (OverlapsPlayer())
                blocked = fraction;
            else
                allowed = fraction;
        }

        transform.localScale = Vector3.Lerp(currentScale, desiredScale, allowed);
        Physics.SyncTransforms();
        RebaseScale(separation);
    }

    bool OverlapsPlayer()
    {
        // Sync changed collider scales and the player capsule before the query,
        // including when automatic transform synchronization is disabled.
        Physics.SyncTransforms();
        CapsuleCollider player = m_PlayerCapsule;
        foreach (var collider in m_Interactable.colliders)
        {
            if (collider == null || !collider.enabled || collider.isTrigger ||
                !collider.gameObject.activeInHierarchy)
                continue;

            if (Physics.ComputePenetration(collider, collider.transform.position, collider.transform.rotation,
                player, player.transform.position, player.transform.rotation, out _, out _))
                return true;
        }

        return false;
    }

    void RebaseScale(float separation)
    {
        // Discard blocked hand movement so shrinking responds immediately and
        // moving away from the player does not release accumulated growth.
        m_StartScale = transform.localScale;
        m_StartMultiplier = transform.lossyScale.magnitude / m_InitialWorldScale.magnitude;
        m_StartSeparation = Mathf.Max(k_MinimumHandSeparation, separation);
    }

    bool CanContinue()
    {
        return m_Grab.isActiveAndEnabled && !m_Grab.interactionBlocked && m_Interactable.isActiveAndEnabled &&
            !m_Interactable.isSelected && IsTriggerHeld(m_Left) && IsTriggerHeld(m_Right);
    }

    static bool IsTriggerHeld(XRBaseInputInteractor controller)
    {
        if (controller == null || !controller.isActiveAndEnabled || controller.hasSelection ||
            !controller.activateInput.ReadIsPerformed())
            return false;

        // A sibling direct/ray interactor on this hand may be carrying something.
        if (controller.containingGroup?.activeInteractor is IXRSelectInteractor active && active.hasSelection)
            return false;

        TrackingStatus status;
        if (controller.handedness == InteractorHandedness.Left)
            status = XRInputTrackingAggregator.GetLeftControllerStatus();
        else if (controller.handedness == InteractorHandedness.Right)
            status = XRInputTrackingAggregator.GetRightControllerStatus();
        else
            return false;

        const InputTrackingState pose = InputTrackingState.Position | InputTrackingState.Rotation;
        return status.isConnected && (status.isTracked || (status.trackingState & pose) == pose);
    }

    void ApplyLockedPose()
    {
        m_Body.position = m_LockedPosition;
        m_Body.rotation = m_LockedRotation;
        transform.SetPositionAndRotation(m_LockedPosition, m_LockedRotation);
        if (TryGetComponent<VRHouseInteractionLock>(out var house))
            house.SyncFrozenContents();
    }

    void ClearVelocity()
    {
        if (!m_Body.isKinematic)
        {
            m_Body.linearVelocity = Vector3.zero;
            m_Body.angularVelocity = Vector3.zero;
        }
    }

    public void EndScale()
    {
        if (!isScaling)
            return;

        isScaling = false;
        if (s_ActiveScale == this)
            s_ActiveScale = null;

        if (m_Body != null)
        {
            ApplyLockedPose();
            m_Body.isKinematic = m_WasKinematic;
            m_Body.useGravity = m_UsedGravity;
            ClearVelocity();
        }

        m_Left = null;
        m_Right = null;
        m_PlayerCapsule = null;
        VRHouseInteractionLock.FinishInteraction(m_Interactable);
    }

    public static bool IsControllerLocked(XRBaseInputInteractor controller)
    {
        return s_ActiveScale != null && controller != null &&
            (controller.handedness == InteractorHandedness.Left ||
             controller.handedness == InteractorHandedness.Right);
    }
}
