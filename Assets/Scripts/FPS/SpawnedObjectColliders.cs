// SpawnedObjectColliders.cs
// Gives every spawned block object a box collider, so the first-person player bumps into it
// instead of walking through it. AI-generated (GLB) objects come without colliders; the placeholder
// cubes already have one and are left alone.
// Put it next to BlockBoardSpawner (the FPS scene builder does that).

using UnityEngine;

public class SpawnedObjectColliders : MonoBehaviour
{
    [Tooltip("Empty = the BlockBoardSpawner on this GameObject")]
    public BlockBoardSpawner spawner;

    [Tooltip("Seconds between checks for new objects")]
    public float interval = 0.25f;

    float next;

    void Update()
    {
        if (Time.unscaledTime < next) return;
        next = Time.unscaledTime + interval;
        if (spawner == null) spawner = GetComponent<BlockBoardSpawner>();
        if (spawner == null) return;

        Transform space = spawner.BoardSpace;
        for (int i = 0; i < space.childCount; i++)
        {
            Transform t = space.GetChild(i);
            if (!t.name.StartsWith("Block_")) continue;               // spawner names its objects Block_R1C1_<id>
            if (t.GetComponentInChildren<Collider>() != null) continue;
            AddBoxCollider(t.gameObject);
        }
    }

    /// <summary>Adds one BoxCollider around all renderers of the object (in the object's own space).</summary>
    public static void AddBoxCollider(GameObject go)
    {
        Renderer[] rends = go.GetComponentsInChildren<Renderer>();
        if (rends.Length == 0) return;
        Matrix4x4 toLocal = go.transform.worldToLocalMatrix;
        Bounds local = new Bounds();
        bool has = false;
        foreach (Renderer r in rends)
        {
            Bounds b = r.bounds;   // world-space box of this renderer
            Vector3 mn = b.min, mx = b.max;
            for (int k = 0; k < 8; k++)
            {
                Vector3 p = new Vector3((k & 1) == 0 ? mn.x : mx.x, (k & 2) == 0 ? mn.y : mx.y, (k & 4) == 0 ? mn.z : mx.z);
                p = toLocal.MultiplyPoint3x4(p);
                if (!has) { local = new Bounds(p, Vector3.zero); has = true; }
                else local.Encapsulate(p);
            }
        }
        BoxCollider box = go.AddComponent<BoxCollider>();
        box.center = local.center;
        box.size = local.size;
    }
}
