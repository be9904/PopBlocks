// PromptBar.cs
// Prompt input for the desktop FPS scene: type what the pop-up space should be while the game runs.
//
//   Enter, or a click on the bar   open it and put the text cursor in the field
//                                  (the player stops: keyboard, mouse and gamepad do not move it; the mouse is free)
//   Enter   generate (or the Generate button);  Esc  close without generating
// Esc in the game frees the mouse; then click the bar at the bottom to type.
//
// A prompt goes to BlockBoardReceiver.SubmitPrompt, so every listener gets it (PromptReceived).
// GenerationClient listens there and asks python/genserver/genserver.py for one object per block type
// on the board (all 8 types when the board is empty); finished objects replace the cubes on their cells.
// The bar also shows the generation progress, also while it is closed. Normal mode shows three lines:
//   Input: <prompt>   /   Generating 2 / 8 ready   /   Enter or click to type a prompt
// Debug mode (L) shows the details instead (mode, message id, the object being made, the server's last message).
// Prompts queue up: a new prompt waits until the one before it is done (PromptQueuePanel at the bottom right shows
// the queue and the saved scenes; PromptBar adds it, see autoAddQueuePanel). With 3 prompts waiting or generating
// (GenerationClient > Max Queue) the queue is full: the bar says so and Enter does not send (the text stays in the
// field) until a prompt ends or is cancelled.
//
// If the scene has no GenerationClient, one is added with the pop-up roles of the final 8 blocks,
// layout mode (FLUX photo of the space from the board layout + TRELLIS on the GPU server) and a 2.8 m height limit.
// Where the prompt goes: the TRELLIS / TRELLIS.2 buttons in the open bar pick Generation Client > Trellis Server Url
// or Trellis 2 Server Url (default 127.0.0.1:64123 and :64122, two SSH tunnel ports) for the next prompts, and show
// whether that server answers and really runs that engine. Prompts already in the queue keep their server.
// Generation Client > Server Url is the address in use (the one place for any other address).
// With an SSH tunnel: http://127.0.0.1:<the tunnel's local port>, e.g. ssh -N -L 64123:<container IP>:8765 user@server.
// The "server" field in the bar (shown in debug mode, L) edits the same value during Play (Play-mode changes are not
// kept by Unity). The mode buttons offer layout and mock; other modes can be set in GenerationClient > Mode.
// Scene without these components: menu PopBlocks > Add Prompt Bar to Open Scene, then save the scene.
// Objects arrive as .glb (with genserver --no-fbx; glTFast imports them, saved in Assets/Generated/Runs/<prompt + layout>/)
// or as .fbx when the server converts them (Editor only).
//
// U hides / shows all on-screen UI (ScreenUi.Hidden: this bar, the queue, the panels). Enter for a prompt shows it again.
// While the bar is open IsTyping is true; the player, the L / F1 / U keys and other shortcuts ignore the keyboard.
// The Console shows each step: GenerationClient prints what is sent and what the server answers
// ([Generation] server: genserver got the prompt ...), this bar adds [Prompt] object ready / job finished.
// To check the link without an API key, start the server with --mock.

using System.Collections.Generic;
using System.Text;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

public class PromptBar : MonoBehaviour
{
    /// <summary>True while the prompt bar is open (keyboard belongs to the text field).</summary>
    public static bool IsTyping { get; private set; }

    [Tooltip("Empty = the first BlockBoardReceiver in the scene")]
    public BlockBoardReceiver receiver;
    [Tooltip("Empty = the first GenerationClient in the scene; added if there is none")]
    public GenerationClient client;
    [Tooltip("Empty = the first FirstPersonController in the scene (stopped while typing)")]
    public FirstPersonController player;

    [Tooltip("Text in the field when the bar opens the first time")]
    public string prompt = "";
    [Tooltip("Add a GenerationClient (final 8 pop-up roles, photoreal) when the scene has none")]
    public bool autoAddGenerationClient = true;
    [Tooltip("Tallest object the AI may make (m), for an added GenerationClient")]
    public float maxHeight = 2.8f;
    [Tooltip("Add the prompt queue / saved scenes panel (bottom right) when the scene has none")]
    public bool autoAddQueuePanel = true;

    const string FieldName = "PopBlocksPromptField";
    const string ServerFieldName = "PopBlocksServerField";
    // Modes in the toolbar (the other modes still work from GenerationClient > Mode in the Inspector)
    static readonly GenerationClient.Mode[] Modes = { GenerationClient.Mode.layout, GenerationClient.Mode.mock };
    static readonly string[] ModeNames = { "layout", "mock" };
    static readonly string[] EngineNames = { "TRELLIS", "TRELLIS.2" };
    const float GenerateWidth = 110f;

    bool open;
    bool focusPending;
    bool generateClicked;
    bool openRequested;   // a click on the closed bar; opened in the next Update (not in the middle of a GUI pass)
    float openedAt;
    readonly List<string> history = new List<string>();
    readonly StringBuilder sb = new StringBuilder();
    GUIStyle field, label, small, panel, hint, smallField;
    float refusedAt = -10f;   // Enter pressed while the queue was full
    Texture2D panelBg;
    Font font;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { IsTyping = false; }   // in case Play stopped while typing

    void Awake()
    {
        if (receiver == null) receiver = FindFirstObjectByType<BlockBoardReceiver>();
        if (player == null) player = FindFirstObjectByType<FirstPersonController>();
        if (client == null) client = FindFirstObjectByType<GenerationClient>();
        if (client == null && autoAddGenerationClient)
        {
            client = gameObject.AddComponent<GenerationClient>();
            client.receiver = receiver;
            client.spawner = FindFirstObjectByType<BlockBoardSpawner>();
            client.mode = GenerationClient.Mode.layout;
            client.maxHeight = maxHeight;
            client.roles = PopupRoles();
        }
        if (client != null && autoAddQueuePanel && FindFirstObjectByType<PromptQueuePanel>() == null)
            gameObject.AddComponent<PromptQueuePanel>();
        if (client != null) Debug.Log("[Prompt] generation server: " + client.ServerBaseUrl +
                                      "  (Inspector: Generation Client > Server Url)");
    }


    /// <summary>What the final 8 blocks stand for in the pop-up store (hints for the AI).</summary>
    public static List<GenerationClient.BlockRole> PopupRoles()
    {
        return new List<GenerationClient.BlockRole>
        {
            new GenerationClient.BlockRole("R6k8", "counter"),
            new GenerationClient.BlockRole("R15k", "plant"),
            new GenerationClient.BlockRole("R3k3", "lamp"),
            new GenerationClient.BlockRole("R4k7", "shelf"),
            new GenerationClient.BlockRole("R10k", "display figure"),
            new GenerationClient.BlockRole("R22k", "display table"),
            new GenerationClient.BlockRole("R47k", "seating"),
            new GenerationClient.BlockRole("R100k", "photo spot"),
        };
    }

    void OnEnable()
    {
        if (client == null) return;
        client.ObjectReady += OnObjectReady;
        client.Finished += OnFinished;
    }

    void OnDisable()
    {
        if (open) Close(false);
        ScreenUi.Clear(this);
        if (client == null) return;
        client.ObjectReady -= OnObjectReady;
        client.Finished -= OnFinished;
    }

    // ---- Console log of the results (sending and the server's answers are logged by GenerationClient)
    void OnObjectReady(string id, GameObject template)
    {
        var made = template != null ? template.GetComponent<GeneratedObjectInfo>() : null;
        Debug.Log("[Prompt] object ready: " + id + (made != null ? "  (message " + made.messageId + ", " + made.file + ")" : ""));
    }
    void OnFinished(string jobId) { Debug.Log("[Prompt] job " + jobId + " finished: " + client.Status); }

    void OnDestroy()
    {
        if (panelBg != null) Destroy(panelBg);
    }

    void Update()
    {
        if (openRequested)
        {
            openRequested = false;
            Open();
        }
        if (open)
        {
            // keep the mouse free and the player still while typing, whatever else tries to capture it
            if (Cursor.lockState != CursorLockMode.None) Cursor.lockState = CursorLockMode.None;
            if (!Cursor.visible) Cursor.visible = true;
            if (player != null && player.InputEnabled) player.InputEnabled = false;
            return;
        }
#if ENABLE_INPUT_SYSTEM
        Keyboard k = Keyboard.current;
        if (k != null && (k.enterKey.wasPressedThisFrame || k.numpadEnterKey.wasPressedThisFrame)) Open();
        else if (k != null && k.uKey.wasPressedThisFrame) ScreenUi.ToggleHidden();   // U: all on-screen UI off / on
#else
        if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) Open();
        else if (Input.GetKeyDown(KeyCode.U)) ScreenUi.ToggleHidden();
#endif
    }

    // ------------------------------------------------------------ open / close / submit

    public void Open()
    {
        if (open) return;
        ScreenUi.SetHidden(false);   // typing a prompt into a hidden bar would be blind
        open = true;
        IsTyping = true;
        focusPending = true;
        openedAt = Time.unscaledTime;
        if (player != null) player.InputEnabled = false;
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
#if ENABLE_INPUT_SYSTEM
        if (Keyboard.current != null) Keyboard.current.SetIMEEnabled(true);   // Korean and other IME input in the field
#endif
        if (client != null)   // is each server there, and which engine does it run (shown next to the buttons)
        {
            client.CheckServerEngine(client.trellisServerUrl, false);
            client.CheckServerEngine(client.trellis2ServerUrl, false);
        }
    }

    public void Close(bool submit)
    {
        if (!open) return;
        if (client != null) client.serverUrl = GenerationClient.NormalizeUrl(client.serverUrl);
        if (submit && QueueFull() && (prompt ?? "").Trim().Length > 0)
        {
            Debug.LogWarning("[Prompt] not sent, the queue is full (" + client.ActiveCount + " / " + client.maxQueue +
                             "): " + prompt.Trim());
            refusedAt = Time.unscaledTime;
            focusPending = true;
            return;   // stays open with the text, to send when a place is free
        }
        if (submit) Submit(prompt);
        open = false;
        IsTyping = false;
        GUIUtility.keyboardControl = 0;
        if (player != null)
        {
            player.InputEnabled = true;
            player.SetCursorLocked(true);
        }
    }

    bool QueueFull() { return client != null && client.QueueFull; }

    /// <summary>Sends a prompt as if it was typed in the bar (not when the queue is full).</summary>
    public void Submit(string text)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) return;
        if (QueueFull())
        {
            Debug.LogWarning("[Prompt] not sent, the queue is full: " + text);
            return;
        }
        history.Add(text);
        if (history.Count > 5) history.RemoveAt(0);
        Debug.Log("[Prompt] " + text);

        if (client != null) client.serverUrl = GenerationClient.NormalizeUrl(client.serverUrl);
        bool handledByClient = client != null && client.generateOnPrompt && receiver != null;
        if (receiver != null) receiver.SubmitPrompt(text, "user");
        if (!handledByClient && client != null) client.Generate(text);
        if (client == null) Debug.LogWarning("[Prompt] No GenerationClient in the scene, so nothing is generated.");
    }

    // ------------------------------------------------------------ drawing

    void OnGUI()
    {
        if (ScreenUi.Hidden) return;   // U
        SetupStyles();
        float w = Mathf.Min(900f, Screen.width - 40f);
        float x = (Screen.width - w) * 0.5f;
        float right = Screen.width - 20f - PromptQueuePanel.ReservedWidth;   // keep clear of the queue panel
        if (x + w > right)
        {
            x = Mathf.Max(20f, right - w);
            w = Mathf.Max(200f, right - x);
        }

        Event ev = Event.current;
        if (!open)
        {
            string text;
            if (DebugMode.On)
            {
                string closedStatus = StatusLine();
                text = (closedStatus.Length > 0 ? closedStatus + "\n" : "") + (QueueFull() ? FullLine() + "\n" : "") +
                       "<b>Enter</b> or <b>click here</b>: type a prompt   (Esc frees the mouse)";
            }
            else text = SimpleStatus() + (QueueFull() ? FullLine() : "<b>Enter</b> or <b>click</b> to type a prompt");
            var content = new GUIContent(text);
            float h = hint.CalcHeight(content, w);
            Rect hintRect = new Rect(x, Screen.height - h - 16f, w, h);
            ScreenUi.Set(this, hintRect);
            if (ev.type == EventType.MouseDown && ev.button == 0 && hintRect.Contains(ev.mousePosition) && !CursorIsLocked())
            {
                ev.Use();
                openRequested = true;
                return;
            }
            GUI.Box(hintRect, content, hint);
            return;
        }

        // keys first, before the text field uses them. The prompt field wraps (a text area), so Enter must never reach
        // it: both its key event and its new-line character are used up here.
        Event e = ev;
        if (e.type == EventType.KeyDown)
        {
            bool enterKey = e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter;
            if (enterKey || e.character == '\n' || e.character == '\r')
            {
                e.Use();
                if (enterKey && Time.unscaledTime - openedAt > 0.2f)
                {
                    if (GUI.GetNameOfFocusedControl() == ServerFieldName) focusPending = true;   // done with the address
                    else
                    {
                        Close(true);
                        return;
                    }
                }
            }
            if (e.keyCode == KeyCode.Escape)
            {
                e.Use();
                Close(false);
                return;
            }
        }

        GUILayout.BeginArea(new Rect(x, 0f, w, Screen.height - 16f));
        GUILayout.FlexibleSpace();
        GUILayout.BeginVertical(panel);

        GUILayout.Label("<b>Prompt</b>   describe the pop-up space, e.g. \"cozy book cafe with warm wood and plants\"" +
                        "      Enter: generate   Esc: cancel", small);
        if (QueueFull())
            GUILayout.Label(FullLine() + (Time.unscaledTime - refusedAt < 3f ? "   <b>Not sent.</b>" : ""), label);
        // The prompt wraps inside the bar's width; a longer prompt makes the field taller, and since the panel stands on
        // the bottom edge of the screen it grows upward (up to 40% of the screen height).
        GUILayout.BeginHorizontal();
        float fieldW = Mathf.Max(160f, w - panel.padding.horizontal - GenerateWidth - 14f);
        string shown = string.IsNullOrEmpty(prompt) ? " " : prompt;
        float fieldH = Mathf.Clamp(field.CalcHeight(new GUIContent(shown), fieldW), 36f, Screen.height * 0.4f);
        GUI.SetNextControlName(FieldName);
        prompt = GUILayout.TextArea(prompt ?? "", 300, field, GUILayout.Width(fieldW), GUILayout.Height(fieldH));
        if (prompt.IndexOf('\n') >= 0 || prompt.IndexOf('\r') >= 0)   // pasted lines: one prompt
            prompt = prompt.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
        GUILayout.BeginVertical(GUILayout.Width(GenerateWidth), GUILayout.Height(fieldH));
        GUILayout.FlexibleSpace();   // the button stays at the bottom, next to the last line
        if (GUILayout.Button("Generate", GUILayout.Width(GenerateWidth), GUILayout.Height(36f))) generateClicked = true;
        GUILayout.EndVertical();
        GUILayout.EndHorizontal();
        if (focusPending)
        {
            GUI.FocusControl(FieldName);
            focusPending = false;
        }

        if (client != null)   // which 3D engine (server) the next prompts go to
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("3D model", small, GUILayout.Width(62f));
            int choice = client.ServerChoice;
            int picked3d = GUILayout.Toolbar(choice, EngineNames, GUILayout.Width(220f));
            if (picked3d >= 0 && picked3d != choice)
            {
                client.ChooseServer(picked3d);
                focusPending = true;   // keep typing
            }
            GUILayout.Space(8f);
            GUILayout.Label(ServerNote(), small);
            GUILayout.EndHorizontal();
        }

        GUILayout.BeginHorizontal();
        if (client != null)
        {
            int selected = System.Array.IndexOf(Modes, client.mode);   // -1: another mode, set in the Inspector
            int picked = GUILayout.Toolbar(selected, ModeNames, GUILayout.Width(80f * ModeNames.Length));
            if (picked >= 0 && picked != selected) client.mode = Modes[picked];
            if (selected < 0) GUILayout.Label("mode: " + client.mode, small, GUILayout.Width(110f));
            if (GUILayout.Button("Clear objects", GUILayout.Width(100f))) client.ClearGenerated();
            if (DebugMode.On)   // the server address only in debug mode (L)
            {
                GUILayout.Space(10f);
                GUILayout.Label("server", small, GUILayout.Width(42f));
                GUI.SetNextControlName(ServerFieldName);
                client.serverUrl = GUILayout.TextField(client.serverUrl ?? "", 200, smallField, GUILayout.MinWidth(200f));
            }
        }
        else GUILayout.Label("<color=#FF8080>No GenerationClient in the scene</color>", small);
        GUILayout.EndHorizontal();

        if (client != null && !GlbObjectLoader.IsAvailable && client.Objects.Exists(o => o.error != null && o.error.Contains("glTFast")))
            GUILayout.Label("<color=#FFD24D>glTFast is not installed, so .glb objects cannot be shown. Package Manager > + > " +
                            "Add package by name > com.unity.cloud.gltfast</color>", small);

        string status = DebugMode.On ? StatusLine() : SimpleStatus().TrimEnd('\n');
        if (status.Length > 0) GUILayout.Label(status, label);
        if (DebugMode.On && history.Count > 0) GUILayout.Label("recent: " + string.Join("  |  ", history.ToArray()), small);

        GUILayout.EndVertical();
        if (ev.type == EventType.Repaint)
        {
            Rect r = GUILayoutUtility.GetLastRect();
            ScreenUi.Set(this, new Rect(x + r.x, r.y, r.width, r.height));
        }
        GUILayout.EndArea();

        if (generateClicked)
        {
            generateClicked = false;
            Close(true);
        }
    }

    // With the mouse captured (looking around) a click lands in the screen centre, not on the bar.
    static bool CursorIsLocked() { return Cursor.lockState == CursorLockMode.Locked; }

    // Normal mode: "Input: black and green gaming pc\nGenerating 2 / 8 ready\n" ("" before the first prompt)
    string SimpleStatus()
    {
        if (client == null || string.IsNullOrEmpty(client.CurrentPrompt)) return "";
        int total = client.Objects.Count, ready = 0, failed = 0;
        foreach (var o in client.Objects)
        {
            if (o.status == "loaded") ready++;
            else if (o.status == "failed") failed++;
        }
        var q = client.ShownEntry;
        string state = q != null ? q.state : client.IsBusy ? "Generating" : "Done";
        if (state == "Generating" && q != null && q.scene != null) state = "Loading";
        sb.Length = 0;
        sb.Append("Input: ").Append(Shorten(client.CurrentPrompt, 90)).Append("\n");
        sb.Append("<color=").Append(PromptQueuePanel.StateColor(state)).Append(">").Append(state).Append("</color> ");
        sb.Append(ready).Append(" / ").Append(total).Append(" ready");
        if (failed > 0) sb.Append("   <color=#FF7A7A>").Append(failed).Append(" failed (retry in the queue)</color>");
        var bg = client.BackgroundEntry;   // a prompt generating while the board shows another scene
        if (bg != null)
            sb.Append("   <color=#E6C55A>out of sight: \"").Append(Shorten(bg.prompt, 40)).Append("\" ")
              .Append(bg.ready).Append(" / ").Append(bg.total).Append("</color>");
        sb.Append("\n");
        return sb.ToString();
    }

    // next to the TRELLIS / TRELLIS.2 buttons: is the chosen server there, and does it run that engine
    string ServerNote()
    {
        int choice = client.ServerChoice;
        string url = client.ServerBaseUrl;
        if (choice < 0) return "other server: " + url + "  (debug mode, L: server field)";
        string want = EngineNames[choice], engine;
        string state = client.ServerState(url, out engine);
        if (state == "checking" || state == "") return "<color=#C8C8C8>checking " + url + " ...</color>";
        if (state == "unreachable")
            return "<color=#FF7A7A>" + url + " does not answer: is its SSH tunnel open and genserver running?</color>";
        if (engine.Length == 0) return "<color=#7CE38B>" + url + " answers</color> (older genserver: engine not shown)";
        if (engine != want) return "<color=#FF7A7A>" + url + " runs " + engine + ", not " + want + "</color>";
        return "<color=#7CE38B>" + url + ": " + engine + " ready</color>";
    }

    string FullLine()
    {
        return "<color=#FF7A7A>Queue full (" + client.ActiveCount + " / " + Mathf.Max(1, client.maxQueue) + "): new prompts " +
               "are not sent.</color> Wait for one to finish or cancel one (x in the queue)";
    }

    static string Shorten(string text, int max)
    {
        text = (text ?? "").Replace('\n', ' ');
        return text.Length <= max ? text : text.Substring(0, max - 3).TrimEnd() + "...";
    }

    // debug mode: "photoreal  'cozy book cafe'  running: 3 / 8 ready  (R4k7 shelf: trellis)"
    string StatusLine()
    {
        if (client == null || string.IsNullOrEmpty(client.CurrentPrompt)) return "";
        sb.Length = 0;
        int total = client.Objects.Count, ready = 0, failed = 0;
        string working = null;
        foreach (var o in client.Objects)
        {
            if (o.status == "loaded") ready++;
            else if (o.status == "failed") failed++;
            else if (o.status == "running" && working == null)
                working = o.id + " " + (string.IsNullOrEmpty(o.label) ? o.role : o.label) + (string.IsNullOrEmpty(o.stage) ? "" : ": " + o.stage);
        }
        var shown = client.ShownEntry;
        sb.Append(shown != null ? shown.mode : client.mode).Append("   \"").Append(client.CurrentPrompt).Append("\"");
        string engine = client.EngineOf(shown);
        if (!string.IsNullOrEmpty(engine)) sb.Append("   ").Append(engine);
        if (!string.IsNullOrEmpty(client.CurrentMessageId)) sb.Append("   [").Append(client.CurrentMessageId).Append("]");
        sb.Append("   ");
        if (client.IsBusy) sb.Append("<color=#FFD24D>generating</color>  ");
        sb.Append(ready).Append(" / ").Append(total).Append(" ready");
        if (failed > 0) sb.Append("   <color=#FF8080>").Append(failed).Append(" failed</color>");
        if (working != null) sb.Append("   (").Append(working).Append(")");
        if (!string.IsNullOrEmpty(client.Status)) sb.Append("\n").Append(client.Status);
        return sb.ToString();
    }

    void SetupStyles()
    {
        if (field != null) return;
        try { font = Font.CreateDynamicFontFromOSFont(new[] { "Malgun Gothic", "Apple SD Gothic Neo", "Noto Sans CJK KR", "Segoe UI", "Arial" }, 18); }
        catch (System.Exception) { font = null; }

        panelBg = new Texture2D(1, 1, TextureFormat.RGBA32, false);
        panelBg.SetPixel(0, 0, new Color(0.05f, 0.06f, 0.08f, 0.88f));
        panelBg.Apply();

        panel = new GUIStyle(GUI.skin.box);
        panel.normal.background = panelBg;
        panel.border = new RectOffset(0, 0, 0, 0);
        panel.padding = new RectOffset(14, 14, 10, 12);

        field = new GUIStyle(GUI.skin.textArea);
        field.fontSize = 18;
        field.wordWrap = true;   // long prompts wrap; the field grows upward
        field.alignment = TextAnchor.MiddleLeft;
        field.padding = new RectOffset(10, 10, 6, 6);
        if (font != null) field.font = font;

        label = new GUIStyle(GUI.skin.label);
        label.richText = true;
        label.fontSize = 14;
        label.wordWrap = true;
        label.normal.textColor = new Color(0.93f, 0.93f, 0.93f);
        if (font != null) label.font = font;

        small = new GUIStyle(label);
        small.fontSize = 12;
        small.normal.textColor = new Color(0.70f, 0.70f, 0.70f);

        smallField = new GUIStyle(GUI.skin.textField);
        smallField.fontSize = 13;
        smallField.padding = new RectOffset(6, 6, 3, 3);

        hint = new GUIStyle(panel);
        hint.richText = true;
        hint.wordWrap = true;
        hint.alignment = TextAnchor.MiddleCenter;
        hint.fontSize = 13;
        hint.padding = new RectOffset(12, 12, 6, 6);
        hint.normal.textColor = new Color(0.85f, 0.85f, 0.85f);
        if (font != null) hint.font = font;
    }
}
