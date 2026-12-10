// BlockBoardMouseEditor.cs
// Edit the board with the mouse, as if moving physical blocks (no board or network needed).
//   - left-click an empty cell: place the selected block
//   - drag a block to another cell: move it (drop it off the board to remove it)
//   - click a block (without dragging): select its piece, to give it its own prompt in the panel
//   - right-click a block: remove it
//   - keys 1-8 or the bar at the bottom: choose the block id (9 = unknown block "?")
// Edits go through BlockBoardReceiver.SetBlockLocal, so everything that listens to the receiver
// (spawner, BoardSceneDirector) sees them exactly like real board events.
// The director shows each block (plain block before generation); this script can also draw a thin tile per block (showTiles).

using System.Collections.Generic;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

public class BlockBoardMouseEditor : MonoBehaviour
{
    public BlockBoardReceiver receiver;
    public BlockBoardSpawner spawner;
    public BoardSceneDirector director;
    public Camera cam;
    public bool showTiles = false;
    public bool showLabels = true;

    static readonly string[] Palette = { "R1k", "R2k2", "R3k3", "R4k7", "R10k", "R22k", "R47k", "R100k", "?" };
    int selected;

    readonly Dictionary<int, GameObject> tiles = new Dictionary<int, GameObject>();
    GameObject hover;
    GameObject selection;
    bool hoverValid;
    int hoverRow, hoverCol;
    bool dragging;
    int dragRow, dragCol;
    string dragId;
    Vector2 pressPos;
    bool pressed;
    Rect barRect;

    float CellSize { get { return spawner != null ? spawner.cellSize : 0.6f; } }

    void Awake()
    {
        if (receiver == null) receiver = FindAnyObjectByType<BlockBoardReceiver>();
        if (spawner == null) spawner = FindAnyObjectByType<BlockBoardSpawner>();
        if (director == null) director = FindAnyObjectByType<BoardSceneDirector>();
        if (cam == null) cam = Camera.main;
    }

    void OnEnable()
    {
        if (receiver == null) return;
        receiver.BlockPlaced += Refresh;
        receiver.BlockRemoved += Refresh;
        receiver.UnknownBlock += Refresh;
    }

    void OnDisable()
    {
        if (receiver == null) return;
        receiver.BlockPlaced -= Refresh;
        receiver.BlockRemoved -= Refresh;
        receiver.UnknownBlock -= Refresh;
    }

    void Start()
    {
        hover = GameObject.CreatePrimitive(PrimitiveType.Cube);
        hover.name = "HoverCell";
        Destroy(hover.GetComponent<Collider>());
        hover.GetComponent<Renderer>().sharedMaterial = ShapeProgramBuilder.MaterialFor("#ffffff", "emit");
        hover.transform.SetParent(spawner.BoardSpace, false);
        hover.SetActive(false);
        for (int r = 0; r < spawner.Rows; r++)
            for (int c = 0; c < spawner.Cols; c++)
                UpdateTile(r, c);
    }

    void Refresh(BlockEvent e) { UpdateTile(e.row, e.col); }

    void UpdateTile(int row, int col)
    {
        int key = row * 100 + col;
        GameObject t;
        if (tiles.TryGetValue(key, out t)) { if (t != null) Destroy(t); tiles.Remove(key); }
        string id = receiver.GetBlock(row, col);
        if (!showTiles || string.IsNullOrEmpty(id) || spawner == null) return;
        t = GameObject.CreatePrimitive(PrimitiveType.Cube);
        t.name = "Tile_" + BoardCoordinates.CellLabel(row, col) + "_" + id;
        Destroy(t.GetComponent<Collider>());
        t.transform.SetParent(spawner.BoardSpace, false);
        float s = CellSize;
        t.transform.localScale = new Vector3(s * 0.92f, s * 0.02f, s * 0.92f);
        t.transform.localPosition = BoardCoordinates.CellCenterLocal(row, col, s, s * 0.01f);
        t.GetComponent<Renderer>().sharedMaterial = ShapeProgramBuilder.MaterialFor(BoardBlockIds.ColorHex(id), "matte");
        tiles[key] = t;
    }

    // ------------------------------------------------------------ input

    void Update()
    {
        if (receiver == null || spawner == null || cam == null) return;

        Vector2 mouse;
        bool down, up, rightDown;
        if (!ReadMouse(out mouse, out down, out up, out rightDown)) return;
        ReadKeys();

        bool overUi = (director != null && director.IsOverPanel(mouse)) || OverBar(mouse);
        int row = -1, col = -1;
        hoverValid = !overUi && MouseCell(mouse, out row, out col);
        if (hoverValid) { hoverRow = row; hoverCol = col; }

        if (hover != null)
        {
            hover.SetActive(hoverValid);
            if (hoverValid)
            {
                float s = CellSize;
                hover.transform.localScale = new Vector3(s * 0.98f, s * 0.004f, s * 0.98f);
                hover.transform.localPosition = BoardCoordinates.CellCenterLocal(hoverRow, hoverCol, s, s * 0.002f);
            }
        }

        if (down && !overUi)
        {
            pressed = true;
            pressPos = mouse;
            if (hoverValid && !string.IsNullOrEmpty(receiver.GetBlock(hoverRow, hoverCol)))
            {
                dragging = true;
                dragRow = hoverRow; dragCol = hoverCol;
                dragId = receiver.GetBlock(hoverRow, hoverCol);
            }
        }

        if (up && pressed)
        {
            pressed = false;
            if (dragging)
            {
                dragging = false;
                if (!hoverValid && !overUi) receiver.SetBlockLocal(dragRow, dragCol, "");              // dropped off the board
                else if (hoverValid && (hoverRow != dragRow || hoverCol != dragCol))
                {
                    receiver.SetBlockLocal(dragRow, dragCol, "");
                    receiver.SetBlockLocal(hoverRow, hoverCol, dragId);
                }
                else if (hoverValid && (mouse - pressPos).magnitude < 8f && director != null)
                {
                    director.Select(hoverRow, hoverCol);                                                    // a click on a piece selects it
                }
            }
            else if (hoverValid && (mouse - pressPos).magnitude < 8f && string.IsNullOrEmpty(receiver.GetBlock(hoverRow, hoverCol)))
            {
                receiver.SetBlockLocal(hoverRow, hoverCol, Palette[selected]);
            }
            else if (!hoverValid && !overUi && (mouse - pressPos).magnitude < 8f && director != null)
            {
                director.Select(-1, -1);                                                                     // click beside the board: deselect
            }
        }

        // highlight the selected piece's cell
        int sr, sc;
        bool hasSel = director != null && director.HasSelection(out sr, out sc);
        if (selection == null && spawner != null)
        {
            selection = GameObject.CreatePrimitive(PrimitiveType.Cube);
            selection.name = "SelectedCell";
            Destroy(selection.GetComponent<Collider>());
            selection.GetComponent<Renderer>().sharedMaterial = ShapeProgramBuilder.MaterialFor("#ffcc33", "emit");
            selection.transform.SetParent(spawner.BoardSpace, false);
        }
        if (selection != null)
        {
            selection.SetActive(hasSel);
            if (hasSel)
            {
                director.HasSelection(out sr, out sc);
                float s = CellSize, pulse = 1f + 0.02f * Mathf.Sin(Time.time * 6f);
                selection.transform.localScale = new Vector3(s * 1.02f * pulse, s * 0.006f, s * 1.02f * pulse);
                selection.transform.localPosition = BoardCoordinates.CellCenterLocal(sr, sc, s, s * 0.003f);
            }
        }

        if (rightDown && hoverValid && !overUi && !string.IsNullOrEmpty(receiver.GetBlock(hoverRow, hoverCol)))
            receiver.SetBlockLocal(hoverRow, hoverCol, "");
    }

    bool MouseCell(Vector2 mouse, out int row, out int col)
    {
        row = col = -1;
        Ray ray = cam.ScreenPointToRay(mouse);
        Transform space = spawner.BoardSpace;
        var plane = new Plane(space.up, space.position);
        float dist;
        if (!plane.Raycast(ray, out dist)) return false;
        return spawner.TryWorldToCell(ray.GetPoint(dist), out row, out col);
    }

    bool ReadMouse(out Vector2 pos, out bool down, out bool up, out bool rightDown)
    {
#if ENABLE_INPUT_SYSTEM
        var m = Mouse.current;
        if (m == null) { pos = Vector2.zero; down = up = rightDown = false; return false; }
        pos = m.position.ReadValue();
        down = m.leftButton.wasPressedThisFrame;
        up = m.leftButton.wasReleasedThisFrame;
        rightDown = m.rightButton.wasPressedThisFrame;
        return true;
#else
        pos = Input.mousePosition;
        down = Input.GetMouseButtonDown(0);
        up = Input.GetMouseButtonUp(0);
        rightDown = Input.GetMouseButtonDown(1);
        return true;
#endif
    }

    void ReadKeys()
    {
        if (GUIUtility.keyboardControl != 0) return;   // typing in the prompt field
#if ENABLE_INPUT_SYSTEM
        var kb = Keyboard.current;
        if (kb == null) return;
        Key[] keys = { Key.Digit1, Key.Digit2, Key.Digit3, Key.Digit4, Key.Digit5, Key.Digit6, Key.Digit7, Key.Digit8, Key.Digit9 };
        for (int i = 0; i < keys.Length; i++) if (kb[keys[i]].wasPressedThisFrame) selected = i;
#else
        for (int i = 0; i < 9; i++) if (Input.GetKeyDown(KeyCode.Alpha1 + i)) selected = i;
#endif
    }

    bool OverBar(Vector2 screen)
    {
        float s = director != null ? director.UiScale : 1f;
        return barRect.Contains(new Vector2(screen.x / s, (Screen.height - screen.y) / s));
    }

    // ------------------------------------------------------------ overlay

    void OnGUI()
    {
        if (ScreenUi.Hidden) return;   // U: all on-screen UI off
        float s = director != null ? director.UiScale : Mathf.Clamp(Screen.height / 820f, 1f, 2.5f);
        GUI.matrix = Matrix4x4.Scale(new Vector3(s, s, 1f));
        float w = Screen.width / s, h = Screen.height / s;

        // block id labels over the tiles
        if (showLabels && cam != null && spawner != null)
        {
            var style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontSize = 11, richText = true };
            for (int r = 0; r < spawner.Rows; r++)
                for (int c = 0; c < spawner.Cols; c++)
                {
                    string id = receiver.GetBlock(r, c);
                    if (string.IsNullOrEmpty(id)) continue;
                    Vector3 sp = cam.WorldToScreenPoint(spawner.CellToWorld(r, c) - spawner.BoardSpace.forward * (CellSize * 0.38f));
                    if (sp.z <= 0f) continue;
                    var rect = new Rect(sp.x / s - 70, (Screen.height - sp.y) / s - 9, 140, 18);
                    string what = director != null ? director.LabelAt(r, c) : "";
                    GUI.Label(rect, "<color=#ffffff><b>" + id + "</b>" + (string.IsNullOrEmpty(what) || what == "plain block" ? "" : "  <size=9>" + what + "</size>") + "</color>", style);
                }
        }

        // palette bar
        float bw = 74f, bh = 40f;
        barRect = new Rect((w - Palette.Length * bw) * 0.5f, h - bh - 10f, Palette.Length * bw, bh);
        var btn = new GUIStyle(GUI.skin.button) { fontSize = 10, richText = true, wordWrap = true };
        for (int i = 0; i < Palette.Length; i++)
        {
            string id = Palette[i];
            string label = BoardBlockIds.Role(id);
            if (label.Length > 14) label = label.Substring(0, 13) + "…";
            string text = (i == selected ? "<b>" : "") + (i + 1) + " " + id + "\n" + label + (i == selected ? "</b>" : "");
            var rect = new Rect(barRect.x + i * bw, barRect.y, bw - 2f, bh);
            Color old = GUI.backgroundColor;
            GUI.backgroundColor = i == selected ? Color.Lerp(ShapeProgramBuilder.ParseColor(BoardBlockIds.ColorHex(id), Color.white), Color.white, 0.3f) : Color.white;
            if (GUI.Button(rect, text, btn)) selected = i;
            GUI.backgroundColor = old;
        }
        GUI.Label(new Rect(barRect.x, barRect.y - 18f, barRect.width, 18f),
            "<size=10>Click empty cell: place · click block: select · drag: move · drop off the board or right-click: remove</size>",
            new GUIStyle(GUI.skin.label) { richText = true, alignment = TextAnchor.MiddleCenter });

        // block being dragged
        if (dragging)
        {
            Vector2 m = Event.current.mousePosition;
            GUI.Label(new Rect(m.x + 12, m.y - 6, 140, 20), "<b>" + dragId + "</b> from " + BoardCoordinates.CellLabel(dragRow, dragCol),
                new GUIStyle(GUI.skin.box) { richText = true });
        }
        GUI.matrix = Matrix4x4.identity;
    }

}
