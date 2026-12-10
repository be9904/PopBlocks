// CrowdSimulation.cs
// Visitors walking around the pop-up store in the desktop FPS scene: a NavMesh of the free floor and a light crowd
// (Count, default 7) of simple figures that walk between the objects, stop in front of one to look at it for a few
// seconds, and move on.
//
// NavMesh (built when Play starts, no AI Navigation package needed; UnityEngine.AI's runtime builder):
//  - Walkable: the board grid only (C1..C4 x R1..R6 on the room floor; Limit To Grid), shrunk by Agent Radius along
//    its edges, so visitors stay on the grid and never walk in the aisles around it. It follows the board origin
//    (moved or turned board). Limit To Grid off: the whole room floor (PopBlocksRoom > RoomShell, not the ceiling).
//  - Blocked: every object on the board (generated objects, placeholder cubes, lifted ones) gets a carving
//    NavMeshObstacle the size of its box, so the free floor between and around the objects is what stays walkable.
//    Objects that arrive, move or go change it by themselves (carving), without a rebuild.
//  - The player gets a NavMeshObstacle that does not carve: visitors step around the player.
//  - It is built for its own agent type (NavMesh.CreateSettings), so the radius fits the 0.8 m aisles.
//  - Debug mode (L) shows the walkable NavMesh as a green overlay on the floor.
//
// Visitors appear on the free floor just outside the Entrance Cell (R1C1: in the entrance aisle in front of it), one at
// a time (Entry Interval apart), walk straight in onto the grid, walk around freely (Stops Before Leaving: objects to
// look at or free spots), then walk to the Exit Cell (R6C4), step out onto the free floor beside it (the aisle right of
// C4) and disappear there. A visitor who left comes in again after Away Seconds with new colours and height, so about
// Count people are in the store. Outside the grid there is no NavMesh: the steps in and out are a straight walk
// (Door Step long, limited by the floor there) with the agent off. The door is on the side of the cell with the most
// free floor beyond the grid edge (from the room's size); with an object on the cell, the nearest free part of that
// edge. A cell with no free floor beyond it: visitors appear and disappear on the cell itself.
//   - / +: fewer / more visitors (also the numpad keys; 0 .. Max Count). More: the new ones come in one by one at the
//      entrance. Fewer: the extra ones walk out at the exit (those away are just not coming back).
//   P: visitors on / off (not while typing a prompt). Off: everyone is gone at once. On: they come in one by one at
//      the entrance again (also when Play starts), not all at the same moment.
//
// Visitors: one NavMeshAgent each (avoidance keeps them apart), a figure made of a few primitives (no assets) with a
// walk cycle driven by their speed. One Update here moves all of them. People are on the Ignore Raycast layer and have
// one capsule collider, so the player bumps into them but aiming and clicking ignore them.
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

    [Header("Flow")]
    [Tooltip("Board cell where visitors come in")]
    public string entranceCell = "R1C1";
    [Tooltip("Board cell where visitors leave")]
    public string exitCell = "R6C4";
    [Tooltip("Seconds between two visitors coming in")]
    public Vector2 entryInterval = new Vector2(1.5f, 3f);
    [Tooltip("Stops (an object to look at, or a free spot) a visitor makes before leaving")]
    public Vector2Int stopsBeforeLeaving = new Vector2Int(3, 6);
    [Tooltip("Seconds a visitor who left stays away before coming in again")]
    public Vector2 awaySeconds = new Vector2(3f, 10f);
    [Tooltip("How far outside the grid edge visitors appear and disappear (m), at most; less where the aisle is narrow")]
    public float doorStep = 0.8f;

    [Header("Visitors")]
    [Tooltip("Show the visitors when Play starts (P turns them on and off)")]
    public bool show = true;
    [Tooltip("How many visitors (- / + during Play)")]
    [Range(0, 30)] public int count = 7;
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
    [Tooltip("How colourful the clothes are: 1 = the palette as it is (muted everyday colours), 0 = grey, 2 = twice as " +
             "colourful. Applies from each visitor's next visit")]
    [Range(0f, 2f)] public float colorSaturation = 1f;

    [Header("NavMesh")]
    [Tooltip("Walkable only on the board grid (C1..C4 x R1..R6), not in the aisles around it")]
    public bool limitToGrid = true;
    [Tooltip("Extra floor around the grid that is walkable too (m; negative = smaller than the grid)")]
    public float gridMargin = 0f;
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
    /// <summary>Visitors that exist now (inside or away).</summary>
    public int VisitorCount { get { return visitors.Count; } }
    /// <summary>Visitors in the store now.</summary>
    public int InsideCount
    {
        get
        {
            int n = 0;
            foreach (var v in visitors) if (v.inside) n++;
            return n;
        }
    }

    class Visitor
    {
        public NavMeshAgent agent;
        public Transform root, body, figure, hipL, hipR, armL, armR;
        public CapsuleCollider capsule;
        public readonly List<Renderer> shirt = new List<Renderer>(), pants = new List<Renderer>(),
                                       skin = new List<Renderer>(), hair = new List<Renderer>();
        public float scale, stride, phase, swing;
        public Transform look;       // object being looked at (null: a free spot)
        public Vector3 target;
        public float wait, stuck, awayUntil;
        public bool walking, inside, leaving;
        public int stopsLeft, exitTries;
        public int stage;            // Away, WalkIn, Roam, WalkOut
        public bool retiring;        // Count went down: walks out and is gone
        public Vector3 walkTo, outside;   // straight walk in / out (off the NavMesh); outside = where it leaves
        public bool outsideExit;
    }

    const int Away = 0, WalkIn = 1, Roam = 2, WalkOut = 3;
    readonly List<Visitor> visitors = new List<Visitor>();
    readonly Dictionary<Color, Material> materials = new Dictionary<Color, Material>();
    NavMeshDataInstance navInstance;
    NavMeshBuildSettings settings;
    bool ownSettings;
    NavMeshQueryFilter filter;
    Bounds builtBounds;        // world box around the walkable area
    string builtKey;           // what the NavMesh was built from (board place, size, room), to notice changes
    Transform crowdRoot;
    float floorY, nextObstacleScan, nextRoomCheck, nextOverlay;
    GameObject overlay;
    Mesh overlayMesh;
    Material overlayMaterial;
    float nextEntry;
    string toast;              // short on-screen note after P
    float toastUntil;
    GUIStyle toastStyle;

    // everyday clothing: greys, navy, beige, olive, muted earth tones (Color Saturation mutes them further)
    static readonly Color[] Shirts = { Hex(0x8A9BA8), Hex(0x6B7A8F), Hex(0xA89F91), Hex(0x7D8471), Hex(0xB5A48B),
                                       Hex(0x5E6B5A), Hex(0x9C7B6B), Hex(0xD8D2C4), Hex(0x3E4A59), Hex(0x8C6E63),
                                       Hex(0x4F5D52), Hex(0xC9C2B6) };
    static readonly Color[] Pants = { Hex(0x2F3640), Hex(0x3B4252), Hex(0x5A5A5A), Hex(0x8B7D6B), Hex(0x2B2B2B), Hex(0x4A5568) };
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
        // the box the NavMesh is built in: the whole room, or the board grid in the board's own frame
        Vector3 at = Vector3.zero;
        Quaternion turn = Quaternion.identity;
        Bounds box = bounds;
        builtBounds = shell != null ? room.RoomBoundsWorld() : bounds;
        bool grid = limitToGrid && spawner != null;
        if (grid)
        {
            Transform g = spawner.BoardSpace;
            Vector3 sc = g.lossyScale;
            float w = spawner.Cols * spawner.cellSize * Mathf.Abs(sc.x), d = spawner.Rows * spawner.cellSize * Mathf.Abs(sc.z);
            at = g.position;
            turn = g.rotation;
            box = new Bounds(new Vector3(w * 0.5f, 1f, d * 0.5f),
                             new Vector3(Mathf.Max(0.5f, w + 2f * gridMargin), 3f, Mathf.Max(0.5f, d + 2f * gridMargin)));
            floorY = g.position.y;
            builtBounds = new Bounds(at, Vector3.zero);
            foreach (float x in new[] { box.min.x, box.max.x })
                foreach (float z in new[] { box.min.z, box.max.z })
                    builtBounds.Encapsulate(at + turn * new Vector3(x, 0f, z));
        }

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

        NavMeshData data = NavMeshBuilder.BuildNavMeshData(settings, sources, box, at, turn);
        if (data == null)
        {
            Debug.LogWarning("[Crowd] NavMesh build failed");
            return false;
        }
        if (navInstance.valid) navInstance.Remove();
        navInstance = NavMesh.AddNavMeshData(data);
        builtKey = NavKey();
        NavMeshTriangulation tri = NavMesh.CalculateTriangulation();
        Debug.Log("[Crowd] NavMesh of the free floor: " + WalkableArea(tri).ToString("0.0") + " m2, " +
                  (grid ? "board grid only (" + spawner.Cols + " x " + spawner.Rows + " cells" +
                          (gridMargin != 0f ? ", margin " + gridMargin.ToString("0.##") + " m" : "") + ")"
                        : shell != null ? "whole room floor" : "colliders around the board") +
                  ", " + sources.Count + " collider(s), agent radius " + settings.agentRadius.ToString("0.##") +
                  " m; board objects carve it");
        foreach (var v in visitors) KeepOnNavMesh(v);
        return true;
    }

    // the inputs of the NavMesh: when one changes (board moved, room rebuilt, Limit To Grid), it is built again
    string NavKey()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(limitToGrid ? "grid " : "room ").Append(gridMargin.ToString("0.###")).Append(' ');
        if (spawner != null)
        {
            Transform g = spawner.BoardSpace;
            sb.Append(K(g.position)).Append(K(g.rotation * Vector3.forward)).Append(K(g.lossyScale))
              .Append(spawner.Rows).Append('x').Append(spawner.Cols).Append('x').Append(spawner.cellSize.ToString("0.###"));
        }
        if (room != null)
        {
            Bounds b = room.RoomBoundsWorld();
            sb.Append(K(b.center)).Append(K(b.size));
        }
        return sb.ToString();
    }

    static string K(Vector3 v)
    {
        return v.x.ToString("0.###") + "," + v.y.ToString("0.###") + "," + v.z.ToString("0.###") + ";";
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

    /// <summary>P: visitors on / off.</summary>
    [ContextMenu("Toggle visitors")]
    public void Toggle()
    {
        SetShown(!show, true);
    }

    /// <summary>Off: everyone is gone at once. On: they come in one by one at the entrance.</summary>
    public void SetShown(bool on, bool announce = false)
    {
        show = on;
        foreach (var v in visitors) Leave(v, false);   // nobody is inside; on: they come in again one by one
        nextEntry = Time.time;
        if (announce)
        {
            toast = on ? "Visitors on: they come in one by one at " + entranceCell + " and leave at " + exitCell + "   (P)"
                       : "Visitors off   (P)";
            toastUntil = Time.unscaledTime + 3f;
        }
        if (on && !navInstance.valid) return;   // Start turns them on when the NavMesh is built
        if (crowdRoot == null) crowdRoot = new GameObject("Crowd").transform;
        if (on) SyncCount();
        string doors = "";
        if (on)
        {
            Vector3 a, b, c, d;
            bool inWalk, outWalk;
            DoorPoints(entranceCell, out a, out b, out inWalk);
            DoorPoints(exitCell, out c, out d, out outWalk);
            doors = ", coming in " + (inWalk ? "from " + Xz(b) + " outside " + entranceCell + " to " + Xz(a) : "on " + entranceCell + " " + Xz(a)) +
                    ", leaving " + (outWalk ? "from " + Xz(c) + " to " + Xz(d) + " beside " + exitCell : "on " + exitCell + " " + Xz(c));
        }
        Debug.Log("[Crowd] visitors " + (on ? "on: " + visitors.Count + " one by one" + doors : "off") + "   (P)");
    }

    static string Xz(Vector3 p) { return "(" + p.x.ToString("0.0") + ", " + p.z.ToString("0.0") + ")"; }

    /// <summary>Number of visitors (0 .. 30). More: they come in one by one; fewer: the extra ones walk out.</summary>
    public void SetCount(int n)
    {
        int was = count;
        count = Mathf.Clamp(n, 0, 30);
        if (count == was) return;
        int inside = InsideCount;
        toast = "Visitors: " + count + (count > was ? (show ? "  (they come in one by one at " + entranceCell + ")" : "")
                                                    : (show && inside > count ? "  (" + (inside - count) + " walk out at " + exitCell + ")" : "")) +
                (show ? "" : "  (off: P)") + "   - / +";
        toastUntil = Time.unscaledTime + 2.5f;
        Debug.Log("[Crowd] visitors: " + was + " -> " + count);
        if (show && navInstance.valid) SyncCount();
    }

    // Count changed: new visitors start away (they come in one by one); extra ones away go now, extra ones inside walk
    // out (retiring) and are gone once they are out
    void SyncCount()
    {
        int want = Mathf.Max(0, count);
        for (int i = visitors.Count - 1; i >= 0; i--)   // retired visitors who are out now
        {
            var v = visitors[i];
            if (!v.retiring || v.inside) continue;
            if (v.root != null) Destroy(v.root.gameObject);
            visitors.RemoveAt(i);
        }
        int staying = 0;
        foreach (var v in visitors) if (!v.retiring) staying++;
        for (int i = visitors.Count - 1; i >= 0 && staying > want; i--)   // too many: first the ones away
        {
            var v = visitors[i];
            if (v.retiring || v.inside) continue;
            if (v.root != null) Destroy(v.root.gameObject);
            visitors.RemoveAt(i);
            staying--;
        }
        for (int i = visitors.Count - 1; i >= 0 && staying > want; i--)   // then the ones inside walk out
        {
            var v = visitors[i];
            if (v.retiring) continue;
            v.retiring = true;
            staying--;
        }
        foreach (var v in visitors)   // Count went up again: walking out ones stay after all (they come back later)
            if (staying < want && v.retiring) { v.retiring = false; staying++; }
        if (crowdRoot == null) crowdRoot = new GameObject("Crowd").transform;
        for (; staying < want; staying++) visitors.Add(MakeVisitor(visitors.Count));   // away: they come in one by one
    }

    bool CountSettled()
    {
        int staying = 0;
        foreach (var v in visitors)
        {
            if (v.retiring) return false;
            staying++;
        }
        return staying == count;
    }

    // ------------------------------------------------------------ coming in and leaving

    // the walkable point at a door cell (next to it when an object stands on it)
    bool DoorPoint(string cell, out Vector3 point)
    {
        point = Vector3.zero;
        Vector3 c;
        if (spawner == null || !spawner.TryLabelToWorld(cell, out c))
        {
            if (room == null) return false;
            c = cell == entranceCell ? room.EntrancePoint() : builtBounds.max;   // no board: entrance aisle / far corner
        }
        c.y = floorY;
        NavMeshHit hit;
        if (!NavMesh.SamplePosition(c, out hit, 2.5f, filter)) return false;
        point = hit.position;
        return true;
    }

    // A door of a grid edge cell: inside = the walkable point just inside the grid edge, outside = the free floor beyond
    // it (Door Step out). walk = false (outside == inside) when there is no free floor beyond the cell's edges.
    // False when there is no door at all (the cell is not on the board and nothing walkable is near).
    bool DoorPoints(string cell, out Vector3 inside, out Vector3 outside, out bool walk)
    {
        walk = false;
        outside = Vector3.zero;
        int row, col;
        if (spawner == null || !BoardCoordinates.TryParseLabel(cell, out row, out col) || room == null)
        {
            bool ok = DoorPoint(cell, out inside);
            outside = inside;
            return ok;
        }
        Transform g = spawner.BoardSpace;
        Vector3 sc = g.lossyScale;
        float cx = spawner.cellSize * Mathf.Abs(sc.x), cz = spawner.cellSize * Mathf.Abs(sc.z);
        float w = spawner.Cols * cx, d = spawner.Rows * cz;
        // the grid edges of this cell (front, back, left, right) and the free floor beyond each, in the room's box
        var edges = new List<KeyValuePair<Vector3, Vector3>>();   // edge middle (board space) -> outward direction
        if (row == 0) edges.Add(new KeyValuePair<Vector3, Vector3>(new Vector3((col + 0.5f) * cx, 0f, 0f), new Vector3(0f, 0f, -1f)));
        if (row == spawner.Rows - 1) edges.Add(new KeyValuePair<Vector3, Vector3>(new Vector3((col + 0.5f) * cx, 0f, d), new Vector3(0f, 0f, 1f)));
        if (col == 0) edges.Add(new KeyValuePair<Vector3, Vector3>(new Vector3(0f, 0f, (row + 0.5f) * cz), new Vector3(-1f, 0f, 0f)));
        if (col == spawner.Cols - 1) edges.Add(new KeyValuePair<Vector3, Vector3>(new Vector3(w, 0f, (row + 0.5f) * cz), new Vector3(1f, 0f, 0f)));
        Bounds roomBox = room.RoomBoundsWorld();
        float r = settings.agentRadius, best = 0f;
        Vector3 edge = Vector3.zero, outDir = Vector3.zero;
        foreach (var e in edges)
        {
            Vector3 m = g.position + g.rotation * e.Key, dir = g.rotation * e.Value;
            float free = FreeBeyond(roomBox, m, dir);
            if (free > best) { best = free; edge = m; outDir = dir; }
        }
        if (best < 2f * r + 0.1f)   // a wall right at the grid edge: the door is on the cell itself
        {
            bool ok = DoorPoint(cell, out inside);
            outside = inside;
            return ok;
        }
        // the walkable point just inside the edge, at the cell, else along the edge (an object on the cell)
        // along the edge: the board's x axis for a front / back edge, its z axis for a left / right edge
        Vector3 along = Mathf.Abs(Vector3.Dot(outDir, g.rotation * Vector3.forward)) > 0.5f ? g.rotation * new Vector3(1f, 0f, 0f)
                                                                                         : g.rotation * new Vector3(0f, 0f, 1f);
        float inset = r + 0.05f;
        for (int k = 0; k <= 16; k++)
        {
            float off = ((k + 1) / 2) * 0.25f * (k % 2 == 1 ? 1f : -1f);   // 0, +0.25, -0.25, +0.5 ...
            Vector3 p = edge - outDir * inset + along * off;
            p.y = floorY;
            NavMeshHit hit;
            if (!NavMesh.SamplePosition(p, out hit, 0.2f, filter)) continue;
            inside = hit.position;
            float step = Mathf.Min(doorStep, best - r - 0.05f);
            outside = inside + outDir * (Vector3.Dot(edge - inside, outDir) + step);   // straight out, across the edge
            outside.y = floorY;
            walk = true;
            return true;
        }
        bool found = DoorPoint(cell, out inside);   // the whole edge is blocked: the door is on the cell
        outside = inside;
        return found;
    }

    // free floor from a grid edge point along dir until the room's inner box ends (m)
    static float FreeBeyond(Bounds box, Vector3 from, Vector3 dir)
    {
        float t = float.MaxValue;
        if (dir.x > 1e-4f) t = Mathf.Min(t, (box.max.x - from.x) / dir.x);
        else if (dir.x < -1e-4f) t = Mathf.Min(t, (box.min.x - from.x) / dir.x);
        if (dir.z > 1e-4f) t = Mathf.Min(t, (box.max.z - from.z) / dir.z);
        else if (dir.z < -1e-4f) t = Mathf.Min(t, (box.min.z - from.z) / dir.z);
        return t == float.MaxValue ? 0f : Mathf.Max(0f, t);
    }

    // the next visitor comes in when the entrance is clear and Entry Interval has passed
    void EnterNext()
    {
        if (Time.time < nextEntry) return;
        Visitor next = null;
        foreach (var v in visitors)
            if (!v.inside && !v.retiring && Time.time >= v.awayUntil) { next = v; break; }
        if (next == null) return;
        Vector3 inDoor, outDoor;
        bool walkIn;
        if (!DoorPoints(entranceCell, out inDoor, out outDoor, out walkIn)) { nextEntry = Time.time + 1f; return; }
        bool busy = player != null && (Flat(player.transform.position - inDoor) < 0.8f || Flat(player.transform.position - outDoor) < 0.8f);
        foreach (var v in visitors)
            busy |= v.inside && (v.stage == WalkIn || Flat(v.root.position - inDoor) < 0.7f || Flat(v.root.position - outDoor) < 0.7f);
        if (busy) { nextEntry = Time.time + 0.5f; return; }   // the one before is still in the doorway
        Enter(next, inDoor, outDoor, walkIn);
        nextEntry = Time.time + Random.Range(entryInterval.x, entryInterval.y);
    }

    void Enter(Visitor v, Vector3 inDoor, Vector3 outDoor, bool walkIn)
    {
        Dress(v);   // new colours and height for each visit
        Vector3 start = walkIn ? outDoor : inDoor;
        Vector3 inward = walkIn ? inDoor - outDoor : builtBounds.center - inDoor;
        inward.y = 0f;
        v.root.SetPositionAndRotation(start, inward.sqrMagnitude > 1e-4f ? Quaternion.LookRotation(inward) : Quaternion.identity);
        v.agent.enabled = !walkIn;   // off the NavMesh until it steps onto the grid
        v.root.gameObject.SetActive(true);
        v.inside = true;
        v.leaving = false;
        v.look = null;
        v.phase = v.swing = 0f;
        v.exitTries = 0;
        v.stopsLeft = Random.Range(stopsBeforeLeaving.x, Mathf.Max(stopsBeforeLeaving.x, stopsBeforeLeaving.y) + 1);
        if (walkIn)
        {
            v.stage = WalkIn;
            v.walkTo = inDoor;
            return;
        }
        v.stage = Roam;
        v.agent.Warp(inDoor);
        NewTarget(v);
    }

    // walks to the exit cell (then out, see StepOff)
    void HeadOut(Visitor v)
    {
        Vector3 inDoor, outDoor;
        if (!DoorPoints(exitCell, out inDoor, out outDoor, out v.outsideExit)) { Leave(v, true); return; }
        v.outside = outDoor;
        v.leaving = true;
        v.look = null;
        v.agent.updateRotation = true;
        v.target = inDoor;
        v.stuck = 0f;
        v.walking = v.agent.SetDestination(inDoor);
        if (!v.walking) Leave(v, true);
    }

    // at the exit door: off the NavMesh, a straight walk out onto the free floor, then gone
    void StepOff(Visitor v)
    {
        if (!v.outsideExit) { Leave(v, true); return; }
        v.agent.enabled = false;
        v.stage = WalkOut;
        v.walkTo = v.outside;
        v.walking = v.leaving = false;
    }

    // a straight walk in or out (no NavMesh outside the grid)
    void WalkStraight(Visitor v, float dt)
    {
        Vector3 p = v.root.position, to = v.walkTo;
        to.y = p.y;
        Vector3 d = to - p;
        float dist = Flat(d), step = v.agent.speed * dt;
        if (dist <= step)
        {
            v.root.position = to;
            Animate(v, dt, 0f);
            if (v.stage == WalkIn)   // on the grid: the NavMesh takes over
            {
                v.agent.enabled = true;
                v.agent.Warp(to);
                v.stage = Roam;
                if (v.retiring) HeadOut(v);
                else NewTarget(v);
            }
            else Leave(v, true);
            return;
        }
        d.y = 0f;
        v.root.position = p + d / dist * step;
        v.root.rotation = Quaternion.RotateTowards(v.root.rotation, Quaternion.LookRotation(d), 360f * dt);
        Animate(v, dt, v.agent.speed);
    }

    // gone from the store; comes back after Away Seconds
    void Leave(Visitor v, bool comeBackLater)
    {
        v.inside = v.leaving = v.walking = false;
        v.stage = Away;
        v.look = null;
        if (v.root != null) v.root.gameObject.SetActive(false);
        v.awayUntil = comeBackLater ? Time.time + Random.Range(awaySeconds.x, awaySeconds.y) : 0f;
    }

    // ------------------------------------------------------------ every frame

    void Update()
    {
#if ENABLE_INPUT_SYSTEM
        Keyboard k = Keyboard.current;
        if (k != null && !PromptBar.IsTyping && k.pKey.wasPressedThisFrame) Toggle();
        if (k != null && !PromptBar.IsTyping && (k.minusKey.wasPressedThisFrame || k.numpadMinusKey.wasPressedThisFrame)) SetCount(count - 1);
        if (k != null && !PromptBar.IsTyping && (k.equalsKey.wasPressedThisFrame || k.numpadPlusKey.wasPressedThisFrame)) SetCount(count + 1);
#else
        if (!PromptBar.IsTyping && Input.GetKeyDown(KeyCode.P)) Toggle();
        if (!PromptBar.IsTyping && (Input.GetKeyDown(KeyCode.Minus) || Input.GetKeyDown(KeyCode.KeypadMinus))) SetCount(count - 1);
        if (!PromptBar.IsTyping && (Input.GetKeyDown(KeyCode.Equals) || Input.GetKeyDown(KeyCode.KeypadPlus))) SetCount(count + 1);
#endif
        if (!navInstance.valid) return;
        if (Time.unscaledTime >= nextObstacleScan)
        {
            nextObstacleScan = Time.unscaledTime + 0.25f;
            ScanObstacles();
        }
        if (Time.unscaledTime >= nextRoomCheck)   // board moved, room rebuilt, a setting changed: build it again
        {
            nextRoomCheck = Time.unscaledTime + 2f;
            if (NavKey() != builtKey) BuildNavMesh();
        }
        UpdateOverlay();
        if (!show) return;
        if (!CountSettled()) SyncCount();
        EnterNext();
        float dt = Time.deltaTime;
        foreach (var v in visitors) if (v.inside) Step(v, dt);
    }

    void Step(Visitor v, float dt)
    {
        if (v.stage == WalkIn || v.stage == WalkOut)
        {
            WalkStraight(v, dt);
            return;
        }
        NavMeshAgent a = v.agent;
        if (a == null || !a.isActiveAndEnabled) return;
        if (!a.isOnNavMesh)
        {
            KeepOnNavMesh(v);
            return;
        }
        if (v.retiring && !v.leaving)   // Count went down: off to the exit now
        {
            HeadOut(v);
            if (!v.inside) return;
        }
        if (v.walking && v.leaving)
        {
            if (!a.pathPending && a.remainingDistance <= a.stoppingDistance + 0.3f) { StepOff(v); return; }
            if (a.velocity.sqrMagnitude < 0.01f && !a.pathPending) v.stuck += dt;
            else v.stuck = 0f;
            if (v.stuck > 3f)   // the way out is blocked (the player, an object that just arrived ...)
            {
                v.stuck = 0f;
                if (Flat(v.root.position - v.target) < 1.5f) { StepOff(v); return; }
                if (++v.exitTries >= 3) { Leave(v, true); return; }
                HeadOut(v);
            }
        }
        else if (v.walking)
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
            if (v.wait <= 0f)
            {
                if (--v.stopsLeft <= 0) HeadOut(v);   // seen enough: off to the exit
                else NewTarget(v);
            }
        }
        Animate(v, dt, a.velocity.magnitude);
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
        v.leaving = false;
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
            if (o == self || o.root == null || !o.inside) continue;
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
        if (v.stage != Roam || v.agent == null || !v.agent.isActiveAndEnabled || v.agent.isOnNavMesh) return;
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
    static void Animate(Visitor v, float dt, float speed)
    {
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

    // a visitor who is away (inactive); Enter puts it at the entrance
    Visitor MakeVisitor(int index)
    {
        var v = new Visitor();
        var go = new GameObject("Visitor_" + (index + 1));
        go.SetActive(false);   // the agent is created on enable, with our agent type already set
        go.layer = 2;          // Ignore Raycast
        go.transform.SetParent(crowdRoot, false);
        v.root = go.transform;

        v.body = Pivot(v.root, "Body", Vector3.zero);
        v.figure = Pivot(v.body, "Figure", Vector3.zero);   // scaled by the person's height
        v.shirt.Add(Part(PrimitiveType.Capsule, v.figure, "Torso", new Vector3(0f, 1.18f, 0f), new Vector3(0.36f, 0.36f, 0.22f)));
        v.skin.Add(Part(PrimitiveType.Sphere, v.figure, "Head", new Vector3(0f, 1.64f, 0f), new Vector3(0.2f, 0.24f, 0.22f)));
        v.hair.Add(Part(PrimitiveType.Sphere, v.figure, "Hair", new Vector3(0f, 1.69f, -0.015f), new Vector3(0.215f, 0.19f, 0.235f)));
        v.hipL = Pivot(v.figure, "Hip_L", new Vector3(-0.09f, 0.86f, 0f));
        v.hipR = Pivot(v.figure, "Hip_R", new Vector3(0.09f, 0.86f, 0f));
        v.pants.Add(Part(PrimitiveType.Capsule, v.hipL, "Leg_L", new Vector3(0f, -0.43f, 0f), new Vector3(0.13f, 0.43f, 0.13f)));
        v.pants.Add(Part(PrimitiveType.Capsule, v.hipR, "Leg_R", new Vector3(0f, -0.43f, 0f), new Vector3(0.13f, 0.43f, 0.13f)));
        v.armL = Pivot(v.figure, "Shoulder_L", new Vector3(-0.23f, 1.44f, 0f));
        v.armR = Pivot(v.figure, "Shoulder_R", new Vector3(0.23f, 1.44f, 0f));
        v.shirt.Add(Part(PrimitiveType.Capsule, v.armL, "Arm_L", new Vector3(0f, -0.3f, 0f), new Vector3(0.095f, 0.32f, 0.095f)));
        v.shirt.Add(Part(PrimitiveType.Capsule, v.armR, "Arm_R", new Vector3(0f, -0.3f, 0f), new Vector3(0.095f, 0.32f, 0.095f)));

        v.capsule = go.AddComponent<CapsuleCollider>();   // the player bumps into people
        v.capsule.radius = 0.2f;

        var a = go.AddComponent<NavMeshAgent>();
        a.agentTypeID = settings.agentTypeID;
        a.radius = settings.agentRadius;
        a.baseOffset = 0f;
        a.acceleration = 3f;
        a.angularSpeed = 300f;
        a.stoppingDistance = 0.15f;
        a.autoBraking = true;
        a.obstacleAvoidanceType = ObstacleAvoidanceType.MedQualityObstacleAvoidance;
        v.agent = a;
        Dress(v);
        return v;
    }

    // clothes colour with Color Saturation applied (hue and brightness kept); rounded so materials are shared
    Color Mute(Color c)
    {
        float h, sat, v;
        Color.RGBToHSV(c, out h, out sat, out v);
        Color m = Color.HSVToRGB(h, Mathf.Clamp01(sat * Mathf.Max(0f, colorSaturation)), v);
        return new Color(Mathf.Round(m.r * 64f) / 64f, Mathf.Round(m.g * 64f) / 64f, Mathf.Round(m.b * 64f) / 64f, 1f);
    }

    // colours, height and pace of one visit
    void Dress(Visitor v)
    {
        Color shirt = Mute(Shirts[Random.Range(0, Shirts.Length)]), pants = Mute(Pants[Random.Range(0, Pants.Length)]);
        Color skin = Skins[Random.Range(0, Skins.Length)], hair = Hairs[Random.Range(0, Hairs.Length)];
        foreach (var r in v.shirt) r.sharedMaterial = MaterialFor(shirt);
        foreach (var r in v.pants) r.sharedMaterial = MaterialFor(pants);
        foreach (var r in v.skin) r.sharedMaterial = MaterialFor(skin);
        foreach (var r in v.hair) r.sharedMaterial = MaterialFor(hair);
        v.scale = Random.Range(heightRange.x, heightRange.y) / 1.76f;
        v.stride = 0.7f * v.scale;
        v.figure.localScale = Vector3.one * v.scale;
        v.capsule.center = new Vector3(0f, 0.88f * v.scale, 0f);
        v.capsule.height = 1.76f * v.scale;
        v.agent.height = 1.76f * v.scale;
        v.agent.speed = Random.Range(speedRange.x, speedRange.y);
        v.agent.avoidancePriority = Random.Range(30, 70);
    }

    static Transform Pivot(Transform parent, string name, Vector3 at)
    {
        var t = new GameObject(name).transform;
        t.SetParent(parent, false);
        t.localPosition = at;
        t.gameObject.layer = 2;
        return t;
    }

    Renderer Part(PrimitiveType type, Transform parent, string name, Vector3 at, Vector3 scale)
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
        r.shadowCastingMode = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
        return r;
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

    // the note after P, for a few seconds at the top of the screen
    void OnGUI()
    {
        if (toast == null || Time.unscaledTime > toastUntil || ScreenUi.Hidden) return;
        if (toastStyle == null)
        {
            toastStyle = new GUIStyle(GUI.skin.box) { fontSize = 15, richText = true, alignment = TextAnchor.MiddleCenter };
            toastStyle.normal.textColor = Color.white;
        }
        var content = new GUIContent(toast);
        Vector2 size = toastStyle.CalcSize(content);
        GUI.Box(new Rect((Screen.width - size.x - 24f) * 0.5f, 56f, size.x + 24f, size.y + 10f), content, toastStyle);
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
