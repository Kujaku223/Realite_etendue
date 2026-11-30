using System.Collections.Generic;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.XR.Interaction.Toolkit.Interactables;

/// <summary>
/// Puts back objects that fell through the floor. Any Rigidbody below the kill height returns to its original
/// state: original parent, position, rotation and size (relative to that parent, so an item of the house goes
/// back inside the house even if the house was moved or resized), original physics settings, at rest.
/// An object that fell together with its parent object comes back with it.
/// One is created automatically in every loaded scene; place one in a scene to choose its height.
/// </summary>
[DisallowMultipleComponent]
public sealed class DeathZone : MonoBehaviour
{
    [Tooltip("Objects whose position goes below this height are put back where they started.")]
    [SerializeField] float m_KillHeight = -10f;

    // Objects appearing later (spawned, revealed) are picked up by this periodic scan.
    const float k_ScanInterval = 1f;

    sealed class Spawn
    {
        public Rigidbody body;
        public Transform parent;
        public Vector3 localPosition;
        public Quaternion localRotation;
        public Vector3 localScale;
        public Vector3 worldPosition;     // used when it had no parent, or the parent was destroyed
        public Quaternion worldRotation;
        public bool isKinematic;
        public bool useGravity;
    }

    readonly List<Spawn> m_Spawns = new List<Spawn>();
    readonly HashSet<Rigidbody> m_Known = new HashSet<Rigidbody>();
    float m_NextScan;

    public float killHeight => m_KillHeight;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Install()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        SceneManager.sceneLoaded += OnSceneLoaded;
    }

    static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        foreach (var root in scene.GetRootGameObjects())
        {
            if (root.GetComponentInChildren<DeathZone>(true) != null)
                return;
        }
        var zone = new GameObject("Death Zone");
        SceneManager.MoveGameObjectToScene(zone, scene);
        zone.AddComponent<DeathZone>();
    }

    void FixedUpdate()
    {
        if (Time.time >= m_NextScan)
            Scan();

        for (int i = m_Spawns.Count - 1; i >= 0; --i)
        {
            var spawn = m_Spawns[i];
            // Destroyed or hidden: forget it. A hidden object shown again elsewhere (e.g. revealed by the
            // perspective puzzle) is registered again where it appears.
            if (spawn.body == null || !spawn.body.gameObject.activeInHierarchy)
            {
                m_Known.Remove(spawn.body);
                m_Spawns.RemoveAt(i);
                continue;
            }
            Transform t = spawn.body.transform;
            if (t.position.y >= m_KillHeight || ParentFellToo(t) || IsHeld(spawn.body))
                continue;
            Respawn(spawn);
        }
    }

    void Scan()
    {
        m_NextScan = Time.time + k_ScanInterval;
        foreach (var body in FindObjectsByType<Rigidbody>(FindObjectsSortMode.None))
        {
            if (m_Known.Contains(body) || body.gameObject.scene != gameObject.scene ||
                body.transform.position.y < m_KillHeight || body.GetComponentInParent<XROrigin>() != null)
                continue;
            Transform t = body.transform;
            m_Known.Add(body);
            m_Spawns.Add(new Spawn
            {
                body = body,
                parent = t.parent,
                localPosition = t.localPosition,
                localRotation = t.localRotation,
                localScale = t.localScale,
                worldPosition = t.position,
                worldRotation = t.rotation,
                isKinematic = body.isKinematic,
                useGravity = body.useGravity,
            });
        }
    }

    // An object that fell together with its parent object (an item inside the house) comes back with it.
    bool ParentFellToo(Transform t)
    {
        for (Transform p = t.parent; p != null; p = p.parent)
        {
            if (p.TryGetComponent<Rigidbody>(out var parentBody) && m_Known.Contains(parentBody) &&
                p.position.y < m_KillHeight)
                return true;
        }
        return false;
    }

    static bool IsHeld(Rigidbody body)
    {
        return (body.TryGetComponent<XRBaseInteractable>(out var interactable) && interactable.isSelected) ||
            (body.TryGetComponent<VRTwoHandScale>(out var scaler) && scaler.isScaling);
    }

    void Respawn(Spawn spawn)
    {
        Rigidbody body = spawn.body;
        Transform t = body.transform;
        if (spawn.parent != null)
        {
            // Back under its original parent: its original place and size inside it.
            if (t.parent != spawn.parent)
                t.SetParent(spawn.parent, false);
            t.SetLocalPositionAndRotation(spawn.localPosition, spawn.localRotation);
        }
        else
        {
            if (t.parent != null)
                t.SetParent(null, false);
            t.SetPositionAndRotation(spawn.worldPosition, spawn.worldRotation);
        }
        t.localScale = spawn.localScale;
        // A resizable object starts again at multiplier 1, with its original limits.
        if (body.TryGetComponent<VRTwoHandScale>(out var scaler))
            scaler.ResetStartingSize();

        // At rest, with its original physics. Clear velocities on both sides of the switch: a body that was
        // kinematic can keep a stale fall speed and use it again once it becomes dynamic.
        StopMoving(body);
        body.isKinematic = spawn.isKinematic;
        body.useGravity = spawn.useGravity;
        StopMoving(body);
        body.position = t.position;
        body.rotation = t.rotation;
        Debug.Log($"DeathZone: {body.name} fell below y = {m_KillHeight} and was put back in its original state.", body);
    }

    static void StopMoving(Rigidbody body)
    {
        if (body.isKinematic)
            return;
        body.linearVelocity = Vector3.zero;
        body.angularVelocity = Vector3.zero;
    }

    void OnDrawGizmosSelected()
    {
        Gizmos.color = new Color(1f, 0.2f, 0.2f, 0.35f);
        Gizmos.DrawCube(new Vector3(transform.position.x, m_KillHeight, transform.position.z), new Vector3(200f, 0.02f, 200f));
    }
}
