// BlockRotator.cs
// Turn the object you stand next to with a DualSense (desktop FPS scene).
// When the player comes close to an object on the board (within Show Distance of its cell centre, and roughly in
// front of the camera), a small panel appears next to the object:
//
//   [Square]    Turn left   (counterclockwise seen from above, while held)
//   [Circle]    Turn right  (clockwise, while held)
//   [Triangle]  Reset       (back to 0 degrees)
//
// The object turns at Turn Speed while the button is held and stops when it is released.
// BlockBoardSpawner keeps the angle for that block (SetYaw / Turn): it stays when the object is generated again
// for a new prompt, and it moves with the block when the block is moved to another cell.
// Square = buttonWest, Circle = buttonEast, Triangle = buttonNorth in the Input System (X, B, Y on an Xbox pad).
// FirstPersonController adds this component by itself (autoAddBlockRotator).

using System.Collections.Generic;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

public class BlockRotator : MonoBehaviour
{
    [Tooltip("Empty = the first BlockBoardSpawner in the scene")]
    public BlockBoardSpawner spawner;
    [Tooltip("Empty = the first BlockBoardReceiver in the scene")]
    public BlockBoardReceiver receiver;
    [Tooltip("The player's camera. Empty = Camera.main")]
    public Camera viewer;

    [Header("When the panel shows")]
    [Tooltip("Horizontal distance from the camera to the cell centre (m)")]
    public float showDistance = 2.2f;
    [Tooltip("How far to the side of where you look the object may be (degrees)")]
    public float viewAngle = 55f;
    [Tooltip("Only AI-generated objects (not the placeholder cubes)")]
    public bool onlyGeneratedObjects = false;

    [Header("Turning")]
    [Tooltip("Degrees per second while Square or Circle is held")]
    public float turnSpeed = 90f;
    [Tooltip("Degrees per second when Triangle turns the object back to 0")]
    public float resetSpeed = 360f;

    int selRow = -1, selCol = -1;
    GameObject selObject;
    float panelAlpha;
    readonly HashSet<int> resetting = new HashSet<int>();   // cells turning back to 0 (row * 100 + col)

    Texture2D squareIcon, circleIcon, triangleIcon, panelBg;
    GUIStyle titleStyle, rowStyle;

    static readonly Color SquareColor = new Color(0.93f, 0.55f, 0.78f);   // DualSense button colours
    static readonly Color CircleColor = new Color(1.00f, 0.40f, 0.40f);
    static readonly Color TriangleColor = new Color(0.30f, 0.82f, 0.68f);

    /// <summary>Cell of the object the panel is for, or (-1, -1).</summary>
    public Vector2Int Selected { get { return new Vector2Int(selCol, selRow); } }

    void Start()
    {
        if (spawner == null) spawner = FindFirstObjectByType<BlockBoardSpawner>();
        if (receiver == null) receiver = FindFirstObjectByType<BlockBoardReceiver>();
        if (spawner == null || receiver == null)
            Debug.LogWarning("[BlockRotator] No BlockBoardSpawner / BlockBoardReceiver in the scene: turning objects is off.");
    }

    void OnDestroy()
    {
        if (squareIcon != null) Destroy(squareIcon);
        if (circleIcon != null) Destroy(circleIcon);
        if (triangleIcon != null) Destroy(triangleIcon);
        if (panelBg != null) Destroy(panelBg);
    }

    Camera View { get { return viewer != null ? viewer : Camera.main; } }

    void Update()
    {
        if (spawner == null || receiver == null) return;
        Select();
        panelAlpha = Mathf.MoveTowards(panelAlpha, selObject != null ? 1f : 0f, Time.unscaledDeltaTime * 6f);
        if (selObject != null && !PromptBar.IsTyping) ReadButtons();
        AnimateResets();
    }

    // ------------------------------------------------------------ which object

    void Select()
    {
        Camera cam = View;
        if (cam == null) { Deselect(); return; }
        Vector3 eye = cam.transform.position;
        Vector3 fwd = cam.transform.forward;
        fwd.y = 0f;
        if (fwd.sqrMagnitude < 1e-4f) fwd = cam.transform.up;
        fwd.y = 0f;
        fwd.Normalize();

        int bestRow = -1, bestCol = -1;
        GameObject best = null;
        float bestScore = float.MaxValue;
        foreach (var e in receiver.GetAllBlocks())
        {
            GameObject go = spawner.GetSpawned(e.row, e.col);
            if (go == null || (onlyGeneratedObjects && go.GetComponent<GeneratedObjectInfo>() == null)) continue;
            Vector3 to = spawner.CellToWorld(e.row, e.col) - eye;
            to.y = 0f;
            float dist = to.magnitude;
            bool current = e.row == selRow && e.col == selCol;
            float maxDist = showDistance + (current ? 0.3f : 0f);    // a little stickier once shown
            float maxAngle = viewAngle + (current ? 10f : 0f);
            if (dist > maxDist) continue;
            float angle = dist < 0.05f ? 0f : Vector3.Angle(fwd, to);
            if (angle > maxAngle) continue;
            float score = dist + angle * 0.01f;
            if (score < bestScore) { bestScore = score; best = go; bestRow = e.row; bestCol = e.col; }
        }
        if (best == null) { Deselect(); return; }
        selRow = bestRow;
        selCol = bestCol;
        selObject = best;
    }

    void Deselect()
    {
        selRow = selCol = -1;
        selObject = null;
    }

    // ------------------------------------------------------------ buttons

    void ReadButtons()
    {
#if ENABLE_INPUT_SYSTEM
        Gamepad g = Gamepad.current;
        if (g == null) return;
        int key = selRow * 100 + selCol;
        if (g.buttonNorth.wasPressedThisFrame) resetting.Add(key);          // Triangle: back to 0
        int dir = (g.buttonEast.isPressed ? 1 : 0) - (g.buttonWest.isPressed ? 1 : 0);   // Circle: clockwise, Square: counter
        if (dir != 0)
        {
            resetting.Remove(key);                                          // turning by hand stops a reset
            spawner.Turn(selRow, selCol, dir * turnSpeed * Time.unscaledDeltaTime);
        }
#endif
    }

    /// <summary>Turns the selected object back to 0 degrees (what Triangle does).</summary>
    public void ResetSelected()
    {
        if (selRow >= 0) resetting.Add(selRow * 100 + selCol);
    }

    void AnimateResets()
    {
        if (resetting.Count == 0) return;
        var done = new List<int>();
        foreach (int key in resetting)
        {
            int row = key / 100, col = key % 100;
            if (spawner.GetSpawned(row, col) == null) { done.Add(key); continue; }   // the block was lifted
            float yaw = Mathf.MoveTowardsAngle(spawner.GetYaw(row, col), 0f, resetSpeed * Time.unscaledDeltaTime);
            spawner.SetYaw(row, col, yaw);
            if (Mathf.Abs(Mathf.DeltaAngle(yaw, 0f)) < 0.01f)
            {
                spawner.SetYaw(row, col, 0f);
                done.Add(key);
            }
        }
        foreach (int k in done) resetting.Remove(k);
    }

    // ------------------------------------------------------------ panel

    void OnGUI()
    {
        if (panelAlpha <= 0.01f || selObject == null || ScreenUi.Hidden) return;   // ScreenUi.Hidden: U
        Camera cam = View;
        if (cam == null) return;
        SetupStyles();

        // anchor: beside the object (to the right as seen from the camera), a bit below its top
        Bounds b;
        if (!WorldBounds(selObject, out b)) b = new Bounds(spawner.CellToWorld(selRow, selCol) + Vector3.up * 0.5f, Vector3.one);
        Vector3 right = cam.transform.right;
        right.y = 0f;
        right.Normalize();
        float radius = Mathf.Max(b.extents.x, b.extents.z);
        float y = Mathf.Clamp(b.min.y + b.size.y * 0.7f, 0.6f, 1.8f);
        Vector3 anchor = new Vector3(b.center.x, y, b.center.z) + right * (radius + 0.15f);
        Vector3 sp = cam.WorldToScreenPoint(anchor);
        if (sp.z <= 0f) return;

        const float w = 200f, h = 124f;
        float x = Mathf.Clamp(sp.x + 8f, 8f, Screen.width - w - 8f);
        float top = Mathf.Clamp(Screen.height - sp.y - h * 0.5f, 8f, Screen.height - h - 8f);
        Color old = GUI.color;
        GUI.color = new Color(1f, 1f, 1f, panelAlpha);
        GUI.DrawTexture(new Rect(x, top, w, h), panelBg);

        var info = selObject.GetComponent<GeneratedObjectInfo>();
        string name = info != null && !string.IsNullOrEmpty(info.label) ? info.label : spawner.BlockIdAt(selRow, selCol);
        GUI.Label(new Rect(x + 10f, top + 6f, w - 20f, 20f), name, titleStyle);
        Row(x + 10f, top + 32f, squareIcon, "Turn left");
        Row(x + 10f, top + 62f, circleIcon, "Turn right");
        Row(x + 10f, top + 92f, triangleIcon, "Reset");
        GUI.color = old;
    }

    void Row(float x, float y, Texture2D icon, string text)
    {
        GUI.DrawTexture(new Rect(x, y, 24f, 24f), icon);
        GUI.Label(new Rect(x + 32f, y + 2f, 180f, 22f), text, rowStyle);
    }

    static bool WorldBounds(GameObject go, out Bounds b)
    {
        b = new Bounds();
        bool any = false;
        foreach (Renderer r in go.GetComponentsInChildren<Renderer>())
        {
            if (!any) { b = r.bounds; any = true; }
            else b.Encapsulate(r.bounds);
        }
        return any;
    }

    void SetupStyles()
    {
        if (titleStyle != null) return;
        titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 15, fontStyle = FontStyle.Bold, richText = true };
        titleStyle.normal.textColor = Color.white;
        rowStyle = new GUIStyle(GUI.skin.label) { fontSize = 15 };
        rowStyle.normal.textColor = new Color(0.95f, 0.95f, 0.95f);
        panelBg = new Texture2D(1, 1);
        panelBg.SetPixel(0, 0, new Color(0.45f, 0.45f, 0.48f, 0.38f));   // light see-through gray
        panelBg.Apply();
        squareIcon = MakeIcon(0, SquareColor);
        circleIcon = MakeIcon(1, CircleColor);
        triangleIcon = MakeIcon(2, TriangleColor);
    }

    /// <summary>A 48 px button icon (0 square, 1 circle, 2 triangle outline) on a dark disc, like the DualSense face buttons.</summary>
    static Texture2D MakeIcon(int shapeKind, Color color)
    {
        const int n = 48;
        var tex = new Texture2D(n, n, TextureFormat.RGBA32, false);
        tex.filterMode = FilterMode.Bilinear;
        var px = new Color[n * n];
        float c = (n - 1) * 0.5f;
        for (int yy = 0; yy < n; yy++)
            for (int xx = 0; xx < n; xx++)
            {
                float dx = xx - c, dy = yy - c;
                float r = Mathf.Sqrt(dx * dx + dy * dy);
                float disc = Mathf.Clamp01(c - r + 0.5f);                       // dark round button
                float shape;
                if (shapeKind == 1)
                    shape = Mathf.Clamp01(1.6f - Mathf.Abs(r - n * 0.24f));       // ring
                else if (shapeKind == 2)
                    shape = Mathf.Clamp01(1.6f - Mathf.Abs(TriangleDistance(dx, dy + n * 0.06f, n * 0.25f)));
                else
                {
                    float d = Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dy));
                    shape = Mathf.Clamp01(1.6f - Mathf.Abs(d - n * 0.2f));        // square outline
                }
                Color bg = new Color(0.15f, 0.15f, 0.17f, disc);
                px[yy * n + xx] = Color.Lerp(bg, new Color(color.r, color.g, color.b, disc), shape);
            }
        tex.SetPixels(px);
        tex.Apply();
        return tex;
    }

    /// <summary>Signed distance (pixels) to an upward equilateral triangle centred at 0 with circumradius r
    /// (texture y goes up, so the tip is at +y).</summary>
    static float TriangleDistance(float x, float y, float r)
    {
        // the three edge lines of the triangle; inside = all negative; distance = the largest
        float d = -y - r * 0.5f;                                         // bottom edge
        float s = 0.8660254f, c = 0.5f;                                  // sin 60, cos 60
        d = Mathf.Max(d, s * x + c * y - r * 0.5f);                      // right edge
        d = Mathf.Max(d, -s * x + c * y - r * 0.5f);                     // left edge
        return d;
    }
}
