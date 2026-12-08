// BlockBoardArea.cs
// Life-size play area for the block board (skeleton to build on).
//
// What it does when Unity starts
//  1) Places a floor area of rows x cols cells in front of the user (real scale: 1 Unity unit = 1 m).
//  2) Draws the area: floor tint, outline, cell grid, cell labels (R1C1 ...), and a standing zone around it.
//  3) Points BlockBoardSpawner at the area, so a block placed on the physical board appears as a
//     life-size object on the matching cell. People stand in the zone and can walk into the area.
//
// Layout (same as docs/PROTOCOL.md)
//  - This GameObject's transform = front-left corner of cell R1C1, on the floor.
//  - +X = C1 → C4 (right), +Z = R1 → R6 (away from where people start), +Y = up.
//  - Cell (row, col) center = ((col + 0.5) * cellWorldSize, 0, (row + 0.5) * cellWorldSize).
//
// Setup (Mixed Reality template)
//  - XR Origin: Tracking Origin Mode = Floor, so y = 0 is the real floor.
//  - Scene: BlockBoard (BlockBoardReceiver) + BoardArea (this script + BlockBoardSpawner).
//  - Press R (keyboard) or call PlaceInFrontOfUser() from a button to re-place the area.
//
// Next steps (not in this skeleton): anchor the area with an AR anchor so it does not drift,
// let the user drag/rotate the area, and check it fits inside the headset's play boundary.

using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

public class BlockBoardArea : MonoBehaviour
{
    [Header("Size (meters)")]
    public int rows = 6;
    public int cols = 4;

    [Tooltip("Size of one cell in the room. 0.6 m → area 2.4 m (X) x 3.6 m (Z)")]
    public float cellWorldSize = 0.6f;

    [Tooltip("Width of the standing zone around the area")]
    public float standingMargin = 1.0f;

    [Tooltip("Measured cell pitch of the physical board in meters (for reference only). 0 = not measured yet")]
    public float realCellPitch = 0f;

    [Header("Placement")]
    [Tooltip("Headset camera. Empty = Camera.main")]
    public Transform head;

    [Tooltip("Distance from the user to the R1 edge when the area is placed")]
    public float startDistance = 1.0f;

    [Tooltip("Floor height in world space (0 when the XR Origin tracks from the floor)")]
    public float floorY = 0f;

    public bool placeOnStart = true;

    [Tooltip("Press R to place the area in front of the user again. Off in the FPS scene, where the room is fixed")]
    public bool replaceWithRKey = true;

    [Header("Look")]
    public bool showGrid = true;
    public bool showLabels = true;
    public Color areaColor = new Color(1f, 0.55f, 0.15f, 0.9f);
    public Color zoneColor = new Color(0.3f, 0.7f, 1f, 0.25f);
    public float lineWidth = 0.02f;
    [Tooltip("Optional. Empty = Sprites/Default (unlit, transparent, works in URP)")]
    public Material lineMaterial;

    [Header("Links")]
    [Tooltip("Optional. Its boardOrigin, cellSize and heightOffset are set to this area")]
    public BlockBoardSpawner spawner;

    /// <summary>Area size in meters: x = width (C1..C4), y = depth (R1..R6).</summary>
    public Vector2 AreaSize { get { return BoardCoordinates.BoardSize(rows, cols, cellWorldSize); } }

    /// <summary>Room meters per board meter (null-safe: 0 if the real pitch is not measured).</summary>
    public float ScaleFactor { get { return realCellPitch > 0f ? cellWorldSize / realCellPitch : 0f; } }

    Transform visuals;
    Material mat;
    bool visualsShown = true;

    void Awake()
    {
        if (spawner == null) spawner = GetComponent<BlockBoardSpawner>();
        if (spawner != null)
        {
            spawner.boardOrigin = transform;
            spawner.cellSize = cellWorldSize;
            spawner.heightOffset = 0f;
        }
        mat = lineMaterial != null ? lineMaterial : new Material(Shader.Find("Sprites/Default"));
        BuildVisuals();
    }

    void Start()
    {
        if (placeOnStart) PlaceInFrontOfUser();
    }

    void Update()
    {
#if ENABLE_INPUT_SYSTEM
        if (replaceWithRKey && Keyboard.current != null && Keyboard.current.rKey.wasPressedThisFrame) PlaceInFrontOfUser();
#endif
    }

    // ------------------------------------------------------------ placement

    /// <summary>
    /// Puts the area on the floor so its R1 edge is startDistance in front of the user,
    /// centered left-right, with R1 → R6 pointing away from the user.
    /// </summary>
    public void PlaceInFrontOfUser()
    {
        Transform h = head != null ? head : (Camera.main != null ? Camera.main.transform : null);
        Vector3 pos = h != null ? h.position : Vector3.zero;
        Vector3 fwd = h != null ? h.forward : Vector3.forward;
        fwd.y = 0f;
        if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
        fwd.Normalize();

        Quaternion rot = Quaternion.LookRotation(fwd, Vector3.up);
        Vector3 right = rot * Vector3.right;
        Vector3 frontCenter = new Vector3(pos.x, floorY, pos.z) + fwd * startDistance;
        transform.SetPositionAndRotation(frontCenter - right * (AreaSize.x * 0.5f), rot);
    }

    /// <summary>Cell center on the floor, in world space.</summary>
    public Vector3 CellCenterWorld(int row, int col)
    {
        return transform.TransformPoint(BoardCoordinates.CellCenterLocal(row, col, cellWorldSize));
    }

    /// <summary>True if a world position (for example the headset) is inside the area.</summary>
    public bool IsInsideArea(Vector3 world)
    {
        Vector3 p = transform.InverseTransformPoint(world);
        return p.x >= 0f && p.x <= AreaSize.x && p.z >= 0f && p.z <= AreaSize.y;
    }

    // ------------------------------------------------------------ visuals

    /// <summary>
    /// Shows or hides the floor visuals (standing zone, tint, outline, grid, cell labels). The desktop FPS scene
    /// shows them only in debug mode (L, see DebugMode); the mixed reality scene keeps them on.
    /// </summary>
    public void SetVisualsVisible(bool on)
    {
        visualsShown = on;
        if (visuals != null) visuals.gameObject.SetActive(on);
    }

    /// <summary>Rebuilds the floor visuals (call after changing size or colors at runtime).</summary>
    public void BuildVisuals()
    {
        if (visuals != null) Destroy(visuals.gameObject);
        visuals = new GameObject("AreaVisuals").transform;
        visuals.SetParent(transform, false);

        float w = AreaSize.x, d = AreaSize.y, m = standingMargin;

        // Standing zone (larger, drawn first) and area floor tint (on top of it)
        MakeFloorQuad("StandingZone", new Vector3(w * 0.5f, 0.001f, d * 0.5f), w + 2f * m, d + 2f * m, zoneColor);
        MakeFloorQuad("AreaFloor", new Vector3(w * 0.5f, 0.002f, d * 0.5f), w, d,
                      new Color(areaColor.r, areaColor.g, areaColor.b, 0.12f));

        // Outline
        MakeLine("Outline", new[] { P(0f, 0f), P(w, 0f), P(w, d), P(0f, d), P(0f, 0f) }, lineWidth * 2f);

        // Cell grid
        if (showGrid)
        {
            for (int c = 1; c < cols; c++)
                MakeLine("GridCol" + c, new[] { P(c * cellWorldSize, 0f), P(c * cellWorldSize, d) }, lineWidth);
            for (int r = 1; r < rows; r++)
                MakeLine("GridRow" + r, new[] { P(0f, r * cellWorldSize), P(w, r * cellWorldSize) }, lineWidth);
        }

        // Cell labels lying flat on the floor
        if (showLabels)
        {
            Font font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    MakeLabel(BoardCoordinates.CellLabel(r, c),
                              new Vector3((c + 0.5f) * cellWorldSize, 0.004f, (r + 0.15f) * cellWorldSize), font);
        }
        visuals.gameObject.SetActive(visualsShown);
    }

    Vector3 P(float x, float z) { return new Vector3(x, 0.003f, z); }

    void MakeFloorQuad(string name, Vector3 center, float sizeX, float sizeZ, Color color)
    {
        GameObject q = GameObject.CreatePrimitive(PrimitiveType.Quad);
        q.name = name;
        Collider col = q.GetComponent<Collider>();
        if (col != null) Destroy(col);
        q.transform.SetParent(visuals, false);
        q.transform.localPosition = center;
        q.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);   // a Quad faces -Z; lay it flat facing up
        q.transform.localScale = new Vector3(sizeX, sizeZ, 1f);
        Renderer rend = q.GetComponent<Renderer>();
        if (rend != null)
        {
            rend.material = mat;
            rend.material.color = color;
        }
    }

    void MakeLine(string name, Vector3[] points, float width)
    {
        GameObject go = new GameObject(name);
        go.transform.SetParent(visuals, false);
        LineRenderer lr = go.AddComponent<LineRenderer>();
        lr.useWorldSpace = false;
        lr.positionCount = points.Length;
        lr.SetPositions(points);
        lr.startWidth = width;
        lr.endWidth = width;
        lr.material = mat;
        lr.startColor = areaColor;
        lr.endColor = areaColor;
    }

    void MakeLabel(string text, Vector3 localPos, Font font)
    {
        GameObject go = new GameObject("Label_" + text);
        go.transform.SetParent(visuals, false);
        go.transform.localPosition = localPos;
        go.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);  // readable from the R1 side
        TextMesh tm = go.AddComponent<TextMesh>();
        tm.text = text;
        tm.anchor = TextAnchor.MiddleCenter;
        tm.alignment = TextAlignment.Center;
        tm.fontSize = 48;
        tm.characterSize = cellWorldSize * 0.03f;
        tm.color = areaColor;
        if (font != null)
        {
            tm.font = font;
            MeshRenderer mr = go.GetComponent<MeshRenderer>();
            if (mr != null) mr.material = font.material;
        }
    }

    // Scene view preview before pressing Play
    void OnDrawGizmos()
    {
        float w = cols * cellWorldSize, d = rows * cellWorldSize, m = standingMargin;
        Gizmos.color = areaColor;
        DrawRect(0f, 0f, w, d);
        Gizmos.color = zoneColor;
        DrawRect(-m, -m, w + m, d + m);
    }

    void DrawRect(float x0, float z0, float x1, float z1)
    {
        Vector3 a = transform.TransformPoint(new Vector3(x0, 0f, z0));
        Vector3 b = transform.TransformPoint(new Vector3(x1, 0f, z0));
        Vector3 c = transform.TransformPoint(new Vector3(x1, 0f, z1));
        Vector3 e = transform.TransformPoint(new Vector3(x0, 0f, z1));
        Gizmos.DrawLine(a, b);
        Gizmos.DrawLine(b, c);
        Gizmos.DrawLine(c, e);
        Gizmos.DrawLine(e, a);
    }
}
