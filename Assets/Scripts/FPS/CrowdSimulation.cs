// CrowdSimulation.cs
// Visitors walking around the pop-up store in the desktop FPS scene: a NavMesh of the free floor and a light crowd
// (Count, default 7) of simple figures that walk between the objects, stop in front of one to look at it for a few
// seconds, and move on.
//
// NavMesh (built when Play starts, no AI Navigation package needed; UnityEngine.AI's runtime builder):
//  - Walkable: the room floor (PopBlocksRoom > RoomShell: floor and walls; not the ceiling), shrunk by Agent Radius
//    along the walls.
//  - Blocked: every object on the board (generated objects, placeholder cubes, lifted ones) gets a carving
//    NavMeshObstacle the size of its box, so the free floor between and around the objects is what stays walkable.
//    Objects that arrive, move or go change it by themselves (carving), without a rebuild.
//  - The player gets a NavMeshObstacle that does not carve: visitors step around the player.
//  - It is built for its own agent type (NavMesh.CreateSettings), so the radius fits the 0.8 m aisles.
//  - Debug mode (L) shows the walkable NavMesh as a green overlay on the floor.
//
// Visitors: one NavMeshAgent each (avoidance keeps them apart), a figure made of a few primitives (no assets) with a
// walk cycle driven by their speed. One Update here moves all of them. People are on the Ignore Raycast layer and have
// one capsule collider, so the player bumps into them but aiming and clicking ignore them.
//   P: visitors on / off (not while typing a prompt)
//
// BoardStatusHud adds this component by itself (autoAddCrowd). Every step is logged ([Crowd] ...).

using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Rendering;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

public class CrowdSimulation : MonoBehaviour
{
    [Tooltip("Empty = the first PopBlocksRoom in the scene (its floor and walls make the NavMesh)")]
    public PopBlocksRoom room;
    [Tooltip("Empty = the first BlockBoardSpawner in the scene (its objects are obstacles)")]
    public BlockBoardSpawner spawner;
    [Tooltip("Empty = the first FirstPersonController in the scene (visitors step around it)")]
    public FirstPersonController player;

    [Header("Visitors")]
    [Tooltip("Show the visitors when Play starts (P turns them on and off)")]
    public bool show = true;
    [Range(0, 20)] public int count = 7;
    [Tooltip("Walking speed range (m/s)")]
    public Vector2 speedRange = new Vector2(0.75f, 1.25f);
    [Tooltip("Seconds a visitor looks at an object")]
    public Vector2 browseSeconds = new Vector2(3f, 9f);
    [Tooltip("How often a visitor goes to an object (else to a free spot on the floor)")]
    [Range(0f, 1f)] public float browseChance = 0.75f;
    [Tooltip("Gap between a visitor and the object it looks at (m)")]
    public float browseDistance = 0.35f;
    [Tooltip("Height range of the figures (m)")]
    public Vector2 heightRange = new Vector2(1.6f, 1.85f);
    public bool castShadows = true;

    [Header("NavMesh")]
    [Tooltip("Visitor radius: the NavMesh keeps this far from walls and objects (m)")]
    public float agentRadius = 0.25f;
    [Tooltip("Board objects block the floor (carving NavMeshObstacle on each)")]
    public bool objectsAreObstacles = true;
    [Tooltip("Visitors step around the player (NavMeshObstacle on the player, not carving)")]
    public bool avoidPlayer = true;
    [Tooltip("Show the walkable NavMesh in green while debug mode (L) is on")]
    public bool showNavMeshInDebug = true;

    /// <summary>True once the NavMesh is built.</summary>
    public bool NavMeshReady { get { return navInstance.valid; } }
    /// <summary>Visitors that exist now (shown or hidden).</summary>
    public int VisitorCount { get { return visitors.Count; } }

    class Visitor
    {
        public NavMeshAgent agent;
        public Transform root, body, hipL, hipR, armL, armR;
        public float scale, stride, phase, swing;
        public Transform look;       // object being looked at (null: a free spot)
        public Vector3 target;
        public float wait, stuck;
        public bool walking;
    }

    readonly List<Visitor> visitors = new List<Visitor>();
    readonly Dictionary<Color, Material> materials = new Dictionary<Color, Material>();
    NavMeshDataInstance navInstance;
    NavMeshBuildSettings settings;
    bool ownSettings;
    NavMeshQueryFilter filter;
    Bounds builtBounds;
    Transform crowdRoot;
    float floorY, nextObstacleScan, nextRoomCheck, nextOverlay;
    GameObject overlay;
    Mesh overlayMesh;
    Material overlayMaterial;

    static readonly Color[] Shirts = { Hex(0xC0392B), Hex(0x2E86DE), Hex(0x27AE60), Hex(0xF39C12), Hex(0x8E44AD),
                                       Hex(0xECF0F1), Hex(0x2C3E50), Hex(0xD35400), Hex(0x16A085), Hex(0xE84393) };
    static readonly Color[] Pants = { Hex(0x2C3E50), Hex(0x1E272E), Hex(0x576574), Hex(0xC8B68F), Hex(0x34495E) };
    static readonly Color[] Skins = { Hex(0xF1C27D), Hex(0xE0AC69), Hex(0xC68642), Hex(0x8D5524), Hex(0xFFDBAC) };
    static readonly Color[] Hairs = { Hex(0x2B1D14), Hex(0x3B2219), Hex(0x1B1B1B), Hex(0xA0784A), Hex(0xD9B48F) };

    static Color Hex(int rgb)
    {
        return new Color(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, 1f);
    }

    // ------------------------------------------------------------ set up

    IEnumerator Start()
    {
        if (room == null) room = FindFirstObjectByType<PopBlocksRoom>();
        if (spawner == null) spawner = FindFirstObjectByType<BlockBoardSpawner>();
        if (player == null) player = FindFirstObjectByType<FirstPersonController>();
        for (int i = 0; i < 30 && room != null && room.transform.Find("RoomShell") == null; i++) yield return null;
        yield return null;   // the room builds itself in its Start
        if (!BuildNavMesh()) yield break;
        if (avoidPlayer) AddPlayerObstacle();
        ScanObstacles();
        if (show) SetShown(true);
    }

    void OnDestroy()
    {
        if (navInstance.valid) navInstance.Remove();
        if (ownSettings) NavMesh.RemoveSettings(settings.agentTypeID);
        if (crowdRoot != null) Destroy(crowdRoot.gameObject);
        if (overlay != null) Destroy(overlay);
        if (overlayMesh != null) Destroy(overlayMesh);
        if (overlayMaterial != null) Destroy(overlayMaterial);
        foreach (var m in materials.Values) if (m != null) Destroy(m);
        materials.Clear();
    }

    /// <summary>Builds the NavMesh of the room floor (again). False when there is nothing to build it from.</summary>
    public bool BuildNavMesh()
    {
        var sources = new List<NavMeshBuildSource>();
        var markups = new List<NavMeshBuildMarkup>();
        Bounds bounds;
        Transform shell = room != null ? room.transform.Find("RoomShell") : null;
        if (shell != null)
        {
            NavMeshBuilder.CollectSources(shell, ~0, NavMeshCollectGeometry.PhysicsColliders, 0, markups, sources);
            sources.RemoveAll(s => s.component != null && s.component.name == "Ceiling");   // its top is no floor
            bounds = room.RoomBoundsWorld();
        }
        else
        {
            // no PopBlocksRoom: everything with a collider around the board, without the board objects and the player
            if (spawner == null)
            {
                Debug.LogWarning("[Crowd] no PopBlocksRoom and no BlockBoardSpawner: no NavMesh, no visitors");
                return false;
            }
            Vector3 o = spawner.BoardSpace.position;
            float size = Mathf.Max(spawner.Rows, spawner.Cols) * spawner.cellSize;
            bounds = new Bounds(o, new Vector3(size, 4f, size) * 2f + Vector3.one * 6f);
            markups.Add(new NavMeshBuildMarkup { root = spawner.BoardSpace, ignoreFromBuild = true });
            if (player != null) markups.Add(new NavMeshBuildMarkup { root = player.transform, ignoreFromBuild = true });
            NavMeshBuilder.CollectSources(bounds, ~0, NavMeshCollectGeometry.PhysicsColliders, 0, markups, sources);
        }
        if (sources.Count == 0)
        {
            Debug.LogWarning("[Crowd] nothing to build a NavMesh from (no floor collider)");
            return false;
        }
        bounds.Expand(new Vector3(1f, 2f, 1f));
        floorY = shell != null ? room.RoomBoundsWorld().min.y : spawner.BoardSpace.position.y;

        if (!ownSettings)
        {
            try
            {
                settings = NavMesh.CreateSettings();   // our own agent type: radius for the narrow aisles
                ownSettings = true;
            }
            catch (System.Exception)
            {
                settings = NavMesh.GetSettingsByID(0);
            }
        }
        settings.agentRadius = Mathf.Clamp(agentRadius, 0.1f, 0.6f);
        settings.agentHeight = heightRange.y;
        settings.agentClimb = 0.2f;
        settings.agentSlope = 30f;
        settings.minRegionArea = 0.5f;
        filter = new NavMeshQueryFilter { agentTypeID = settings.agentTypeID, areaMask = NavMesh.AllAreas };

        NavMeshData data = NavMeshBuilder.BuildNavMeshData(settings, sources, bounds, Vector3.zero, Quaternion.identity);
        if (data == null)
        {
            Debug.LogWarning("[Crowd] NavMesh build failed");
            return false;
        }
        if (navInstance.valid) navInstance.Remove();
        navInstance = NavMesh.AddNavMeshData(data);
        builtBounds = shell != null ? room.RoomBoundsWorld() : bounds;
        NavMeshTriangulation tri = NavMesh.CalculateTriangulation();
        Debug.Log("[Crowd] NavMesh of the free floor: " + WalkableArea(tri).ToString("0.0") + " m2 from " + sources.Count +
                  " collider(s), " + (shell != null ? "room floor and walls" : "colliders around the board") +
                  ", agent radius " + settings.agentRadius.ToString("0.##") + " m; board objects carve it");
        foreach (var v in visitors) KeepOnNavMesh(v);
        return true;
    }

    static float WalkableArea(NavMeshTriangulation tri)
    {
        float area = 0f;
        for (int i = 0; i + 2 < tri.indices.Length; i += 3)
        {
            Vector3 a = tri.vertices[tri.indices[i]], b = tri.vertices[tri.indices[i + 1]], c = tri.vertices[tri.indices[i + 2]];
            area += Vector3.Cross(b - a, c - a).magnitude * 0.5f;
        }
        return area;
    }

    void AddPlayerObstacle()
    {
        if (player == null || player.GetComponent<NavMeshObstacle>() != null) return;
        var cc = player.GetComponent<CharacterController>();
        var ob = player.gameObject.AddComponent<NavMeshObstacle>();
        ob.shape = NavMeshObstacleShape.Capsule;
        ob.carving = false;   // a moving obstacle: visitors step around it
        ob.radius = cc != null ? cc.radius + 0.05f : 0.35f;
        ob.height = cc != null ? cc.height : 1.8f;
        ob.center = cc != null ? cc.center : new Vector3(0f, 0.9f, 0f);
    }

    // every object on the board blocks the floor (the spawner names them Block_R1C1_<id>, Block_lifted_<id>)
    void ScanObstacles()
    {
        if (!objectsAreObstacles || spawner == null || !navInstance.valid) return;
        Transform space = spawner.BoardSpace;
        for (int i = 0; i < space.childCount; i++)
        {
            Transform t = space.GetChild(i);
            if (!t.name.StartsWith("Block_") || t.GetComponent<NavMeshObstacle>() != null) continue;
            Bounds local;
            if (!LocalBounds(t, out local)) continue;   // no renderers yet
            var ob = t.gameObject.AddComponent<NavMeshObstacle>();
            ob.shape = NavMeshObstacleShape.Box;
            ob.center = local.center;
            ob.size = Vector3.Max(local.size, Vector3.one * 0.05f);
            ob.carving = true;
            ob.carveOnlyStationary = true;   // a moving (lifted) object carves again where it settles
            ob.carvingMoveThreshold = 0.05f;
            ob.carvingTimeToStationary = 0.2f;
        }
    }

    // box around all renderers of an object, in its own space (so it turns with the object)
    static bool LocalBounds(Transform t, out Bounds local)
    {
        local = new Bounds();
        bool has = false;
        Matrix4x4 toLocal = t.worldToLocalMatrix;
        foreach (Renderer r in t.GetComponentsInChildren<Renderer>())
        {
            Bounds b = r.bounds;
            Vector3 mn = b.min, mx = b.max;
            for (int k = 0; k < 8; k++)
            {
                Vector3 p = toLocal.MultiplyPoint3x4(new Vector3((k & 1) == 0 ? mn.x : mx.x, (k & 2) == 0 ? mn.y : mx.y,
                                                                 (k & 4) == 0 ? mn.z : mx.z));
                if (!has) { local = new Bounds(p, Vector3.zero); has = true; }
                else local.Encapsulate(p);
            }
        }
        return has;
    }

    // ------------------------------------------------------------ on / off

    /// <summary>Shows or hides the visitors (made the first time they are shown).</summary>
    public void SetShown(bool on)
    {
        show = on;
        if (on && !navInstance.valid) return;
        if (crowdRoot == null && on) crowdRoot = new GameObject("Crowd").transform;
        if (crowdRoot != null) crowdRoot.gameObject.SetActive(on);
        if (on)
        {
            SyncCount();
            foreach (var v in visitors) KeepOnNavMesh(v);
        }
        Debug.Log("[Crowd] visitors " + (on ? "on (" + visitors.Count + ")" : "off") + "   (P)");
    }

    void SyncCount()
    {
        while (visitors.Count > Mathf.Max(0, count))
        {
            var v = visitors[visitors.Count - 1];
            visitors.RemoveAt(visitors.Count - 1);
            if (v.root != null) Destroy(v.root.gameObject);
        }
        for (int tries = 0; visitors.Count < count && tries < count * 3; tries++)
        {
            Vector3 p;
            if (!RandomFloorPoint(null, 1.5f, out p)) break;
            visitors.Add(MakeVisitor(p, visitors.Count));
        }
    }

    // ------------------------------------------------------------ every frame

    void Update()
    {
#if ENABLE_INPUT_SYSTEM
        Keyboard k = Keyboard.current;
        if (k != null && !PromptBar.IsTyping && k.pKey.wasPressedThisFrame) SetShown(!show);
#else
        if (!PromptBar.IsTyping && Input.GetKeyDown(KeyCode.P)) SetShown(!show);
#endif
        if (!navInstance.valid) return;
        if (Time.unscaledTime >= nextObstacleScan)
        {
            nextObstacleScan = Time.unscaledTime + 0.25f;
            ScanObstacles();
        }
        if (room != null && Time.unscaledTime >= nextRoomCheck)   // Rebuild Room during Play: build the NavMesh again
        {
            nextRoomCheck = Time.unscaledTime + 2f;
            Bounds b = room.RoomBoundsWorld();
            if ((b.center - builtBounds.center).sqrMagnitude > 1e-4f || (b.size - builtBounds.size).sqrMagnitude > 1e-4f)
                BuildNavMesh();
        }
        UpdateOverlay();
        if (!show) return;
        if (visitors.Count != count) SyncCount();
        float dt = Time.deltaTime;
        foreach (var v in visitors) Step(v, dt);
    }

    void Step(Visitor v, float dt)
    {
        NavMeshAgent a = v.agent;
        if (a == null || !a.isActiveAndEnabled) return;
        if (!a.isOnNavMesh)
        {
            KeepOnNavMesh(v);
            return;
        }
        if (v.walking)
        {
            if (!a.pathPending && a.remainingDistance <= a.stoppingDistance + 0.05f)
            {
                v.walking = false;
                v.stuck = 0f;
                v.wait = v.look != null ? Random.Range(browseSeconds.x, browseSeconds.y) : Random.Range(0.5f, 2.5f);
                a.updateRotation = v.look == null;
            }
            else if (a.velocity.sqrMagnitude < 0.01f && !a.pathPending)
            {
                v.stuck += dt;
                if (v.stuck > 3f) NewTarget(v);   // blocked (an object appeared, the player stands in the way ...)
            }
            else v.stuck = 0f;
        }
        else
        {
            if (v.look != null)   // face the object
            {
                Vector3 d = v.look.position - v.root.position;
                d.y = 0f;
                if (d.sqrMagnitude > 1e-4f)
                    v.root.rotation = Quaternion.RotateTowards(v.root.rotation, Quaternion.LookRotation(d), 220f * dt);
            }
            v.wait -= dt;
            if (v.wait <= 0f) NewTarget(v);
        }
        Animate(v, dt);
    }

    void NewTarget(Visitor v)
    {
        v.agent.updateRotation = true;
        v.stuck = 0f;
        Transform look;
        Vector3 p;
        if (!PickTarget(v, out p, out look))
        {
            v.wait = 1f;
            v.walking = false;
            return;
        }
        v.look = look;
        v.target = p;
        v.walking = v.agent.SetDestination(p);
        if (!v.walking) v.wait = 1f;
    }

    // a place in front of an object (browseChance), else a free spot on the floor
    bool PickTarget(Visitor v, out Vector3 point, out Transform look)
    {
        look = null;
        if (spawner != null && Random.value < browseChance)
        {
            var objects = new List<Transform>();
            Transform space = spawner.BoardSpace;
            for (int i = 0; i < space.childCount; i++)
            {
                Transform t = space.GetChild(i);
                if (t.name.StartsWith("Block_") && !t.name.StartsWith("Block_lifted_") && t.gameObject.activeInHierarchy &&
                    t != v.look) objects.Add(t);
            }
            for (int n = 0; n < 4 && objects.Count > 0; n++)
            {
                Transform o = objects[Random.Range(0, objects.Count)];
                Bounds b;
                if (!WorldBounds(o, out b)) continue;
                float reach = Mathf.Max(b.extents.x, b.extents.z) + settings.agentRadius + browseDistance;
                for (int k = 0; k < 6; k++)
                {
                    float ang = Random.Range(0f, Mathf.PI * 2f);
                    Vector3 p = new Vector3(b.center.x + Mathf.Cos(ang) * reach, floorY, b.center.z + Mathf.Sin(ang) * reach);
                    NavMeshHit hit;
                    if (!NavMesh.SamplePosition(p, out hit, 0.5f, filter)) continue;
                    if (Taken(hit.position, v) || !Reachable(v, hit.position)) continue;
                    point = hit.position;
                    look = o;
                    return true;
                }
            }
        }
        return RandomFloorPoint(v, 0f, out point);
    }

    bool RandomFloorPoint(Visitor v, float awayFromPlayer, out Vector3 point)
    {
        point = Vector3.zero;
        Bounds b = builtBounds;
        for (int k = 0; k < 20; k++)
        {
            Vector3 p = new Vector3(Random.Range(b.min.x, b.max.x), floorY, Random.Range(b.min.z, b.max.z));
            NavMeshHit hit;
            if (!NavMesh.SamplePosition(p, out hit, 0.5f, filter)) continue;
            if (Taken(hit.position, v)) continue;
            if (awayFromPlayer > 0f && player != null && Flat(hit.position - player.transform.position) < awayFromPlayer) continue;
            if (v != null && !Reachable(v, hit.position)) continue;
            point = hit.position;
            return true;
        }
        return false;
    }

    static float Flat(Vector3 d) { d.y = 0f; return d.magnitude; }

    // another visitor stands there or is heading there
    bool Taken(Vector3 p, Visitor self)
    {
        foreach (var o in visitors)
        {
            if (o == self || o.root == null) continue;
            if (Flat(o.root.position - p) < 0.7f) return true;
            if (o.walking && Flat(o.target - p) < 0.7f) return true;
        }
        return false;
    }

    bool Reachable(Visitor v, Vector3 p)
    {
        var path = new NavMeshPath();
        return NavMesh.CalculatePath(v.root.position, p, filter, path) && path.status == NavMeshPathStatus.PathComplete;
    }

    static bool WorldBounds(Transform t, out Bounds b)
    {
        b = new Bounds();
        bool has = false;
        foreach (Renderer r in t.GetComponentsInChildren<Renderer>())
        {
            if (!has) { b = r.bounds; has = true; }
            else b.Encapsulate(r.bounds);
        }
        return has;
    }

    void KeepOnNavMesh(Visitor v)
    {
        if (v.agent == null || !v.agent.isActiveAndEnabled || v.agent.isOnNavMesh) return;
        NavMeshHit hit;
        if (NavMesh.SamplePosition(v.root.position, out hit, 3f, filter)) v.agent.Warp(hit.position);
        else
        {
            Vector3 p;
            if (RandomFloorPoint(v, 1f, out p)) v.agent.Warp(p);
        }
        v.walking = false;
        v.wait = 0.2f;
    }

    // walk cycle: legs and arms swing with the distance walked, the body bobs a little
    static void Animate(Visitor v, float dt)
    {
        float speed = v.agent.velocity.magnitude;
        v.phase += speed / Mathf.Max(0.2f, v.stride) * Mathf.PI * dt;
        float target = Mathf.Clamp01(speed / 1.2f) * 30f;
        v.swing = Mathf.MoveTowards(v.swing, target, 120f * dt);
        float s = Mathf.Sin(v.phase) * v.swing;
        v.hipL.localRotation = Quaternion.Euler(s, 0f, 0f);
        v.hipR.localRotation = Quaternion.Euler(-s, 0f, 0f);
        v.armL.localRotation = Quaternion.Euler(-s * 0.8f, 0f, 4f);
        v.armR.localRotation = Quaternion.Euler(s * 0.8f, 0f, -4f);
        v.body.localPosition = new Vector3(0f, Mathf.Abs(Mathf.Sin(v.phase)) * 0.025f * (v.swing / 30f), 0f);
    }

    // ------------------------------------------------------------ figures

    Visitor MakeVisitor(Vector3 at, int index)
    {
        var v = new Visitor();
        var go = new GameObject("Visitor_" + (index + 1));
        go.SetActive(false);   // the agent is created on enable, with our agent type already set
        go.layer = 2;          // Ignore Raycast
        go.transform.SetParent(crowdRoot, false);
        go.transform.SetPositionAndRotation(at, Quaternion.Euler(0f, Random.Range(0f, 360f), 0f));
        v.root = go.transform;
        v.scale = Random.Range(heightRange.x, heightRange.y) / 1.76f;
        v.stride = 0.7f * v.scale;

        Color shirt = Shirts[Random.Range(0, Shirts.Length)], pants = Pants[Random.Range(0, Pants.Length)];
        Color skin = Skins[Random.Range(0, Skins.Length)], hair = Hairs[Random.Range(0, Hairs.Length)];

        v.body = new GameObject("Body").transform;
        v.body.SetParent(v.root, false);
        var figure = new GameObject("Figure").transform;   // scaled by the person's height
        figure.SetParent(v.body, false);
        figure.localScale = Vector3.one * v.scale;
        figure.gameObject.layer = 2;
        v.body.gameObject.layer = 2;

        Part(PrimitiveType.Capsule, figure, "Torso", new Vector3(0f, 1.18f, 0f), new Vector3(0.36f, 0.36f, 0.22f), shirt);
        Part(PrimitiveType.Sphere, figure, "Head", new Vector3(0f, 1.64f, 0f), new Vector3(0.2f, 0.24f, 0.22f), skin);
        Part(PrimitiveType.Sphere, figure, "Hair", new Vector3(0f, 1.69f, -0.015f), new Vector3(0.215f, 0.19f, 0.235f), hair);
        v.hipL = Pivot(figure, "Hip_L", new Vector3(-0.09f, 0.86f, 0f));
        v.hipR = Pivot(figure, "Hip_R", new Vector3(0.09f, 0.86f, 0f));
        Part(PrimitiveType.Capsule, v.hipL, "Leg_L", new Vector3(0f, -0.43f, 0f), new Vector3(0.13f, 0.43f, 0.13f), pants);
        Part(PrimitiveType.Capsule, v.hipR, "Leg_R", new Vector3(0f, -0.43f, 0f), new Vector3(0.13f, 0.43f, 0.13f), pants);
        v.armL = Pivot(figure, "Shoulder_L", new Vector3(-0.23f, 1.44f, 0f));
        v.armR = Pivot(figure, "Shoulder_R", new Vector3(0.23f, 1.44f, 0f));
        Part(PrimitiveType.Capsule, v.armL, "Arm_L", new Vector3(0f, -0.3f, 0f), new Vector3(0.095f, 0.32f, 0.095f), shirt);
        Part(PrimitiveType.Capsule, v.armR, "Arm_R", new Vector3(0f, -0.3f, 0f), new Vector3(0.095f, 0.32f, 0.095f), shirt);

        var col = go.AddComponent<CapsuleCollider>();   // the player bumps into people
        col.center = new Vector3(0f, 0.88f * v.scale, 0f);
        col.height = 1.76f * v.scale;
        col.radius = 0.2f;

        var a = go.AddComponent<NavMeshAgent>();
        a.agentTypeID = settings.agentTypeID;
        a.radius = settings.agentRadius;
        a.height = 1.76f * v.scale;
        a.baseOffset = 0f;
        a.speed = Random.Range(speedRange.x, speedRange.y);
        a.acceleration = 3f;
        a.angularSpeed = 300f;
        a.stoppingDistance = 0.15f;
        a.autoBraking = true;
        a.obstacleAvoidanceType = ObstacleAvoidanceType.MedQualityObstacleAvoidance;
        a.avoidancePriority = Random.Range(30, 70);
        v.agent = a;
        go.SetActive(true);
        v.wait = Random.Range(0f, 1.5f);   // start one after the other
        return v;
    }

    static Transform Pivot(Transform parent, string name, Vector3 at)
    {
        var t = new GameObject(name).transform;
        t.SetParent(parent, false);
        t.localPosition = at;
        t.gameObject.layer = 2;
        return t;
    }

    void Part(PrimitiveType type, Transform parent, string name, Vector3 at, Vector3 scale, Color color)
    {
        var go = GameObject.CreatePrimitive(type);
        go.name = name;
        go.layer = 2;
        var c = go.GetComponent<Collider>();
        if (c != null) Destroy(c);   // one capsule on the visitor instead
        go.transform.SetParent(parent, false);
        go.transform.localPosition = at;
        go.transform.localScale = scale;
        var r = go.GetComponent<Renderer>();
        r.sharedMaterial = MaterialFor(color);
        r.shadowCastingMode = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
    }

    Material MaterialFor(Color c)
    {
        Material m;
        if (materials.TryGetValue(c, out m) && m != null) return m;
        m = new Material(PopBlocksRoom.LitShader()) { name = "Visitor_" + ColorUtility.ToHtmlStringRGB(c) };
        m.color = c;
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", 0.15f);
        materials[c] = m;
        return m;
    }

    // ------------------------------------------------------------ debug overlay

    // the walkable NavMesh in green, slightly above the floor, while debug mode (L) is on
    void UpdateOverlay()
    {
        bool want = showNavMeshInDebug && DebugMode.On;
        if (!want)
        {
            if (overlay != null && overlay.activeSelf) overlay.SetActive(false);
            return;
        }
        if (overlay == null)
        {
            overlay = new GameObject("NavMesh (debug)");
            overlayMesh = new Mesh { name = "NavMesh (debug)", indexFormat = IndexFormat.UInt32 };
            overlay.AddComponent<MeshFilter>().sharedMesh = overlayMesh;
            var mr = overlay.AddComponent<MeshRenderer>();
            Shader sh = Shader.Find("Sprites/Default");
            overlayMaterial = new Material(sh != null ? sh : PopBlocksRoom.LitShader()) { name = "NavMesh (debug)" };
            overlayMaterial.color = new Color(0.2f, 0.95f, 0.4f, 0.35f);
            mr.sharedMaterial = overlayMaterial;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
        }
        if (!overlay.activeSelf) overlay.SetActive(true);
        if (Time.unscaledTime < nextOverlay) return;
        nextOverlay = Time.unscaledTime + 0.5f;   // carving changes it while objects come and go
        NavMeshTriangulation tri = NavMesh.CalculateTriangulation();
        var verts = tri.vertices;
        for (int i = 0; i < verts.Length; i++) verts[i].y += 0.03f;
        overlayMesh.Clear();
        overlayMesh.vertices = verts;
        overlayMesh.triangles = tri.indices;
        overlayMesh.RecalculateBounds();
    }
}
