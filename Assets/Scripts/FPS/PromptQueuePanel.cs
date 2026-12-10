// PromptQueuePanel.cs
// Bottom right of the Game view, next to the prompt bar: the prompt queue and the saved scenes.
//  - Queue: the prompts of this Play session, oldest at the top. They run one after the other (GenerationClient).
//      Waiting     gray; the x button takes it out of the queue
//      Generating  yellow, with ready / total objects
//      Done        green; click it to show that scene again
//      Failed      red (point at it to see why)
//      Stopped     cleared with Clear objects before it ended
//    Each prompt has its engine label: TRELLIS or TRELLIS.2 (as the server reports), mock, saved ...
//    With two servers (TRELLIS and TRELLIS.2), change the server address in the prompt bar (debug mode, L) between
//    prompts: each prompt keeps the address it was queued with.
//  - Saved scenes: the scenes saved in the project (Assets/Generated/Runs), listed by prompt text with the engine
//    and the time, newest first. Click one to show it again (queued like a prompt; no server needed).
// The mouse must be free to click (Esc). PromptBar adds this component by itself (autoAddQueuePanel).

using System.Collections.Generic;
using UnityEngine;

public class PromptQueuePanel : MonoBehaviour
{
    [Tooltip("Empty = the first GenerationClient in the scene")]
    public GenerationClient client;
    [Tooltip("Show the panel")]
    public bool show = true;
    [Tooltip("Most queue rows shown (the newest; older ones are counted above them)")]
    public int maxRows = 8;
    [Tooltip("Panel width at 1080p (scaled with the screen height)")]
    public float width = 400f;

    /// <summary>Width the panel takes at the right edge (0 when hidden), so the prompt bar stays clear of it.</summary>
    public static float ReservedWidth { get; private set; }

    readonly object savedKey = new object();   // second ScreenUi area: the saved-scene list
    Vector2 scroll;
    bool savedOpen;
    GUIStyle box, title, small, rowText, rowButton, button, right;
    Texture2D boxBg, rowBg, rowHoverBg;
    Font font;
    float styleScale;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void ResetStatics() { ReservedWidth = 0f; }

    void Start()
    {
        if (client == null) client = FindFirstObjectByType<GenerationClient>();
    }

    void OnDisable()
    {
        ScreenUi.Clear(this);
        ScreenUi.Clear(savedKey);
        ReservedWidth = 0f;
    }

    /// <summary>Rich-text colour of a queue state (also used by PromptBar).</summary>
    public static string StateColor(string state)
    {
        switch (state)
        {
            case "Generating":
            case "Loading": return "#FFD24D";
            case "Done": return "#7CE38B";
            case "Failed": return "#FF7A7A";
            case "Waiting": return "#C8C8C8";
            default: return "#8C8C8C";   // Stopped
        }
    }

    static string EngineColor(string engine)
    {
        if (engine == "TRELLIS.2") return "#6FD3FF";
        if (engine == "TRELLIS") return "#C3A6FF";
        return "#A8A8A8";
    }

    static string EngineTag(string engine)
    {
        return string.IsNullOrEmpty(engine) ? "" : "<color=" + EngineColor(engine) + ">" + engine + "</color>";
    }

    // ------------------------------------------------------------ drawing

    void OnGUI()
    {
        if (!show || client == null)
        {
            ReservedWidth = 0f;
            ScreenUi.Clear(this);
            ScreenUi.Clear(savedKey);
            return;
        }
        float s = Mathf.Max(1f, Screen.height / 1080f);
        MakeStyles(s);
        float w = Mathf.Min(width * s, Screen.width * 0.42f);
        float pad = 8f * s, row = 24f * s, gap = 2f * s, line = 20f * s, margin = 12f * s;

        List<GenerationClient.QueuedPrompt> queue = client.Queue;
        int first = Mathf.Max(0, queue.Count - Mathf.Max(1, maxRows));
        int rows = Mathf.Max(1, queue.Count - first);
        float h = pad + line + gap + (first > 0 ? line : 0f) + rows * (row + gap) + line + pad;
        var panel = new Rect(Screen.width - w - margin, Screen.height - h - 16f, w, h);
        ReservedWidth = w + margin;
        ScreenUi.Set(this, panel);
        GUI.Box(panel, GUIContent.none, box);

        float x = panel.x + pad, y = panel.y + pad, iw = w - 2f * pad;
        int waiting = 0;
        foreach (var q in queue) if (q.state == "Waiting") waiting++;
        GUI.Label(new Rect(x, y, iw * 0.6f, line), "Prompt queue" + (waiting > 0 ? "  <color=#C8C8C8>(" + waiting + " waiting)</color>" : ""), title);
        List<GenerationClient.SavedScene> saved = client.SavedScenes();
        float bw = 150f * s;
        if (GUI.Button(new Rect(x + iw - bw, y, bw, line), (savedOpen ? "Hide saved" : "Saved scenes") + " (" + saved.Count + ")", button))
        {
            savedOpen = !savedOpen;
            if (savedOpen) saved = client.SavedScenes(true);
        }
        y += line + gap;
        if (first > 0)
        {
            GUI.Label(new Rect(x, y, iw, line), "+" + first + " earlier", small);
            y += line;
        }

        string hint = queue.Count == 0 ? "Prompts wait here and run one after the other" : "Click a Done prompt to show it again";
        if (queue.Count == 0)
        {
            GUI.Label(new Rect(x, y, iw, row), "Empty. Enter: type a prompt", small);
            y += row + gap;
        }
        for (int i = first; i < queue.Count; i++)
        {
            string over;
            bool removed = DrawEntry(queue[i], new Rect(x, y, iw, row), s, out over);
            if (over != null) hint = over;
            if (removed) break;   // the list changed; drawn again next frame
            y += row + gap;
        }
        GUI.Label(new Rect(x, panel.yMax - pad - line, iw, line), hint, small);

        if (savedOpen) DrawSaved(saved, panel, s);
        else ScreenUi.Clear(savedKey);
    }

    // one queue row; true when it was taken out of the queue
    bool DrawEntry(GenerationClient.QueuedPrompt q, Rect r, float s, out string hint)
    {
        hint = null;
        bool hover = r.Contains(Event.current.mousePosition);
        bool canShow = q.state == "Done" && q.saved != null;
        if (canShow)
        {
            if (GUI.Button(r, GUIContent.none, rowButton)) client.LoadSavedScene(q.saved);
        }
        else GUI.Box(r, GUIContent.none, rowButton);

        float stateW = 84f * s, engineW = 80f * s, rightW = 44f * s;
        string state = q.state == "Generating" && q.scene != null ? "Loading" : q.state;
        GUI.Label(new Rect(r.x + 6f * s, r.y, stateW, r.height), "<color=" + StateColor(state) + ">" + state + "</color>", rowText);
        GUI.Label(new Rect(r.x + 6f * s + stateW, r.y, engineW, r.height), EngineTag(client.EngineOf(q)), rowText);
        float px = r.x + 6f * s + stateW + engineW;
        GUI.Label(new Rect(px, r.y, r.xMax - rightW - px, r.height), q.prompt, rowText);

        var rr = new Rect(r.xMax - rightW, r.y, rightW - 4f * s, r.height);
        if (q.state == "Waiting")
        {
            if (GUI.Button(new Rect(rr.xMax - r.height, r.y + 2f * s, r.height - 4f * s, r.height - 4f * s), "x", button))
            {
                client.RemoveFromQueue(q);
                return true;
            }
            if (hover) hint = "x: take it out of the queue";
        }
        else if (q.total > 0 || q.state == "Generating")
            GUI.Label(rr, q.ready + "/" + q.total, right);

        if (hover)
        {
            if (q.state == "Failed") hint = "<color=#FF7A7A>" + Shorten(string.IsNullOrEmpty(q.error) ? "failed" : q.error, 90) + "</color>";
            else if (canShow) hint = "Click: show this scene again" + (q.scene == null ? "" : " (saved " + q.scene.when + ")");
            else if (q.state == "Generating") hint = q.scene != null ? "Loading the saved scene" : "Generating; the next prompt starts when it is done";
        }
        return false;
    }

    void DrawSaved(List<GenerationClient.SavedScene> saved, Rect queuePanel, float s)
    {
        float pad = 8f * s, row = 26f * s, gap = 2f * s, line = 20f * s;
        float listH = Mathf.Max(1, saved.Count) * (row + gap);
        float maxH = Mathf.Max(120f * s, queuePanel.y - 20f * s - (pad * 2f + line + gap));
        float viewH = Mathf.Min(listH, maxH);
        float h = pad + line + gap + viewH + pad;
        var panel = new Rect(queuePanel.x, queuePanel.y - h - 6f * s, queuePanel.width, h);
        ScreenUi.Set(savedKey, panel);
        GUI.Box(panel, GUIContent.none, box);

        float x = panel.x + pad, y = panel.y + pad, iw = panel.width - 2f * pad;
        GUI.Label(new Rect(x, y, iw - 90f * s, line), "Saved scenes  <color=#C8C8C8>(click: show again)</color>", title);
        if (GUI.Button(new Rect(x + iw - 80f * s, y, 80f * s, line), "Refresh", button)) saved = client.SavedScenes(true);
        y += line + gap;

        var view = new Rect(x, y, iw, viewH);
        bool scrolls = listH > viewH;
        float cw = scrolls ? iw - 16f * s : iw;
        scroll = GUI.BeginScrollView(view, scroll, new Rect(0f, 0f, cw, listH));
        if (saved.Count == 0)
            GUI.Label(new Rect(0f, 0f, cw, row), "None yet. Finished prompts are saved in Assets/Generated/Runs (Editor)", small);
        float engineW = 80f * s, whenW = 84f * s;
        for (int i = 0; i < saved.Count; i++)
        {
            var sc = saved[i];
            var r = new Rect(0f, i * (row + gap), cw, row);
            if (GUI.Button(r, GUIContent.none, rowButton)) client.LoadSavedScene(sc);
            GUI.Label(new Rect(r.x + 6f * s, r.y, engineW, r.height), EngineTag(string.IsNullOrEmpty(sc.engine) ? "?" : sc.engine), rowText);
            GUI.Label(new Rect(r.x + 6f * s + engineW, r.y, r.width - engineW - whenW - 10f * s, r.height), sc.prompt, rowText);
            GUI.Label(new Rect(r.xMax - whenW - 4f * s, r.y, whenW, r.height), sc.when, right);
        }
        GUI.EndScrollView();
    }

    static string Shorten(string text, int max)
    {
        text = (text ?? "").Replace('\n', ' ');
        return text.Length <= max ? text : text.Substring(0, max - 3).TrimEnd() + "...";
    }

    void MakeStyles(float s)
    {
        if (box != null && Mathf.Approximately(styleScale, s)) return;
        styleScale = s;
        if (font == null)
        {
            try { font = Font.CreateDynamicFontFromOSFont(new[] { "Malgun Gothic", "Apple SD Gothic Neo", "Noto Sans CJK KR", "Segoe UI", "Arial" }, 14); }
            catch (System.Exception) { font = null; }
        }
        if (boxBg == null) boxBg = Solid(new Color(0.05f, 0.06f, 0.08f, 0.88f));
        if (rowBg == null) rowBg = Solid(new Color(1f, 1f, 1f, 0.05f));
        if (rowHoverBg == null) rowHoverBg = Solid(new Color(1f, 1f, 1f, 0.14f));

        box = new GUIStyle(GUI.skin.box);
        box.normal.background = boxBg;
        box.border = new RectOffset(0, 0, 0, 0);

        title = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(14 * s), fontStyle = FontStyle.Bold, richText = true };
        title.normal.textColor = Color.white;

        small = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(12 * s), richText = true, wordWrap = false, clipping = TextClipping.Clip };
        small.normal.textColor = new Color(0.72f, 0.72f, 0.75f);

        rowText = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(13 * s), richText = true, wordWrap = false,
                                                 clipping = TextClipping.Clip, alignment = TextAnchor.MiddleLeft };
        rowText.normal.textColor = new Color(0.93f, 0.93f, 0.93f);

        right = new GUIStyle(rowText) { alignment = TextAnchor.MiddleRight };
        right.normal.textColor = new Color(0.75f, 0.75f, 0.78f);

        rowButton = new GUIStyle(GUI.skin.box);
        rowButton.normal.background = rowBg;
        rowButton.hover.background = rowHoverBg;
        rowButton.active.background = rowHoverBg;
        rowButton.border = new RectOffset(0, 0, 0, 0);

        button = new GUIStyle(GUI.skin.button) { fontSize = Mathf.RoundToInt(12 * s) };

        if (font != null)
        {
            title.font = font;
            small.font = font;
            rowText.font = font;
            right.font = font;
        }
    }

    static Texture2D Solid(Color c)
    {
        var t = new Texture2D(1, 1, TextureFormat.RGBA32, false);
        t.SetPixel(0, 0, c);
        t.Apply();
        return t;
    }
}
