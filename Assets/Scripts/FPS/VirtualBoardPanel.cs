// VirtualBoardPanel.cs
// T shows / hides a small top-down board at the bottom left of the Game view, to place blocks without the physical
// board (tests). Seen from the entrance: R6 (back wall) at the top, R1 (entrance) at the bottom, C1 (left wall) left.
//  - Pick a block type in the buttons under the grid (or keys 1-9 while the board is shown).
//  - Click an empty cell: put that block down.
//  - Click a block: lift it ("in hand"; after a prompt its object floats). Click an empty cell to put it down there
//    (its object moves there and settles), or its own cell to put it back. Right-click: put the block in hand aside.
//  - Right-click a block on the board: take it off (not in hand).
//  - Clear board: takes every block off.
// Edits go through BlockBoardReceiver.SetBlockLocal, so the spawner, GenerationClient and everything else get the
// same events as from the real board (a prompt then registers these blocks as the scene's blocks, and so on).
// With the real board connected, its next state message replaces these edits.
// BoardStatusHud adds this component by itself (autoAddVirtualBoard).

using System.Collections.Generic;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

public class VirtualBoardPanel : MonoBehaviour
{
    [Tooltip("Empty = the first BlockBoardReceiver in the scene")]
    public BlockBoardReceiver receiver;
    [Tooltip("Empty = the first BlockBoardSpawner in the scene (for the scene-block status line)")]
    public BlockBoardSpawner spawner;
    [Tooltip("Show the virtual board when Play starts")]
    public bool show = false;
    [Tooltip("Block types in the buttons. Empty = the ids in GenerationClient > Roles, else R1k ... R100k")]
    public List<string> blockIds = new List<string>();

    static readonly string[] DefaultIds = { "R1k", "R2k2", "R3k3", "R4k7", "R10k", "R22k", "R47k", "R100k" };

    int selected;
    string handId;
    int handRow = -1, handCol = -1;
    string hint;
    float hintUntil;
    GUIStyle box, cellStyle, small, title;
    float styleScale;

    /// <summary>True while the virtual board is on screen.</summary>
    public bool Shown { get { return show; } }

    void Start()
    {
        if (receiver == null) receiver = FindFirstObjectByType<BlockBoardReceiver>();
        if (spawner == null) spawner = FindFirstObjectByType<BlockBoardSpawner>();
        if (blockIds.Count == 0)
        {
            var gen = FindFirstObjectByType<GenerationClient>();
            if (gen != null && gen.roles != null)
                foreach (var r in gen.roles)
                    if (r != null && !string.IsNullOrEmpty(r.id) && !blockIds.Contains(r.id)) blockIds.Add(r.id);
            if (blockIds.Count == 0) blockIds.AddRange(DefaultIds);
        }
    }

    void OnDisable()
    {
        ScreenUi.Clear(this);
    }

    void Update()
    {
        if (PromptBar.IsTyping) return;
#if ENABLE_INPUT_SYSTEM
        Keyboard k = Keyboard.current;
        if (k == null) return;
        if (k.tKey.wasPressedThisFrame) Toggle();
        if (!show) return;
        for (int i = 0; i < 9 && i < blockIds.Count; i++)
            if (k[(Key)((int)Key.Digit1 + i)].wasPressedThisFrame) selected = i;
#else
        if (Input.GetKeyDown(KeyCode.T)) Toggle();
        if (!show) return;
        for (int i = 0; i < 9 && i < blockIds.Count; i++)
            if (Input.GetKeyDown(KeyCode.Alpha1 + i)) selected = i;
#endif
    }

    /// <summary>Shows or hides the virtual board (T).</summary>
    public void Toggle()
    {
        show = !show;
        if (!show) ScreenUi.Clear(this);
        else if (Cursor.lockState == CursorLockMode.Locked)   // the board needs the mouse
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
        Debug.Log("[VirtualBoard] " + (show ? "shown: click cells to place blocks (T hides it)" : "hidden"));
    }

    // ------------------------------------------------------------ editing

    void OnCell(int row, int col, string id, int button)
    {
        if (receiver == null) return;
        string cell = BlockBoardReceiver.CellName(row, col);
        if (button == 1)   // right-click: take the block off, or put the one in hand aside
        {
            if (id != null) { receiver.SetBlockLocal(row, col, ""); Say(cell + " " + id + " taken off"); }
            else if (handId != null) { Say(handId + " put aside"); handId = null; }
            return;
        }
        if (id != null)
        {
            if (handId != null) { Say(cell + " is taken: put " + handId + " on an empty cell"); return; }
            receiver.SetBlockLocal(row, col, "");       // lift: the object floats (after a prompt)
            handId = id;
            handRow = row;
            handCol = col;
            Say("lifted " + id + " from " + cell);
            return;
        }
        if (handId != null)
        {
            receiver.SetBlockLocal(row, col, handId);   // put down: the floating object moves here
            Say(handId + (row == handRow && col == handCol ? " put back on " : " moved to ") + cell);
            handId = null;
            return;
        }
        if (blockIds.Count == 0) return;
        string newId = blockIds[Mathf.Clamp(selected, 0, blockIds.Count - 1)];
        receiver.SetBlockLocal(row, col, newId);
        Say(newId + " put on " + cell);
    }

    void ClearBoard()
    {
        if (receiver == null) return;
        foreach (var e in receiver.GetAllBlocks()) receiver.SetBlockLocal(e.row, e.col, "");
        handId = null;
        Say("board cleared");
    }

    void Say(string text)
    {
        hint = text;
        hintUntil = Time.unscaledTime + 3f;
        Debug.Log("[VirtualBoard] " + text);
    }

    // ------------------------------------------------------------ drawing

    void OnGUI()
    {
        if (!show || receiver == null || ScreenUi.Hidden) return;   // ScreenUi.Hidden: U (all UI off)
        float s = Mathf.Max(1f, Screen.height / 1080f);
        MakeStyles(s);
        int rows = receiver.Rows > 0 ? receiver.Rows : 6, cols = receiver.Cols > 0 ? receiver.Cols : 4;
        float pad = 10f * s, cell = 46f * s, gap = 3f * s, line = 20f * s, wall = 6f * s;
        int perRow = 4;
        int paletteRows = Mathf.CeilToInt(blockIds.Count / (float)perRow);
        float gridW = cols * cell + (cols - 1) * gap, gridH = rows * cell + (rows - 1) * gap;
        float w = Mathf.Max(gridW + wall + 2f * pad, 300f * s);
        float h = pad + line * 2f + gridH + line + paletteRows * (30f * s + gap) + 30f * s + line * 3f + pad;
        var panel = new Rect(10f * s, Screen.height - h - 10f * s, w, h);
        ScreenUi.Set(this, panel);
        GUI.Box(panel, GUIContent.none, box);

        float x = panel.x + pad, y = panel.y + pad;
        GUI.Label(new Rect(x, y, w - 2f * pad, line), "Virtual board (T)", title);
        y += line;
        GUI.Label(new Rect(x, y, w - 2f * pad, line), "back wall (R" + rows + ")", small);
        y += line;

        var blocks = new Dictionary<int, string>();
        foreach (var e in receiver.GetAllBlocks()) blocks[e.row * 100 + e.col] = string.IsNullOrEmpty(e.id) ? "?" : e.id;
        float gx = x + wall;
        Color oldBg = GUI.backgroundColor;
        GUI.backgroundColor = new Color(0.6f, 0.6f, 0.62f, 1f);
        GUI.Box(new Rect(x, y, wall * 0.6f, gridH), GUIContent.none);   // the left wall, behind C1
        for (int i = 0; i < rows; i++)
        {
            int r = rows - 1 - i;   // back row at the top
            for (int c = 0; c < cols; c++)
            {
                var rect = new Rect(gx + c * (cell + gap), y + i * (cell + gap), cell, cell);
                string id;
                bool has = blocks.TryGetValue(r * 100 + c, out id);
                bool fromHere = handId != null && r == handRow && c == handCol && !has;
                GUI.backgroundColor = has ? ColorFor(id) : fromHere ? new Color(1f, 1f, 1f, 0.55f) : new Color(1f, 1f, 1f, 0.22f);
                string text = has ? id : fromHere ? "(" + handId + ")" : BlockBoardReceiver.CellName(r, c);
                if (GUI.Button(rect, text, cellStyle)) OnCell(r, c, has ? id : null, Event.current.button);
            }
        }
        GUI.backgroundColor = oldBg;
        y += gridH;
        GUI.Label(new Rect(x, y, w - 2f * pad, line), "entrance (R1)   C1 = left wall", small);
        y += line;

        for (int i = 0; i < blockIds.Count; i++)
        {
            int pr = i / perRow, pc = i % perRow;
            float bw = (w - 2f * pad - (perRow - 1) * gap) / perRow;
            var rect = new Rect(x + pc * (bw + gap), y + pr * (30f * s + gap), bw, 30f * s);
            GUI.backgroundColor = i == selected ? ColorFor(blockIds[i]) : new Color(1f, 1f, 1f, 0.35f);
            if (GUI.Button(rect, (i < 9 ? (i + 1) + " " : "") + blockIds[i], cellStyle)) selected = i;
        }
        GUI.backgroundColor = oldBg;
        y += paletteRows * (30f * s + gap);
        if (GUI.Button(new Rect(x, y, 120f * s, 26f * s), "Clear board", cellStyle)) ClearBoard();
        y += 30f * s;

        string status = handId != null
            ? "In hand: " + handId + ". Click an empty cell to put it down, right-click to put it aside"
            : "Click a cell: put " + (blockIds.Count > 0 ? blockIds[Mathf.Clamp(selected, 0, blockIds.Count - 1)] : "-") +
              ". Click a block: lift it. Right-click a block: take it off";
        GUI.Label(new Rect(x, y, w - 2f * pad, line * 2f), status, small);
        y += line * 2f;
        string scene = "";
        if (spawner != null && spawner.SceneRegistered)
        {
            scene = "Scene blocks set by the last prompt";
            if (spawner.FloatingCount > 0) scene += ", floating: " + spawner.FloatingCount;
            var extra = spawner.NotShownBlocks();
            if (extra.Count > 0) scene += ", not in scene: " + string.Join(", ", extra.ToArray());
        }
        if (receiver.IsConnected) scene = (scene.Length > 0 ? scene + ". " : "") + "Board connected: its next state replaces these edits";
        if (hint != null && Time.unscaledTime < hintUntil) scene = hint;
        GUI.Label(new Rect(x, y, w - 2f * pad, line), scene, small);
    }

    void MakeStyles(float s)
    {
        if (box != null && Mathf.Approximately(styleScale, s)) return;
        styleScale = s;
        box = new GUIStyle(GUI.skin.box);
        cellStyle = new GUIStyle(GUI.skin.button) { fontSize = Mathf.RoundToInt(12 * s), wordWrap = true };
        cellStyle.normal.textColor = Color.white;
        small = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(12 * s), wordWrap = true };
        small.normal.textColor = new Color(0.92f, 0.92f, 0.95f);
        title = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(15 * s), fontStyle = FontStyle.Bold };
        title.normal.textColor = Color.white;
        var bg = new Texture2D(1, 1);
        bg.SetPixel(0, 0, new Color(0.45f, 0.45f, 0.48f, 0.55f));   // translucent gray, like the turn panel
        bg.Apply();
        box.normal.background = bg;
    }

    // same colours as the spawner's placeholder cubes
    static Color ColorFor(string id)
    {
        if (id == "?") return Color.gray;
        int h = 0;
        foreach (char ch in id) h = h * 31 + ch;
        return Color.HSVToRGB((Mathf.Abs(h) % 360) / 360f, 0.6f, 0.9f);
    }
}
