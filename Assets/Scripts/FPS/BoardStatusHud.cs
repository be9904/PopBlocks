// BoardStatusHud.cs
// Small panel at the top-left of the Game view for the desktop scene: is the board connected,
// the last few block events, and the controls. It shows only in debug mode (L, see DebugMode); F1 hides or shows it there.
// The Console log itself comes from BlockBoardReceiver (Log Events, Log Raw Messages).
// If no board message arrives within hintAfterSeconds, a checklist is printed to the Console once.
// L turns debug mode on and off: the detailed BoardDebugWindow (added by itself when the scene has none:
// autoAddDebugWindow), this panel, the floor grid and labels, and the server address in the prompt bar (see DebugMode).

using System.Collections.Generic;
using System.Text;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.DualShock;
#endif

public class BoardStatusHud : MonoBehaviour
{
    [Tooltip("Empty = the BlockBoardReceiver on this GameObject, then the first one in the scene")]
    public BlockBoardReceiver receiver;

    public bool show = true;

    [Tooltip("How many recent events the panel lists")]
    public int maxLines = 6;

    [Tooltip("Print a checklist to the Console if no board message arrives within this many seconds (0 = never)")]
    public float hintAfterSeconds = 10f;

    [Tooltip("List the keyboard / gamepad controls under the status")]
    public bool showControls = true;

    [Tooltip("Empty = the first FirstPersonController in the scene (for the jump / L3 settings shown)")]
    public FirstPersonController player;

    [Tooltip("Add BoardDebugWindow (L key) when the scene has none")]
    public bool autoAddDebugWindow = true;

    [Tooltip("Add PromptBar (Enter key) when the scene has none")]
    public bool autoAddPromptBar = true;

    [Tooltip("Add VirtualBoardPanel (T key: place blocks without the physical board) when the scene has none")]
    public bool autoAddVirtualBoard = true;
    [Tooltip("Add the visitors (CrowdSimulation: NavMesh of the free floor and 7 people walking) when the scene has none")]
    public bool autoAddCrowd = true;

    readonly List<string> lines = new List<string>();
    BlockBoardSpawner spawner;
    readonly StringBuilder sb = new StringBuilder();
    bool everConnected;
    bool hinted;
    float startTime;
    GUIStyle style;

    void OnEnable()
    {
        if (receiver == null) receiver = GetComponent<BlockBoardReceiver>();
        if (receiver == null) receiver = FindFirstObjectByType<BlockBoardReceiver>();
        if (player == null) player = FindFirstObjectByType<FirstPersonController>();
        if (autoAddDebugWindow && FindFirstObjectByType<BoardDebugWindow>() == null)
            gameObject.AddComponent<BoardDebugWindow>();
        if (autoAddPromptBar && FindFirstObjectByType<PromptBar>() == null)
            gameObject.AddComponent<PromptBar>();
        if (autoAddVirtualBoard && FindFirstObjectByType<VirtualBoardPanel>() == null)
            gameObject.AddComponent<VirtualBoardPanel>();
        if (autoAddCrowd && FindFirstObjectByType<CrowdSimulation>() == null)
            gameObject.AddComponent<CrowdSimulation>();
        startTime = Time.unscaledTime;
        if (receiver == null) return;
        receiver.BlockPlaced += OnPlaced;
        receiver.BlockRemoved += OnRemoved;
        receiver.UnknownBlock += OnUnknown;
        receiver.ConnectionChanged += OnConnection;
    }

    void OnDisable()
    {
        if (receiver == null) return;
        receiver.BlockPlaced -= OnPlaced;
        receiver.BlockRemoved -= OnRemoved;
        receiver.UnknownBlock -= OnUnknown;
        receiver.ConnectionChanged -= OnConnection;
    }

    void OnPlaced(BlockEvent e) { Add("placed  " + e.cell + "  " + e.id + Mv(e.mv)); }
    void OnRemoved(BlockEvent e) { Add("removed " + e.cell + "  " + e.id); }
    void OnUnknown(BlockEvent e) { Add("unknown " + e.cell + Mv(e.mv) + "  (not in the BLOCKS table)"); }

    void OnConnection(bool connected)
    {
        if (connected) everConnected = true;
        Add(connected ? "board connected" : "board disconnected");
    }

    static string Mv(int mv) { return mv >= 0 ? "  " + mv + " mV" : ""; }

    void Add(string s)
    {
        lines.Add(Time.time.ToString("0.0") + "s  " + s);
        while (lines.Count > Mathf.Max(1, maxLines)) lines.RemoveAt(0);
    }

    void Update()
    {
#if ENABLE_INPUT_SYSTEM
        if (!PromptBar.IsTyping && Keyboard.current != null && Keyboard.current.f1Key.wasPressedThisFrame) show = !show;
#else
        if (Input.GetKeyDown(KeyCode.F1)) show = !show;
#endif
        if (!hinted && hintAfterSeconds > 0f && receiver != null && receiver.useNetwork && !everConnected
            && Time.unscaledTime - startTime > hintAfterSeconds)
        {
            hinted = true;
            Debug.LogWarning("[BlockBoard] No message from the board after " + hintAfterSeconds + " s. Check:\n" +
                "1) The ESP32 serial monitor shows 'Wi-Fi 연결됨' with an IP address.\n" +
                "2) This PC is on the same Wi-Fi / hotspot as the ESP32.\n" +
                "3) Windows Firewall allows Unity Editor on Private and Public networks.\n" +
                "4) udp_monitor.py or another Unity window is not using UDP port " + receiver.listenPort + ".\n" +
                "5) Still nothing: put the ESP32 IP in BlockBoard > Block Board Receiver > Esp Address.");
        }
    }

    void AppendControls()
    {
        bool jump = player == null || player.enableJump;
        if (player != null && player.keyboardMouseControls)
        {
            sb.Append("\n\nClick: capture mouse   Esc: release");
            sb.Append("\nWASD: walk   Shift (hold): run").Append(jump ? "   Space: jump" : "")
              .Append("   Mouse: look   Backspace: back to start");
        }
        else sb.Append("\n\nMovement: gamepad only (Keyboard Mouse Controls is off)");
#if ENABLE_INPUT_SYSTEM
        Gamepad gp = Gamepad.current;
        if (gp != null)
        {
            bool ps = gp is DualShockGamepad;
            bool l3Toggle = player == null || player.l3RunToggle;
            sb.Append("\nGamepad: ").Append(gp.displayName)
              .Append("\n  L-stick: walk   L3 ").Append(l3Toggle ? "(click)" : "(hold)").Append(": run")
              .Append(jump ? (ps ? "   X: jump" : "   A: jump") : "")
              .Append("   R-stick: look   ").Append(ps ? "Create" : "View").Append(": back to start");
            sb.Append(ps ? "   Touchpad: panel   Options: debug mode" : "   Menu: debug mode");
            sb.Append(ps ? "\n  Near an object: hold Square / Circle to turn it, Triangle: back to 0"
                         : "\n  Near an object: hold X / B to turn it, Y: back to 0");
        }
#endif
    }

    void OnGUI()
    {
        if (!show || !DebugMode.On || ScreenUi.Hidden) return;   // only in debug mode (L); F1 hides it there too; U all UI
        if (style == null)
        {
            style = new GUIStyle(GUI.skin.box);
            style.alignment = TextAnchor.UpperLeft;
            style.fontSize = 14;
            style.richText = true;
            style.wordWrap = true;
            style.padding = new RectOffset(10, 10, 8, 8);
            style.normal.textColor = Color.white;
        }

        sb.Length = 0;
        if (receiver == null) sb.Append("<color=#ff8080>No BlockBoardReceiver in the scene</color>");
        else if (!receiver.useNetwork) sb.Append("<color=#ffd060>Network off</color> (replay or mouse input)");
        else if (receiver.IsConnected)
            sb.Append("<color=#80ff80>Board connected</color>  ").Append(receiver.BoardId).Append("  ").Append(receiver.LastSender);
        else sb.Append("<color=#ffd060>Waiting for the board</color> on UDP ").Append(receiver.listenPort);

        if (receiver != null) sb.Append("\nBlocks on the board: ").Append(receiver.GetAllBlocks().Count);
        if (spawner == null) spawner = FindFirstObjectByType<BlockBoardSpawner>();
        if (spawner != null && spawner.SceneRegistered)
        {
            if (spawner.FloatingCount > 0) sb.Append("   lifted (floating): ").Append(spawner.FloatingCount);
            List<string> extra = spawner.NotShownBlocks();
            if (extra.Count > 0)
                sb.Append("\n<color=#ffd060>Not in this scene (shows nothing):</color> ").Append(string.Join(", ", extra.ToArray()));
        }
        foreach (string l in lines) sb.Append('\n').Append(l);
        if (showControls) AppendControls();
        sb.Append("\nEnter: prompt   F1: hide this panel   L: debug mode (panels, floor grid, server address)   O: SSAO on/off   I: stronger lights on/off   T: virtual board   P: visitors on/off   -/+: visitor count   U: all UI on/off");

        var content = new GUIContent(sb.ToString());
        const float width = 420f;
        float height = style.CalcHeight(content, width);
        GUI.Box(new Rect(10f, 10f, width, height), content, style);
    }
}
