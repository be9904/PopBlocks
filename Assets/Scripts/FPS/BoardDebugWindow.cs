// BoardDebugWindow.cs
// Board signal debug panel for the desktop scene, pinned to the top-right corner of the Game view.
// L on the keyboard (or Options on a DualSense) turns debug mode on and off (DebugMode): this panel, the floor grid
// and cell labels, the status panel (top left) and the server address in the prompt bar. Every toggle is logged to the Console
// ([Debug] debug mode on / off), so you can tell whether the key reaches Unity.
// It answers "is the board's signal arriving?" and shows what the board reports:
//
//   Status   CONNECTED  board1  from 172.20.10.3:49152
//   Packets  1234 total   1.0 per s   last 0.2 s ago
//   Listen   UDP 5005   ESP address: auto
//   Gamepad  DualSense Wireless Controller (DualSenseGamepadHID)
//            L +0.00 +0.98   R +0.00 +0.00   last report 0.01 s ago   buttons: Cross
//
//   [   31.4 s] + placed   R5C4  R22k      889 mV  (table 873, diff +16)
//   [   35.0 s] - removed  R5C4  R22k
//
//          C1      C2      C3      C4
//   R6  +-------+-------+-------+-------+
//       |   .   |   .   |   .   |   .   |
//   ...                                       (R6 at the top, R1 at the bottom:
//   R1  | R6k8  |   .   | R100k |   .   |      the board as seen from the entrance)
//   -> 7 blocks
//
// The board sends its full state once a second, so "Packets" keeps counting up while the link works,
// even when no block moves. If it stays at 0, the board's messages do not reach this PC.
// "table" and "diff" compare the measured voltage with blockTable, a copy of the firmware BLOCKS table.
// Press Esc to free the mouse to click its buttons.

using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.LowLevel;
#endif

public class BoardDebugWindow : MonoBehaviour
{
    [Serializable]
    public class BlockRef
    {
        public string id;
        public int mv;
        public BlockRef() { }
        public BlockRef(string id, int mv) { this.id = id; this.mv = mv; }
    }

    [Tooltip("Empty = the BlockBoardReceiver on this GameObject, then the first one in the scene")]
    public BlockBoardReceiver receiver;

    [Tooltip("Debug mode on when Play starts: this window, the status panel, the floor grid and labels, the server address in the prompt bar. " +
             "L (or Options on a DualSense) toggles it during Play")]
    public bool show = false;

    [Tooltip("How many recent events the window lists")]
    public int maxEvents = 8;

    [Tooltip("Copy of the BLOCKS table in the ESP32 firmware (id and expected mV), for the 'table / diff' numbers. Keep it in sync with the firmware")]
    public List<BlockRef> blockTable = new List<BlockRef>
    {
        new BlockRef("R3k3", 2101), new BlockRef("R4k7", 1878), new BlockRef("R6k8", 1647), new BlockRef("R10k", 1387),
        new BlockRef("R15k", 1113), new BlockRef("R22k", 873), new BlockRef("R47k", 495), new BlockRef("R100k", 259),
    };

    const float PanelWidth = 600f;
    const float RecentSeconds = 1.5f;

    static readonly Color EmptyFill = new Color(1f, 1f, 1f, 0.03f);
    static readonly Color BlockFill = new Color(0.20f, 0.45f, 0.85f, 0.45f);
    static readonly Color UnknownFill = new Color(0.65f, 0.25f, 0.85f, 0.50f);
    static readonly Color RecentFill = new Color(0.95f, 0.75f, 0.10f, 0.55f);
    static readonly Color GridLine = new Color(0.80f, 0.80f, 0.80f, 0.90f);

    readonly List<string> events = new List<string>();
    readonly Dictionary<int, int> cellMv = new Dictionary<int, int>();         // cell → last measured mV
    readonly Dictionary<int, float> cellChanged = new Dictionary<int, float>(); // cell → time of the last change
    readonly StringBuilder sb = new StringBuilder();
    int rateCount;
    float rateTime;
    float rate;
    GUIStyle mono, dim, dimWrap, header, cell, panel;
    Texture2D panelBg;
    float lastToggleTime = -10f;
    bool imguiKeyDown;

    static BoardDebugWindow active;   // only one panel acts, even if the component was added twice

    void OnEnable()
    {
        if (active != null && active != this)
        {
            Debug.LogWarning("[BoardDebug] A second BoardDebugWindow on '" + name + "' was turned off; '" + active.name + "' is used.");
            enabled = false;
            return;
        }
        active = this;
        if (receiver == null) receiver = GetComponent<BlockBoardReceiver>();
        if (receiver == null) receiver = FindFirstObjectByType<BlockBoardReceiver>();
        if (receiver == null) return;
        receiver.BlockPlaced += OnPlaced;
        receiver.BlockRemoved += OnRemoved;
        receiver.UnknownBlock += OnUnknown;
        receiver.ConnectionChanged += OnConnection;
    }

    void OnDisable()
    {
        ScreenUi.Clear(this);
        if (active == this) active = null;
        if (receiver == null) return;
        receiver.BlockPlaced -= OnPlaced;
        receiver.BlockRemoved -= OnRemoved;
        receiver.UnknownBlock -= OnUnknown;
        receiver.ConnectionChanged -= OnConnection;
    }

    void Start()
    {
        if (active == this) DebugMode.Set(show, "start");
    }

    void Update()
    {
#if ENABLE_INPUT_SYSTEM
        Keyboard k = Keyboard.current;
        Gamepad g = Gamepad.current;
        if (!PromptBar.IsTyping && k != null && k.lKey.wasPressedThisFrame) Toggle("L key");
        if (g != null && g.startButton.wasPressedThisFrame) Toggle("Options button");
#else
        if (!PromptBar.IsTyping && Input.GetKeyDown(KeyCode.L)) Toggle("L key");
#endif
        // packets per second, measured over the last second
        float now = Time.unscaledTime;
        if (receiver != null && now - rateTime >= 1f)
        {
            rate = (receiver.MessageCount - rateCount) / (now - rateTime);
            rateCount = receiver.MessageCount;
            rateTime = now;
        }
    }

    /// <summary>Turns debug mode on or off. One key press can be seen twice (Input System and IMGUI); the second is ignored.</summary>
    public void Toggle(string source)
    {
        float now = Time.unscaledTime;
        if (now - lastToggleTime < 0.15f) return;
        lastToggleTime = now;
        DebugMode.Toggle(source);
        show = DebugMode.On;   // visible in the Inspector
    }

    void OnDestroy()
    {
        if (panelBg != null) Destroy(panelBg);
    }

    // ------------------------------------------------------------ events

    void OnPlaced(BlockEvent e)
    {
        Mark(e);
        string line = Stamp() + " + placed   " + e.cell.PadRight(5) + " " + (e.id ?? "").PadRight(6) + MvText(e.mv);
        int expected;
        if (e.mv >= 0 && TryTable(e.id, out expected))
            line += "  (table " + expected + ", diff " + Signed(e.mv - expected) + ")";
        AddEvent(line);
    }

    void OnRemoved(BlockEvent e)
    {
        int key = Key(e.row, e.col);
        cellMv.Remove(key);
        cellChanged[key] = Time.unscaledTime;
        AddEvent(Stamp() + " - removed  " + e.cell.PadRight(5) + " " + e.id);
    }

    void OnUnknown(BlockEvent e)
    {
        Mark(e);
        string line = Stamp() + " ? unknown  " + e.cell.PadRight(5) + " " + "?".PadRight(6) + MvText(e.mv);
        BlockRef near = e.mv >= 0 ? Nearest(e.mv) : null;
        if (near != null) line += "  (nearest " + near.id + " " + near.mv + ", diff " + Signed(e.mv - near.mv) + ")";
        AddEvent(line);
    }

    void OnConnection(bool connected)
    {
        AddEvent(Stamp() + (connected ? " board connected" : " board disconnected (no message for " + receiver.timeoutSeconds + " s)"));
    }

    void Mark(BlockEvent e)
    {
        int key = Key(e.row, e.col);
        if (e.mv >= 0) cellMv[key] = e.mv;
        else cellMv.Remove(key);   // learned from a "state" message, which carries no voltage
        cellChanged[key] = Time.unscaledTime;
    }

    void AddEvent(string line)
    {
        events.Add(line);
        while (events.Count > Mathf.Max(1, maxEvents)) events.RemoveAt(0);
    }

    static int Key(int row, int col) { return row * 100 + col; }
    static string Stamp() { return "[" + Time.unscaledTime.ToString("0.0").PadLeft(7) + " s]"; }
    static string MvText(int mv) { return mv >= 0 ? (mv + " mV").PadLeft(9) : ""; }
    static string Signed(int v) { return v > 0 ? "+" + v : v.ToString(); }

    bool TryTable(string id, out int mv)
    {
        foreach (BlockRef b in blockTable)
            if (b != null && b.id == id) { mv = b.mv; return true; }
        mv = 0;
        return false;
    }

    BlockRef Nearest(int mv)
    {
        BlockRef best = null;
        foreach (BlockRef b in blockTable)
            if (b != null && (best == null || Math.Abs(b.mv - mv) < Math.Abs(best.mv - mv))) best = b;
        return best;
    }

    // ------------------------------------------------------------ drawing

    void OnGUI()
    {
        // Second way to catch L: IMGUI key events (in case the Input System misses the key).
        Event ev = Event.current;
        if (ev != null && ev.keyCode == KeyCode.L && !PromptBar.IsTyping)
        {
            if (ev.type == EventType.KeyDown && !imguiKeyDown) { imguiKeyDown = true; Toggle("L key"); }
            else if (ev.type == EventType.KeyUp) imguiKeyDown = false;
        }

        if (!DebugMode.On || ScreenUi.Hidden)   // ScreenUi.Hidden: U (all UI off; debug mode stays on)
        {
            ScreenUi.Clear(this);
            return;
        }
        SetupStyles();

        // Pinned to the top-right corner of the Game view
        float w = Mathf.Min(PanelWidth, Screen.width);
        float x = Screen.width - w;
        GUILayout.BeginArea(new Rect(x, 0f, w, Screen.height));
        GUILayout.BeginVertical(panel, GUILayout.Width(w));
        DrawContents(w);
        GUILayout.EndVertical();
        if (Event.current.type == EventType.Repaint)
        {
            Rect r = GUILayoutUtility.GetLastRect();
            ScreenUi.Set(this, new Rect(x + r.x, r.y, r.width, r.height));   // clicks here stay on the panel
        }
        GUILayout.EndArea();
    }

    void DrawContents(float width)
    {
        GUILayout.Label("<b>BOARD DEBUG</b>    L: hide    Esc: free the mouse to use the buttons", dim);

        if (receiver == null)
        {
            GUILayout.Label("No BlockBoardReceiver in the scene.", mono);
            return;
        }

        GUILayout.Label(StatusText(), mono);
        string pad = GamepadText();
        if (pad.Length > 0) GUILayout.Label(pad, mono);
        GUILayout.Space(6f);

        if (events.Count == 0) GUILayout.Label("(no block events yet)", dim);
        foreach (string e in events) GUILayout.Label(e, mono);
        GUILayout.Space(8f);

        DrawGrid(width - panel.padding.left - panel.padding.right);
        GUILayout.Space(4f);
        int n = receiver.GetAllBlocks().Count;
        GUILayout.Label("-> " + n + (n == 1 ? " block" : " blocks"), mono);

        string raw = receiver.LastMessageJson;
        if (!string.IsNullOrEmpty(raw))
        {
            if (raw.Length > 200) raw = raw.Substring(0, 200) + " ...";
            GUILayout.Label("last JSON: " + raw, dimWrap);
        }

        GUILayout.BeginHorizontal();
        bool wasEnabled = GUI.enabled;
        GUI.enabled = wasEnabled && receiver.useNetwork;
        if (GUILayout.Button("Request state now")) receiver.RequestSync();
        GUI.enabled = wasEnabled;
        receiver.logRawMessages = GUILayout.Toggle(receiver.logRawMessages, " Raw JSON to Console");
        if (GUILayout.Button("Clear events")) events.Clear();
        GUILayout.EndHorizontal();
    }

    string StatusText()
    {
        sb.Length = 0;
        float ago = receiver.LastMessageTime >= 0f ? Time.unscaledTime - receiver.LastMessageTime : -1f;

        sb.Append("Status   ");
        if (receiver.IsConnected)
            sb.Append("<color=#7CFC7C><b>CONNECTED</b></color>  ")
              .Append(string.IsNullOrEmpty(receiver.BoardId) ? "(no hello yet)" : receiver.BoardId)
              .Append("  from ").Append(receiver.LastSender);
        else if (ago < 0f) sb.Append("<color=#FFD24D><b>WAITING</b></color>  no message yet");
        else sb.Append("<color=#FF7070><b>LOST</b></color>  last message ").Append(ago.ToString("0.0")).Append(" s ago");

        sb.Append("\nPackets  ").Append(receiver.MessageCount).Append(" total   ")
          .Append(rate.ToString("0.0")).Append(" per s");
        if (ago >= 0f) sb.Append("   last ").Append(ago.ToString("0.0")).Append(" s ago");

        sb.Append("\nListen   ");
        if (receiver.useNetwork)
            sb.Append("UDP ").Append(receiver.listenPort).Append("   ESP address: ")
              .Append(string.IsNullOrEmpty(receiver.espAddress) ? "auto" : receiver.espAddress);
        else sb.Append("network off (replay or mouse input)");
        return sb.ToString();
    }

    // Live values of the gamepad in use: shows whether its input reaches Unity at all.
    string GamepadText()
    {
#if ENABLE_INPUT_SYSTEM
        Gamepad gp = Gamepad.current;
        if (gp == null) return "Gamepad  none connected";
        sb.Length = 0;
        sb.Append("Gamepad  ").Append(gp.displayName).Append("  (").Append(gp.layout)
          .Append(gp.enabled ? ")" : ", <color=#FF7070>DISABLED</color>)");
        Vector2 l = gp.leftStick.ReadValue(), r = gp.rightStick.ReadValue();
        sb.Append("\n         L ").Append(Axis(l.x)).Append(' ').Append(Axis(l.y))
          .Append("   R ").Append(Axis(r.x)).Append(' ').Append(Axis(r.y)).Append("   last report ");
        if (gp.lastUpdateTime > 0.0)
        {
            double ago = InputState.currentTime - gp.lastUpdateTime;
            sb.Append(ago < 1.0 ? "<color=#7CFC7C>" : "<color=#FFD24D>").Append(ago.ToString("0.00")).Append(" s ago</color>");
        }
        else sb.Append("<color=#FF7070>never</color>");
        sb.Append("\n         buttons: ");
        int n = 0;
        ButtonControl[] buttons = {
            gp.buttonSouth, gp.buttonEast, gp.buttonWest, gp.buttonNorth, gp.leftShoulder, gp.rightShoulder,
            gp.leftTrigger, gp.rightTrigger, gp.leftStickButton, gp.rightStickButton, gp.startButton, gp.selectButton,
            gp.dpad.up, gp.dpad.down, gp.dpad.left, gp.dpad.right };
        for (int i = 0; i < buttons.Length; i++)
            if (buttons[i] != null && buttons[i].isPressed) { sb.Append(n++ > 0 ? " " : "").Append(ButtonNames[i]); }
        if (n == 0) sb.Append("-");
        return sb.ToString();
#else
        return "";
#endif
    }

    static readonly string[] ButtonNames = {
        "Cross", "Circle", "Square", "Triangle", "L1", "R1", "L2", "R2", "L3", "R3", "Options", "Create",
        "Up", "Down", "Left", "Right" };

    static string Axis(float v) { return v.ToString("+0.00;-0.00;+0.00"); }

    void DrawGrid(float width)
    {
        int rows = receiver.Rows > 0 ? receiver.Rows : 6;
        int cols = receiver.Cols > 0 ? receiver.Cols : 4;
        const float labelW = 44f, headerH = 22f, cellH = 40f;
        float cellW = Mathf.Floor((width - labelW - 4f) / cols);
        Rect area = GUILayoutUtility.GetRect(labelW + cellW * cols + 2f, headerH + cellH * rows + 2f);
        float x0 = area.x + labelW, y0 = area.y + headerH;
        float now = Time.unscaledTime;

        for (int c = 0; c < cols; c++)
            GUI.Label(new Rect(x0 + c * cellW, area.y, cellW, headerH), "C" + (c + 1), header);

        for (int i = 0; i < rows; i++)
        {
            int r = rows - 1 - i;   // R6 at the top, R1 at the bottom
            float y = y0 + i * cellH;
            GUI.Label(new Rect(area.x, y, labelW, cellH), "R" + (r + 1), header);
            for (int c = 0; c < cols; c++)
            {
                Rect cr = new Rect(x0 + c * cellW, y, cellW, cellH);
                string blockId = receiver.GetBlock(r, c) ?? "";
                int key = Key(r, c);
                float changedAt;
                bool recent = cellChanged.TryGetValue(key, out changedAt) && now - changedAt < RecentSeconds;
                Fill(cr, recent ? RecentFill : blockId == "?" ? UnknownFill : blockId != "" ? BlockFill : EmptyFill);

                string text;
                if (blockId == "") text = "<color=#808080>.</color>";
                else
                {
                    text = "<b>" + blockId + "</b>";
                    int mv;
                    if (cellMv.TryGetValue(key, out mv)) text += "\n<size=11><color=#C8C8C8>" + mv + " mV</color></size>";
                }
                GUI.Label(cr, text, cell);
            }
        }

        // grid borders
        for (int c = 0; c <= cols; c++) Fill(new Rect(x0 + c * cellW, y0, 1f, cellH * rows + 1f), GridLine);
        for (int i = 0; i <= rows; i++) Fill(new Rect(x0, y0 + i * cellH, cellW * cols + 1f, 1f), GridLine);
    }

    static void Fill(Rect r, Color c)
    {
        Color old = GUI.color;
        GUI.color = c;
        GUI.DrawTexture(r, Texture2D.whiteTexture);
        GUI.color = old;
    }

    void SetupStyles()
    {
        if (mono != null) return;
        Font font = null;
        try { font = Font.CreateDynamicFontFromOSFont(new[] { "Consolas", "Cascadia Mono", "Courier New", "Menlo", "DejaVu Sans Mono" }, 14); }
        catch (Exception) { font = null; }

        mono = new GUIStyle(GUI.skin.label);
        mono.richText = true;
        mono.wordWrap = false;
        mono.fontSize = 14;
        if (font != null) mono.font = font;
        mono.normal.textColor = new Color(0.93f, 0.93f, 0.93f);

        dim = new GUIStyle(mono);
        dim.normal.textColor = new Color(0.62f, 0.62f, 0.62f);
        dimWrap = new GUIStyle(dim);
        dimWrap.wordWrap = true;
        dimWrap.fontSize = 12;

        header = new GUIStyle(mono);
        header.alignment = TextAnchor.MiddleCenter;
        header.fontStyle = FontStyle.Bold;

        cell = new GUIStyle(mono);
        cell.alignment = TextAnchor.MiddleCenter;

        panelBg = new Texture2D(1, 1, TextureFormat.RGBA32, false);
        panelBg.SetPixel(0, 0, new Color(0.05f, 0.06f, 0.08f, 0.82f));
        panelBg.Apply();
        panel = new GUIStyle(GUI.skin.box);
        panel.normal.background = panelBg;
        panel.border = new RectOffset(0, 0, 0, 0);
        panel.margin = new RectOffset(0, 0, 0, 0);
        panel.padding = new RectOffset(12, 12, 8, 10);
    }
}
