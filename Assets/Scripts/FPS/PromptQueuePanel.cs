// PromptQueuePanel.cs
// Bottom right of the Game view, next to the prompt bar: the prompt queue and the saved scenes.
//  - Queue: only prompts sent in this Play session (empty when the game starts), at most 3 rows, oldest at the top.
//    They run one after the other (GenerationClient). At most Max Queue (3) wait or generate at once: the header then
//    says full and new prompts are refused (not sent) until one ends or is cancelled. Rows: the waiting and
//    generating prompts, then the latest finished ones in the rows left.
//      Waiting     gray; x cancels it (it was never sent)
//      Generating  yellow, with ready / total objects; x cancels it (the server stops its job too)
//      Background  generating out of sight (the board shows a saved scene or another prompt); click it to watch it live
//      Done        green; click it to show that scene (also while another prompt generates: that one goes on out of
//                  sight). Prompts finished out of sight show at once (kept in memory), older ones load from the project
//      Failed      red (point at it to see why)
//      Cancelled   orange
//      Stopped     cleared with Clear objects before it ended
//    A prompt that ended with missing objects (e.g. the GPU ran out of memory) gets a retry button: it sends the
//    prompt again; with the board unchanged the server reuses the objects it made and makes only the missing ones.
//    Each prompt has its engine label: TRELLIS or TRELLIS.2 (as the server reports), mock ...
//    With two servers (TRELLIS and TRELLIS.2), change the server address in the prompt bar (debug mode, L) between
//    prompts: each prompt keeps the address it was queued with.
//  - Saved scenes (button): the scenes saved in the project (Assets/Generated/Runs), listed by prompt text with the
//    engine and the time, newest first. Click one to show it (no server; not a queue entry). A prompt that is
//    generating goes on out of sight, and so do the prompts after it until the queue is empty.
//  The row of the scene on the board is highlighted.
// The mouse must be free to click (Esc). PromptBar adds this component by itself (autoAddQueuePanel).

using System.Collections.Generic;
using UnityEngine;

public class PromptQueuePanel : MonoBehaviour
{
    [Tooltip("Empty = the first GenerationClient in the scene")]
    public GenerationClient client;
    [Tooltip("Show the panel")]
    public bool show = true;
    [Tooltip("Most queue rows shown: the waiting and generating prompts, then the latest finished ones")]
    public int maxRows = 3;
    [Tooltip("Panel width at 1080p (scaled with the screen height)")]
    public float width = 400f;

    /// <summary>Width the panel takes at the right edge (0 when hidden), so the prompt bar stays clear of it.</summary>
    public static float ReservedWidth { get; private set; }

    readonly object savedKey = new object();   // second ScreenUi area: the saved-scene list
    Vector2 scroll;
    bool savedOpen;
    string flash;           // why the last click did nothing (queue full, busy), shown for a few seconds
    float flashUntil;
    GUIStyle box, title, small, rowText, rowButton, rowBox, rowShown, rowClick, button, right;
    Texture2D boxBg, rowBg, rowHoverBg, rowShownBg;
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
            case "Background": return "#E6C55A";
            case "Done": return "#7CE38B";
            case "Failed": return "#FF7A7A";
            case "Waiting": return "#C8C8C8";
            case "Cancelled": return "#E8A060";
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
        if (!show || client == null || ScreenUi.Hidden)   // ScreenUi.Hidden: U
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

        List<GenerationClient.QueuedPrompt> shown = Rows();
        int rows = Mathf.Max(1, shown.Count);
        float h = pad + line + gap + rows * (row + gap) + line + pad;
        var panel = new Rect(Screen.width - w - margin, Screen.height - h - 16f, w, h);
        ReservedWidth = w + margin;
        ScreenUi.Set(this, panel);
        GUI.Box(panel, GUIContent.none, box);

        float x = panel.x + pad, y = panel.y + pad, iw = w - 2f * pad;
        int active = client.ActiveCount, cap = Mathf.Max(1, client.maxQueue);
        GUI.Label(new Rect(x, y, iw * 0.62f, line), "Prompt queue  " + (client.QueueFull
            ? "<color=#FF7A7A>" + active + " / " + cap + " full</color>" : "<color=#C8C8C8>" + active + " / " + cap + "</color>"), title);
        List<GenerationClient.SavedScene> saved = client.SavedScenes();
        float bw = 150f * s;
        if (GUI.Button(new Rect(x + iw - bw, y, bw, line), (savedOpen ? "Hide saved" : "Saved scenes") + " (" + saved.Count + ")", button))
        {
            savedOpen = !savedOpen;
            if (savedOpen) saved = client.SavedScenes(true);
        }
        y += line + gap;

        string hint = shown.Count == 0 ? "Prompts wait here and run one after the other"
                    : client.QueueFull ? "<color=#FF7A7A>Full: new prompts are not sent. Wait, or x to cancel one</color>"
                    : client.BackgroundEntry != null ? "Generating out of sight: click Background to watch it"
                    : "Click a Done prompt to show it";
        if (shown.Count == 0)
        {
            GUI.Label(new Rect(x, y, iw, row), "Empty. Enter: type a prompt", small);
            y += row + gap;
        }
        foreach (var q in shown)
        {
            string over;
            bool changed = DrawEntry(q, new Rect(x, y, iw, row), s, out over);
            if (over != null) hint = over;
            if (changed) break;   // the list changed; drawn again next frame
            y += row + gap;
        }
        if (flash != null && Time.unscaledTime < flashUntil) hint = "<color=#FF7A7A>" + flash + "</color>";
        GUI.Label(new Rect(x, panel.yMax - pad - line, iw, line), hint, small);

        if (savedOpen) DrawSaved(saved, panel, s);
        else ScreenUi.Clear(savedKey);
    }

    // the rows: waiting and generating prompts, then the latest finished ones in the rows left (queue order)
    List<GenerationClient.QueuedPrompt> Rows()
    {
        var queue = client.Queue;
        int max = Mathf.Max(1, maxRows), active = 0;
        foreach (var q in queue) if (q.state == "Waiting" || q.state == "Generating") active++;
        int finishedRoom = Mathf.Max(0, max - active);
        var keep = new HashSet<GenerationClient.QueuedPrompt>();
        for (int i = queue.Count - 1; i >= 0; i--)
        {
            var q = queue[i];
            bool isActive = q.state == "Waiting" || q.state == "Generating";
            if (isActive || finishedRoom-- > 0) keep.Add(q);
        }
        var rows = new List<GenerationClient.QueuedPrompt>();
        foreach (var q in queue) if (keep.Contains(q)) rows.Add(q);
        while (rows.Count > max) rows.RemoveAt(0);   // more active prompts than rows (Max Rows < Max Queue): the newest
        return rows;
    }

    void Flash(string text)
    {
        flash = string.IsNullOrEmpty(text) ? null : text;
        flashUntil = Time.unscaledTime + 4f;
    }

    // one queue row; true when the queue changed
    bool DrawEntry(GenerationClient.QueuedPrompt q, Rect r, float s, out string hint)
    {
        hint = null;
        bool hover = r.Contains(Event.current.mousePosition);
        bool canShow = client.CanShow(q);
        bool background = client.BackgroundEntry == q;
        bool onBoard = client.ShownEntry == q;
        float stateW = 84f * s, engineW = 80f * s, rightW = 44f * s;
        bool incomplete = (q.state == "Done" || q.state == "Failed") && q.scene == null && q.total > 0 && q.ready < q.total;
        float promptRight = incomplete ? 54f * s : 0f;   // room for the retry button

        GUI.Box(r, GUIContent.none, onBoard ? rowShown : rowBox);
        // IMGUI gives a click to the first control drawn under the mouse: the row's click area leaves the retry and
        // x buttons out
        bool hasX = q.state == "Waiting" || q.state == "Generating";
        float clickW = r.width - promptRight - (incomplete || hasX ? rightW : 0f);
        if (canShow && GUI.Button(new Rect(r.x, r.y, clickW, r.height), GUIContent.none, rowClick) && !client.ShowEntry(q))
            Flash("could not show it (not saved in the project)");
        string state = background ? "Background" : q.state == "Generating" && q.scene != null ? "Loading" : q.state;
        GUI.Label(new Rect(r.x + 6f * s, r.y, stateW, r.height), "<color=" + StateColor(state) + ">" + state + "</color>", rowText);
        GUI.Label(new Rect(r.x + 6f * s + stateW, r.y, engineW, r.height), EngineTag(client.EngineOf(q)), rowText);
        float px = r.x + 6f * s + stateW + engineW;
        if (q.state == "Generating") promptRight = 30f * s;   // room for ready / total next to the x
        GUI.Label(new Rect(px, r.y, r.xMax - rightW - promptRight - px, r.height), q.prompt, rowText);

        var rr = new Rect(r.xMax - rightW, r.y, rightW - 4f * s, r.height);
        if (incomplete)
        {
            var rb = new Rect(rr.x - 52f * s, r.y + 2f * s, 50f * s, r.height - 4f * s);
            if (GUI.Button(rb, "retry", button))
            {
                if (client.Retry(q) == null) Flash(client.LastRefusal);
                return true;
            }
            if (rb.Contains(Event.current.mousePosition))
            {
                hint = "retry: send it again (board unchanged); only the " + (q.total - q.ready) + " missing object(s) are made";
                hover = false;
            }
        }
        if (q.state == "Waiting" || q.state == "Generating")
        {
            var xb = new Rect(rr.xMax - r.height + 4f * s, r.y + 2f * s, r.height - 4f * s, r.height - 4f * s);
            if (q.state == "Generating")
                GUI.Label(new Rect(xb.x - 72f * s, r.y, 68f * s, r.height), q.ready + "/" + q.total, right);
            if (GUI.Button(xb, "x", button))
            {
                client.Cancel(q);
                return true;
            }
            if (xb.Contains(Event.current.mousePosition))
            {
                hint = q.state == "Waiting" ? "x: cancel (it was not sent yet)"
                     : "x: cancel; the server stops this job too, objects already shown stay";
                hover = false;
            }
        }
        else if (q.total > 0)
            GUI.Label(rr, (incomplete ? "<color=#FF7A7A>" : "") + q.ready + "/" + q.total + (incomplete ? "</color>" : ""), right);

        if (hover)
        {
            if (q.state == "Failed") hint = "<color=#FF7A7A>" + Shorten(string.IsNullOrEmpty(q.error) ? "failed" : q.error, 90) + "</color>";
            else if (background) hint = "Generating out of sight: click to watch it live (x: cancel)";
            else if (canShow) hint = "Click: show this scene" + (client.CurrentEntry != null ? " (the generating prompt goes on out of sight)" : "");
            else if (onBoard) hint = "On the board now";
            else if (q.state == "Generating") hint = "Generating; the next prompt starts when it is done (x: cancel)";
            else if (q.state == "Waiting") hint = "Waiting; it is sent when the prompt before it is done (x: cancel)";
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
        GUI.Label(new Rect(x, y, iw - 90f * s, line), "Saved scenes  <color=#C8C8C8>(click: show" +
                  (client.CurrentEntry != null ? "; the generating prompt goes on" : "") + ")</color>", title);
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
            if (GUI.Button(r, GUIContent.none, rowButton) && client.LoadSavedScene(sc) == null) Flash(client.LastRefusal);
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
        if (rowShownBg == null) rowShownBg = Solid(new Color(0.45f, 0.75f, 1f, 0.16f));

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
        rowBox = new GUIStyle(rowButton);       // a queue row's background
        rowBox.hover.background = rowBg;
        rowClick = new GUIStyle(rowButton);     // a queue row's click area: only the hover highlight
        rowClick.normal.background = null;
        rowShown = new GUIStyle(rowBox);        // the row of the scene on the board
        rowShown.normal.background = rowShownBg;
        rowShown.hover.background = rowShownBg;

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
