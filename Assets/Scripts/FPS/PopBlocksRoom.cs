// PopBlocksRoom.cs
// The room around the board area in the desktop FPS scene: floor, four walls and a ceiling at real scale
// (1 Unity unit = 1 m). The 6 x 4 board area (BlockBoardArea) lies on the floor. With wallsAtBoard (default)
// the store walls stand right behind column C1 and row R6, as in the layout picture the generator draws;
// the other two sides get aisles:
//
//              back wall, right behind R6
//    +---------------------+--------+
//    | R6                  |        |
//    |     board area      | aisle  |   left wall right behind C1,
//    | R1  C1 ...... C4    |        |   sideMargin aisle right of C4
//    +---------------------+        |
//    |  frontMargin (entrance aisle, the player starts here)
//    +------------------------------+
//              front wall
//
// Floor, walls and ceiling take the colours of the generated scene (GenerationClient.SceneColorsChanged: in layout
// mode measured in the FLUX photo of the space, otherwise from the plan), blending over Color Fade Seconds. In Play
// mode the floor is plain (no tiles) and gets a pastel version of the scene's floor colour; the ceiling gets a lighter
// version of the wall colour (Ceiling Pastel). Clear objects brings back their own colours.
//
// With a 1.5 m cell the board area is 6 m wide (C1..C4) and 9 m deep (R1..R6), so the default room is
// about 7.6 m x 11.8 m with a 3 m ceiling: the size of a small pop-up store.
// To resize: change BoardArea > Cell World Size or the margins here, then right-click this component >
// Rebuild Room. It also rebuilds by itself on Play when a size changed.
//
// Floor, walls and ceiling do not cast shadows (shellCastsShadows), so the sun lights the inside evenly
// like store lighting, while the block objects still cast shadows on the floor.

using UnityEngine;
using UnityEngine.Rendering;

public class PopBlocksRoom : MonoBehaviour
{
    const string RootName = "RoomShell";
    const string MeshPrefix = "PopBlocksRoom_";

    [Tooltip("Board area the room is built around. Empty = the first BlockBoardArea in the scene")]
    public BlockBoardArea area;

    [Header("Size (meters)")]
    public float ceilingHeight = 3.0f;
    [Tooltip("Aisle in front of row R1 (the entrance side, where the player starts)")]
    public float frontMargin = 2.0f;
    [Tooltip("The left wall stands right behind column C1 and the back wall right behind row R6 (no aisle there), " +
             "like the store layout the generator draws. Off = aisles on all sides")]
    public bool wallsAtBoard = true;
    [Tooltip("Aisle right of C4 (and left of C1 when Walls At Board is off)")]
    public float sideMargin = 0.8f;
    [Tooltip("Aisle behind row R6 (only when Walls At Board is off)")]
    public float backMargin = 0.8f;
    public float wallThickness = 0.2f;
    public bool buildCeiling = true;

    [Header("Look")]
    public Material floorMaterial;
    public Material wallMaterial;
    public Material ceilingMaterial;
    [Tooltip("One floor tile in meters; the floor texture repeats once per tile (0.75 m = 2 tiles per 1.5 m cell)")]
    public float floorTileSize = 0.75f;
    [Tooltip("Off = floor, walls and ceiling do not block the sun (even, store-like light)")]
    public bool shellCastsShadows = false;

    [Header("Style colours")]
    [Tooltip("Paint the floor and the walls with the colours of the generated scene (Play mode)")]
    public bool usePromptColors = true;
    [Tooltip("Empty = the first GenerationClient in the scene")]
    public GenerationClient generation;
    [Tooltip("Plain floor in Play mode: no tile texture, one soft pastel colour made from the scene's floor colour")]
    public bool plainFloor = true;
    [Tooltip("Plain floor colour before any prompt (and after Clear objects)")]
    public Color plainFloorColor = new Color(0.90f, 0.87f, 0.82f);
    [Tooltip("How pastel the floor colour from the scene photo becomes: 0 = as measured, 1 = light and soft")]
    [Range(0f, 1f)] public float floorPastel = 0.85f;
    [Tooltip("How pastel the wall colour becomes (0 = as measured)")]
    [Range(0f, 1f)] public float wallPastel = 0.35f;
    [Tooltip("Paint the ceiling with a lighter version of the wall colour")]
    public bool ceilingFromWalls = true;
    [Tooltip("How pastel (lighter, softer) the ceiling is compared with the wall colour (0 = same as measured)")]
    [Range(0f, 1f)] public float ceilingPastel = 0.6f;
    [Tooltip("Seconds for the floor and wall colours to blend into new ones")]
    public float colorFadeSeconds = 1.5f;
    [Tooltip("Average brightness of the floor texture (the generated tile is about 0.78). A style colour is divided by it, " +
             "so a textured floor ends up about that colour. Used only when Plain Floor is off")]
    [Range(0.2f, 1f)] public float floorTextureBrightness = 0.78f;

    [Header("Player")]
    [Tooltip("Optional. Put at the entrance, facing R6, when Play starts")]
    public FirstPersonController player;
    public bool movePlayerToEntrance = true;

    [SerializeField, HideInInspector] string builtKey = "";

    Transform Origin { get { return area != null ? area.transform : transform; } }
    Vector2 BoardSize { get { return area != null ? area.AreaSize : new Vector2(6f, 9f); } }

    /// <summary>Inner floor of the room in board space: x = left..right, y = front (R1 side)..back (R6 side).</summary>
    public Rect FloorRectLocal
    {
        get
        {
            Vector2 b = BoardSize;
            float left = wallsAtBoard ? 0f : sideMargin;
            float back = wallsAtBoard ? 0f : backMargin;
            return Rect.MinMaxRect(-left, -frontMargin, b.x + sideMargin, b.y + back);
        }
    }

    /// <summary>Where the player starts: middle of the entrance aisle, on the floor, in world space.</summary>
    public Vector3 EntrancePoint()
    {
        return Origin.TransformPoint(new Vector3(BoardSize.x * 0.5f, 0f, -frontMargin * 0.55f));
    }

    /// <summary>Yaw that faces into the room (toward R6).</summary>
    public float EntranceYaw()
    {
        return Origin.eulerAngles.y;
    }

    void Awake()
    {
        if (area == null) area = FindFirstObjectByType<BlockBoardArea>();
    }

    void Start()
    {
        if (transform.Find(RootName) == null || builtKey != SizeKey()) Build();
        if (player != null && movePlayerToEntrance) player.TeleportTo(EntrancePoint(), EntranceYaw(), true);
        HookGeneration();
    }

    void OnEnable()
    {
        HookGeneration();
    }

    void OnDisable()
    {
        if (gen != null) gen.SceneColorsChanged -= OnSceneColors;
        gen = null;
    }

    void Update()
    {
        // The GenerationClient may be added during Play (PromptBar adds one when the scene has none),
        // after this room started: look for it once a second until it is there.
        if (gen == null && usePromptColors && Time.unscaledTime >= nextHookTry)
        {
            nextHookTry = Time.unscaledTime + 1f;
            HookGeneration();
        }
        FadeColors();
    }

    /// <summary>Inner space of the room in world space (floor to ceiling), e.g. for a reflection probe box.</summary>
    public Bounds RoomBoundsWorld()
    {
        Rect f = FloorRectLocal;
        float h = Mathf.Max(2f, ceilingHeight);
        var b = new Bounds(Origin.TransformPoint(new Vector3(f.xMin, 0f, f.yMin)), Vector3.zero);
        foreach (float x in new[] { f.xMin, f.xMax })
            foreach (float z in new[] { f.yMin, f.yMax })
                foreach (float y in new[] { 0f, h })
                    b.Encapsulate(Origin.TransformPoint(new Vector3(x, y, z)));
        return b;
    }

    void HookGeneration()
    {
        if (gen != null || !Application.isPlaying) return;
        gen = generation != null ? generation : FindFirstObjectByType<GenerationClient>();
        if (gen == null) return;
        gen.SceneColorsChanged += OnSceneColors;
        if (gen.FloorColor.HasValue || gen.WallColor.HasValue) OnSceneColors(gen.FloorColor, gen.WallColor);
    }

    // ------------------------------------------------------------ style colours

    GenerationClient gen;
    float nextHookTry;
    Color? floorStyle, wallStyle;
    readonly System.Collections.Generic.Dictionary<Renderer, Color> ownColors =
        new System.Collections.Generic.Dictionary<Renderer, Color>();
    readonly System.Collections.Generic.Dictionary<Renderer, Color> targetColors =
        new System.Collections.Generic.Dictionary<Renderer, Color>();

    /// <summary>A softer, lighter version of a colour (amount 0 = unchanged, 1 = pastel).</summary>
    public static Color Pastel(Color c, float amount)
    {
        float h, s, v;
        Color.RGBToHSV(c, out h, out s, out v);
        float ps = Mathf.Min(s, 0.32f) * 0.75f;          // at most a gentle tint
        float pv = Mathf.Lerp(0.80f, 0.94f, v);          // light, but keeps dark / light apart a little
        return Color.HSVToRGB(h, Mathf.Lerp(s, ps, amount), Mathf.Lerp(v, pv, amount));
    }

    void OnSceneColors(Color? floor, Color? wall)
    {
        floorStyle = floor;
        wallStyle = wall;
        ApplyStyleColors();
    }

    /// <summary>Sets the colours the floor, walls and ceiling blend into: the scene colours (floor as a pastel, ceiling
    /// as a lighter wall colour), or their own
    /// colours when there are none (Play mode only; the material assets are not changed).</summary>
    public void ApplyStyleColors()
    {
        ApplyStyleColors(false);
    }

    void ApplyStyleColors(bool immediate)
    {
        if (!Application.isPlaying) return;
        Transform root = transform.Find(RootName);
        if (root == null) return;
        foreach (Transform part in root)
        {
            bool isFloor = part.name == "Floor", isWall = part.name.StartsWith("Wall_");
            bool isCeiling = part.name == "Ceiling" && ceilingFromWalls;
            if (!isFloor && !isWall && !isCeiling) continue;
            var r = part.GetComponent<Renderer>();
            if (r == null) continue;
            Material m = r.material;   // this renderer's own copy
            bool first = !ownColors.ContainsKey(r);
            if (first)
            {
                if (isFloor && plainFloor)
                {
                    m.mainTexture = null;                                   // no tiles: one soft colour
                    if (m.HasProperty("_BaseMap")) m.SetTexture("_BaseMap", null);
                    ownColors[r] = plainFloorColor;
                    SetBaseColor(m, plainFloorColor);
                }
                else ownColors[r] = BaseColor(m);
            }
            Color own = ownColors[r];
            Color? style = usePromptColors ? (isFloor ? floorStyle : wallStyle) : null;   // the ceiling follows the walls
            Color c = own;
            if (style.HasValue)
            {
                c = Pastel(style.Value, isFloor ? floorPastel : isCeiling ? ceilingPastel : wallPastel);
                if (m.mainTexture != null && floorTextureBrightness > 0.05f)
                {
                    float k = 1f / floorTextureBrightness;
                    c = new Color(Mathf.Clamp01(c.r * k), Mathf.Clamp01(c.g * k), Mathf.Clamp01(c.b * k), own.a);
                }
            }
            c.a = own.a;
            targetColors[r] = c;
            if (immediate || first || colorFadeSeconds <= 0f) SetBaseColor(m, c);
        }
    }

    void FadeColors()
    {
        if (targetColors.Count == 0) return;
        float k = 1f - Mathf.Exp(-Time.unscaledDeltaTime * 4f / Mathf.Max(0.05f, colorFadeSeconds));
        foreach (var kv in targetColors)
        {
            if (kv.Key == null) continue;
            Material m = kv.Key.material;
            Color now = BaseColor(m);
            if (Mathf.Abs(now.r - kv.Value.r) + Mathf.Abs(now.g - kv.Value.g) + Mathf.Abs(now.b - kv.Value.b) < 0.002f) continue;
            SetBaseColor(m, Color.Lerp(now, kv.Value, k));
        }
    }

    static Color BaseColor(Material m)
    {
        return m.HasProperty("_BaseColor") ? m.GetColor("_BaseColor") : m.color;
    }

    static void SetBaseColor(Material m, Color c)
    {
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        else m.color = c;
    }

    // ------------------------------------------------------------ build

    [ContextMenu("Rebuild Room")]
    public void Build()
    {
        if (area == null) area = FindFirstObjectByType<BlockBoardArea>();

        Transform old = transform.Find(RootName);
        if (old != null)
        {
            foreach (MeshFilter mf in old.GetComponentsInChildren<MeshFilter>(true))
                if (mf.sharedMesh != null && mf.sharedMesh.name.StartsWith(MeshPrefix)) DestroySafe(mf.sharedMesh);
            old.name = RootName + "_old";
            DestroySafe(old.gameObject);
        }

        Transform root = new GameObject(RootName).transform;
        root.SetParent(transform, false);
        root.SetPositionAndRotation(Origin.position, Origin.rotation);

        Rect f = FloorRectLocal;
        float h = Mathf.Max(2f, ceilingHeight);
        float t = Mathf.Max(0.02f, wallThickness);
        float w = f.width, d = f.height;
        Vector2 c = f.center;

        Material floorMat = floorMaterial != null ? floorMaterial : FallbackMaterial(new Color(0.78f, 0.76f, 0.72f), MakeTileTexture(256));
        Material wallMat = wallMaterial != null ? wallMaterial : FallbackMaterial(new Color(0.93f, 0.91f, 0.87f), null);
        Material ceilMat = ceilingMaterial != null ? ceilingMaterial : FallbackMaterial(new Color(0.96f, 0.96f, 0.95f), null);

        // Floor: its top face is y = 0 (the board surface level)
        MakeBox(root, "Floor", new Vector3(c.x, -t * 0.5f, c.y), new Vector3(w + 2f * t, t, d + 2f * t), floorMat, floorTileSize);
        // Walls stand on the floor and reach the ceiling
        MakeBox(root, "Wall_Left", new Vector3(f.xMin - t * 0.5f, h * 0.5f, c.y), new Vector3(t, h, d + 2f * t), wallMat, 1f);
        MakeBox(root, "Wall_Right", new Vector3(f.xMax + t * 0.5f, h * 0.5f, c.y), new Vector3(t, h, d + 2f * t), wallMat, 1f);
        MakeBox(root, "Wall_Front", new Vector3(c.x, h * 0.5f, f.yMin - t * 0.5f), new Vector3(w, h, t), wallMat, 1f);
        MakeBox(root, "Wall_Back", new Vector3(c.x, h * 0.5f, f.yMax + t * 0.5f), new Vector3(w, h, t), wallMat, 1f);
        if (buildCeiling)
            MakeBox(root, "Ceiling", new Vector3(c.x, h + t * 0.5f, c.y), new Vector3(w + 2f * t, t, d + 2f * t), ceilMat, 1f);

        builtKey = SizeKey();
        ownColors.Clear();
        targetColors.Clear();
        ApplyStyleColors(true);   // a rebuild during Play keeps the scene colours
#if UNITY_EDITOR
        if (!Application.isPlaying) UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(gameObject.scene);
#endif
    }

    string SizeKey()
    {
        Vector2 b = BoardSize;
        return string.Join("|", new[] {
            b.x.ToString("0.###"), b.y.ToString("0.###"), ceilingHeight.ToString("0.###"),
            frontMargin.ToString("0.###"), sideMargin.ToString("0.###"), backMargin.ToString("0.###"),
            wallThickness.ToString("0.###"), floorTileSize.ToString("0.###"), buildCeiling ? "c" : "-",
            shellCastsShadows ? "s" : "-", wallsAtBoard ? "w" : "-" });
    }

    GameObject MakeBox(Transform parent, string name, Vector3 center, Vector3 size, Material mat, float uvMeters)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = center;
        go.AddComponent<MeshFilter>().sharedMesh = BoxMesh(MeshPrefix + name, size, center, uvMeters);
        var mr = go.AddComponent<MeshRenderer>();
        mr.sharedMaterial = mat;
        mr.shadowCastingMode = shellCastsShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
        var box = go.AddComponent<BoxCollider>();
        box.center = Vector3.zero;
        box.size = size;
        return go;
    }

    /// <summary>
    /// A box mesh whose UVs are in meters / uvMeters, measured in room space (offset = the box center),
    /// so a tile texture keeps the same real size on every face and lines up across boxes.
    /// </summary>
    static Mesh BoxMesh(string name, Vector3 size, Vector3 offset, float uvMeters)
    {
        var verts = new Vector3[24];
        var normals = new Vector3[24];
        var uvs = new Vector2[24];
        var tris = new int[36];
        Vector3 h = size * 0.5f;
        float s = uvMeters > 0f ? 1f / uvMeters : 1f;
        Vector3[] faceNormals = { Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back };

        for (int f = 0; f < 6; f++)
        {
            Vector3 n = faceNormals[f];
            Vector3 v = Mathf.Abs(n.y) > 0.5f ? Vector3.forward : Vector3.up;   // "up" on this face
            Vector3 u = Vector3.Cross(v, -n);                                     // "right" seen from outside
            float hu = Extent(h, u), hv = Extent(h, v);
            Vector3 fc = Vector3.Scale(n, h);
            Vector3[] p = {
                fc - u * hu - v * hv,   // bottom-left
                fc - u * hu + v * hv,   // top-left
                fc + u * hu + v * hv,   // top-right
                fc + u * hu - v * hv,   // bottom-right
            };
            for (int i = 0; i < 4; i++)
            {
                int k = f * 4 + i;
                verts[k] = p[i];
                normals[k] = n;
                Vector3 room = p[i] + offset;
                uvs[k] = new Vector2(Vector3.Dot(room, u), Vector3.Dot(room, v)) * s;
            }
            int b = f * 4, ti = f * 6;   // clockwise seen from outside = front face in Unity
            tris[ti] = b; tris[ti + 1] = b + 1; tris[ti + 2] = b + 2;
            tris[ti + 3] = b; tris[ti + 4] = b + 2; tris[ti + 5] = b + 3;
        }

        var mesh = new Mesh();
        mesh.name = name;
        mesh.vertices = verts;
        mesh.normals = normals;
        mesh.uv = uvs;
        mesh.triangles = tris;
        mesh.RecalculateBounds();
        mesh.RecalculateTangents();
        return mesh;
    }

    static float Extent(Vector3 half, Vector3 axis)
    {
        return Mathf.Abs(half.x * axis.x) + Mathf.Abs(half.y * axis.y) + Mathf.Abs(half.z * axis.z);
    }

    static void DestroySafe(Object o)
    {
        if (Application.isPlaying) Destroy(o);
        else DestroyImmediate(o);
    }

    // ------------------------------------------------------------ materials

    /// <summary>URP Lit, or Standard if the project is not on URP.</summary>
    public static Shader LitShader()
    {
        Shader sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        return sh;
    }

    static Material FallbackMaterial(Color color, Texture2D tex)
    {
        var m = new Material(LitShader());
        m.color = tex != null ? Color.white : color;
        if (tex != null) m.mainTexture = tex;
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", 0.2f);
        return m;
    }

    /// <summary>
    /// One floor tile: light stone-grey with a little mottling and a grout line on two edges
    /// (repeated, that gives a grout line between every pair of tiles).
    /// </summary>
    public static Texture2D MakeTileTexture(int size)
    {
        size = Mathf.Clamp(size, 32, 1024);
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, true);
        tex.name = "FloorTile";
        tex.wrapMode = TextureWrapMode.Repeat;
        tex.filterMode = FilterMode.Trilinear;
        tex.anisoLevel = 8;

        Color stone = new Color(0.80f, 0.78f, 0.74f);
        Color grout = new Color(0.56f, 0.54f, 0.51f);
        int g = Mathf.Max(2, size / 96);
        var rnd = new System.Random(7);
        var px = new Color[size * size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                bool line = x < g || y < g;
                float mottle = (Mathf.PerlinNoise(x * 0.035f, y * 0.035f) - 0.5f) * 0.07f
                             + (Mathf.PerlinNoise(x * 0.15f + 31f, y * 0.15f + 17f) - 0.5f) * 0.03f;
                float grain = ((float)rnd.NextDouble() - 0.5f) * 0.025f;
                Color col = line ? grout : stone;
                float k = line ? grain : mottle + grain;
                px[y * size + x] = new Color(col.r + k, col.g + k, col.b + k, 1f);
            }
        }
        tex.SetPixels(px);
        tex.Apply(true);
        return tex;
    }
}
