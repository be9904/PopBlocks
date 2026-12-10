// GenerationDebugPanel.cs
// On-screen panel (Game view) to try the AI pipeline without the board or a UI:
// type a prompt, pick a mode, press Generate, watch the per-object status.
// Add it to the same GameObject as GenerationClient. Desktop / Editor only (OnGUI is not shown in a headset).

using UnityEngine;

public class GenerationDebugPanel : MonoBehaviour
{
    public GenerationClient client;
    public string prompt = "cozy warm book popup";
    public bool show = true;

    static readonly string[] ModeNames = { "photoreal", "claude", "mock", "mock_glb" };
    Vector2 scroll;

    void Awake()
    {
        if (client == null) client = GetComponent<GenerationClient>();
    }

    void Update()   // F2 shows / hides the panel
    {
#if ENABLE_INPUT_SYSTEM
        var kb = UnityEngine.InputSystem.Keyboard.current;
        if (kb != null && kb.f2Key.wasPressedThisFrame) show = !show;
#elif ENABLE_LEGACY_INPUT_MANAGER
        if (Input.GetKeyDown(KeyCode.F2)) show = !show;
#endif
    }

    void OnGUI()
    {
        if (!show || client == null || ScreenUi.Hidden) return;   // ScreenUi.Hidden: U (all on-screen UI off)
        GUILayout.BeginArea(new Rect(10, 10, 380, Screen.height - 20), GUI.skin.box);
        GUILayout.Label("<b>AI generation</b>  (" + client.serverUrl + ")", Rich());
        GUILayout.BeginHorizontal();
        GUILayout.Label("Prompt", GUILayout.Width(50));
        prompt = GUILayout.TextField(prompt ?? "");
        GUILayout.EndHorizontal();
        client.mode = (GenerationClient.Mode)GUILayout.Toolbar((int)client.mode, ModeNames);
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Generate")) client.Generate(prompt);
        if (GUILayout.Button("Clear", GUILayout.Width(70))) client.ClearGenerated();
        GUILayout.EndHorizontal();
        GUILayout.Label("Status: " + client.Status);
        if (!string.IsNullOrEmpty(client.Title)) GUILayout.Label("Scene: " + client.Title);
        if (!GlbObjectLoader.IsAvailable) GUILayout.Label("glTFast not installed: GLB modes cannot be shown");
        scroll = GUILayout.BeginScrollView(scroll);
        foreach (var o in client.Objects)
        {
            string line = o.id + "  " + o.status + (string.IsNullOrEmpty(o.stage) ? "" : " (" + o.stage + ")") +
                          (o.cached ? " [cache]" : "") + "  " + (o.label ?? o.role);
            if (!string.IsNullOrEmpty(o.error) && o.status != "loaded") line += "\n   " + o.error;
            GUILayout.Label(line);
        }
        GUILayout.EndScrollView();
        GUILayout.EndArea();
    }

    static GUIStyle Rich()
    {
        var s = new GUIStyle(GUI.skin.label);
        s.richText = true;
        return s;
    }
}
